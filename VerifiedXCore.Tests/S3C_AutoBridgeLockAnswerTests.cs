using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The automatic bridge's last step makes the bridge lock. Its run is completed when a peer took the lock or the chain holds it; one no
    /// peer took was shown as "Completed" all the same. Read through the status route.
    /// </summary>
    [Collection("DbContextSequential")]
    public class S3C_AutoBridgeLockAnswerTests : IDisposable
    {
        private const string Requester = "xRequester", Companion = "7b7b7b7b7b7b7b7b7b7b7b7b7b7b7b7b:1790800000", LockId = "lock-1";
        private static readonly string LockTx = new('e', 64);
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Func<Transaction, Task<P2PClient.RelayAnswers>> _priorHear = TransactionData.HearPeers;
        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"s3cab_lock_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly S3CAutoBridgeState _run = new() { OrchestrationId = Guid.NewGuid().ToString("N"), RequesterAddress = Requester };
        private static readonly ConcurrentDictionary<string, S3CAutoBridgeState> Runs =
            (ConcurrentDictionary<string, S3CAutoBridgeState>)typeof(S3CAutoBridgeService).GetField("_orchestrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        public S3C_AutoBridgeLockAnswerTests()
        {
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Runs[_run.OrchestrationId] = _run;
        }

        public void Dispose()
        {
            TransactionData.HearPeers = _priorHear;
            Runs.TryRemove(_run.OrchestrationId, out _);
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Transaction Lock() => new()
        {
            Hash = LockTx, FromAddress = Requester, ToAddress = Requester, TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK, Timestamp = TimeUtil.GetTime(), Data = "{}",
        };

        /// <summary>The lock waits in the mempool, and the peers answered <paramref name="answers"/>; the run ends on it.</summary>
        private async Task LockAnswered(P2PClient.RelayAnswers answers)
        {
            TransactionData.GetPool().InsertSafe(Lock());
            TransactionData.HearPeers = _ => Task.FromResult(answers);
            Assert.Null(await TransactionData.RelayOwn(Lock(), pooled: true));
            S3CAutoBridgeService.LockMade(_run, LockId, LockTx);
        }

        private JObject Status() => JObject.Parse(new VBTCController().GetS3CAutoBridgeStatus(_run.OrchestrationId));

        [Fact]
        public async Task ALockAPeerTook_CompletesTheRun()
        {
            await LockAnswered(new P2PClient.RelayAnswers(1, 1, 0));

            var status = Status();
            Assert.Equal("Completed", (string?)status["Status"]);
            Assert.Equal((LockId, LockTx), ((string)status["LockId"]!, (string)status["LockTxHash"]!));
            Assert.Equal(JTokenType.Null, status["Relayed"]!.Type);
        }

        /// <summary>Sent again (raw, by its owner) the lock is answered anew: the run shows what the peers said last, and is completed once one took it.</summary>
        [Fact]
        public async Task ALockSentAgain_IsShownByWhatThePeersSaidLast()
        {
            await LockAnswered(new P2PClient.RelayAnswers(0, 2, 0));
            Assert.Equal("Refused", (string?)Status()["RelayStatus"]);

            TransactionData.HearPeers = _ => Task.FromResult(new P2PClient.RelayAnswers(0, 0, 2));
            Assert.Null(await TransactionData.RelayOwn(Lock(), pooled: true));
            var status = Status();
            Assert.Equal(("LockWaiting", "Unknown"), ((string)status["Status"]!, (string)status["RelayStatus"]!));

            TransactionData.HearPeers = _ => Task.FromResult(new P2PClient.RelayAnswers(1, 1, 0));
            Assert.Null(await TransactionData.RelayOwn(Lock(), pooled: true));
            status = Status();
            Assert.Equal("Completed", (string?)status["Status"]);
            Assert.Equal((JTokenType.Null, JTokenType.Null), (status["Relayed"]!.Type, status["Warning"]!.Type));
        }

        /// <summary>The run's earlier transactions (the companion's creation, the withdrawal request) are shown the same way, and the run goes on as it was.</summary>
        [Fact]
        public async Task AnEarlierTransactionSentAgain_IsNoLongerShownAsRefused_OnceAPeerTookIt()
        {
            TransactionData.GetPool().InsertSafe(Lock());
            TransactionData.HearPeers = _ => Task.FromResult(new P2PClient.RelayAnswers(0, 2, 0));
            await TransactionData.RelayOwn(Lock(), pooled: true);
            (_run.Status, _run.NotRelayed) = (S3CAutoBridgeStatus.WithdrawingFromS3C, TransactionData.NotRelayedNoteFor(LockTx));
            Assert.Equal("Refused", (string?)Status()["RelayStatus"]);

            TransactionData.HearPeers = _ => Task.FromResult(new P2PClient.RelayAnswers(1, 0, 0));
            await TransactionData.RelayOwn(Lock(), pooled: true);
            var status = Status();
            Assert.Equal(("WithdrawingFromS3C", JTokenType.Null), ((string)status["Status"]!, status["Relayed"]!.Type));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ALockNoPeerTook_IsShownAsWaiting_AndSettledByWhatBecomesOfIt(bool mined)
        {
            await LockAnswered(new P2PClient.RelayAnswers(0, 2, 0));

            var status = Status();
            Assert.Equal("LockWaiting", (string?)status["Status"]);
            Assert.Equal((false, "Refused"), ((bool)status["Relayed"]!, (string)status["RelayStatus"]!));
            Assert.Contains(LockTx, (string)status["Warning"]!);
            Assert.Equal("LockWaiting", (string?)Status()["Status"]); // as long as it waits

            TransactionData.GetPool().DeleteManySafe(x => x.Hash == LockTx);
            if (mined)
                Assert.Equal(VBTCBridgeLockState.LockInsert.Inserted, VBTCBridgeLockState.InsertFromLockTx(Lock(), Companion, LockId, 0.1M, 10_000_000, "0x" + new string('3', 40), 777));

            status = Status();
            Assert.Equal(mined ? "Completed" : "Failed", (string?)status["Status"]);
            if (mined) Assert.Equal(JTokenType.Null, status["Relayed"]!.Type);
            else Assert.Contains("was never mined and has left this node's mempool", (string)status["Error"]!);
        }
    }
}
