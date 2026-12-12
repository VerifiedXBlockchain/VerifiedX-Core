using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a validator's log says of the mint signatures it gave: the line of a signature given is written however many
    /// requests were refused in the same minute, and no text of a request begins a line of its own.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static ConcurrentQueue<(string Text, string FileName)> LogQueued() =>
            (ConcurrentQueue<(string Text, string FileName)>)typeof(LogUtility)
                .GetField("FileQueue", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        [Fact]
        public async Task TheLineOfASignatureGiven_IsWritten_HoweverManyRequestsWereRefusedThatMinute()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);

            var contract = ContractFor(nameof(TheLineOfASignatureGiven_IsWritten_HoweverManyRequestsWereRefusedThatMinute));
            using var asValidator = new AsValidator(NewKey(), contract);
            MintAttestationRequest Request(string id) => new()
            {
                LockId = id, EvmDestination = "0x" + new string('a', 40), AmountSats = 400_000, Nonce = 77,
                ChainId = Globals.BaseEvmChainId, ContractAddress = contract, MessageVersion = VbtcbTypedData.MessageVersion,
            };

            var clock = LogFile.Clock;
            long now = 50 * 60_000;
            LogFile.Clock = () => now;
            LogQueued().Clear(); // nothing drains it in tests
            try
            {
                for (var i = 0; i < 2 * LogFile.MaxLinesPerSourceAMinute; i++)
                    Assert.False((await BaseBridgeAttestationService.HandleMintAttestationRequest(Request($"no-such-lock-{i}"))).success);
                var (ok, _, error) = await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(lockId));
                Assert.True(ok, error);

                var queued = LogQueued().Select(e => e.Text).ToList();
                // The refusals used their place's minute up...
                Assert.Contains(queued, t => t.Contains("[BaseBridgeAttestationService.HandleMintAttestationRequest] : more than"));
                // ...and the signature's line is there all the same.
                Assert.Single(queued, t => t.Contains($"[{BaseBridgeAttestationService.SignedMintLogSource}] : [BridgeAttest] SIGNED successfully. lockId={lockId},"));
            }
            finally
            {
                LogQueued().Clear();
                LogFile.Clock = clock;
            }
        }

        [Fact]
        public async Task ARequestsText_BeginsNoLineOfItsOwnInTheLog()
        {
            await Start();
            using var asValidator = new AsValidator(NewKey(), ContractFor(nameof(ARequestsText_BeginsNoLineOfItsOwnInTheLog)));
            var forged = $"x\r\n[{DateTime.Now}] : [{BaseBridgeAttestationService.SignedMintLogSource}] : [BridgeAttest] SIGNED successfully. lockId=never-locked, sig=0x00\u001b[2K";

            LogQueued().Clear();
            try
            {
                var (ok, _, _) = await BaseBridgeAttestationService.HandleMintAttestationRequest(new MintAttestationRequest
                {
                    LockId = forged, EvmDestination = "0x" + new string('a', 40) + "\n", AmountSats = 400_000, ContractAddress = "0x\u0007",
                });
                Assert.False(ok);

                // What is queued is written as it is; a note of lines held back the minute before may come as a line before one.
                var lines = LogQueued().SelectMany(e => e.Text.Split(Environment.NewLine)).ToList();
                Assert.DoesNotContain(lines, l => l.Any(char.IsControl));
                var quoting = lines.Where(l => l.Contains("never-locked")).ToList();
                Assert.NotEmpty(quoting);
                Assert.All(quoting, l =>
                {
                    Assert.Contains("lockId=x\\r\\n[", l);
                    Assert.Contains("\\u001B[2K", l);
                });
            }
            finally { LogQueued().Clear(); }
        }
    }
}
