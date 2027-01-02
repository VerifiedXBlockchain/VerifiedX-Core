using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Every route that sends a transaction answers what came of it, by the one step that knows
    /// (<see cref="TransactionData.RelayOwn"/>: whether this node's mempool took it and what the peers said), held against the
    /// compiled code. A new route, or one that goes round the step, fails here.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class EverySendIsAnsweredTests
    {
        private const BindingFlags Own = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        /// <summary>What a method's compiled code does with the methods of this assembly: <c>Calls</c> names all it calls or makes a
        /// delegate of, <c>LetGo</c> those it starts as a task nobody waits for, <c>Ignored</c> those whose awaited answer it drops.</summary>
        private sealed record Code(HashSet<MethodBase> Calls, HashSet<MethodBase> LetGo, HashSet<MethodBase> Ignored);

        private static readonly Lazy<Dictionary<MethodBase, Code>> All = new(() => typeof(Globals).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(Own).Cast<MethodBase>().Concat(t.GetConstructors(Own))).ToDictionary(m => m, Read));

        private static Code Read(MethodBase method)
        {
            var (letGo, ignored) = (new HashSet<MethodBase>(), new HashSet<MethodBase>());
            MethodBase? handedOver = null, called = null, awaited = null, task = null;
            var (taskLeft, answerLeft) = (false, false);
            foreach (var (op, names) in ContractReadingRoutesTests.Instructions(method))
            {
                if (op == OpCodes.Nop) continue;
                if (op == OpCodes.Pop)
                {
                    if (taskLeft && called != null) letGo.Add(ContractReadingRoutesTests.AsWritten(method, called) ?? (RunsIt(called) ? handedOver : null) ?? called);
                    if (answerLeft && awaited != null) ignored.Add(awaited);
                }
                (taskLeft, answerLeft) = (false, false);
                if (names == null) continue;
                if (op == OpCodes.Ldftn) handedOver = ContractReadingRoutesTests.AsWritten(method, names);
                else if (names.Name == "GetAwaiter") awaited = called == null ? null : ContractReadingRoutesTests.AsWritten(method, called);
                else if (names.Name == "GetResult") answerLeft = true;
                else if (names.Name != "ConfigureAwait")
                {
                    if (names.DeclaringType == typeof(SafeTask) && task != null) letGo.Add(ContractReadingRoutesTests.AsWritten(method, task) ?? (RunsIt(task) ? handedOver : null) ?? task);
                    called = names;
                    taskLeft = names is MethodInfo { ReturnType: { } returns } && typeof(Task).IsAssignableFrom(returns);
                    if (taskLeft) task = names;
                }
            }
            return new Code(ContractReadingRoutesTests.Calls(method).ToHashSet(), letGo, ignored);
        }

        private static bool RunsIt(MethodBase called) => called.DeclaringType == typeof(Task) || called.DeclaringType == typeof(TaskFactory);

        /// <summary>The methods from which one of <paramref name="methods"/> can be reached, without the tasks they let go when <paramref name="waitedFor"/>.</summary>
        private static HashSet<MethodBase> Reaching(IEnumerable<MethodBase> methods, bool waitedFor)
        {
            var callers = new Dictionary<MethodBase, List<MethodBase>>();
            foreach (var (method, code) in All.Value)
                foreach (var called in waitedFor ? code.Calls.Except(code.LetGo) : code.Calls)
                    (callers.TryGetValue(called, out var known) ? known : callers[called] = new()).Add(method);
            var reached = new HashSet<MethodBase>(methods);
            for (var next = new Queue<MethodBase>(reached); next.Count > 0;)
                foreach (var caller in callers.TryGetValue(next.Dequeue(), out var known) ? known : new())
                    if (reached.Add(caller)) next.Enqueue(caller);
            return reached;
        }

        private static IEnumerable<MethodBase> Named(Type type, params string[] names)
        {
            var found = type.GetMethods(Own).Where(m => names.Contains(m.Name)).ToList();
            Assert.Equal(names.Length, found.Select(m => m.Name).Distinct().Count());
            return found;
        }

        private static IEnumerable<MethodBase> Sends() => Named(typeof(TransactionData), "AddToPool", "AdmitSubmitted", "SendSubmitted", "RelayOwnHeard")
            .Concat(Named(typeof(P2PClient), "SendTXMempool", "SendTXMempoolAndHear")).Concat(Named(typeof(P2PValidatorClient), "SendTXMempool"));

        private static HashSet<string> Routes(IEnumerable<MethodBase> methods) => methods
            .Where(m => m.DeclaringType!.IsSubclassOf(typeof(ControllerBase)) && m.GetCustomAttributes().Any(a => a is Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute))
            .Select(m => $"{m.DeclaringType!.Name[..^"Controller".Length]}.{m.Name}").ToHashSet();

        /// <summary>The method as the source has it: a lambda, a local function or an async body by the method it is written in.</summary>
        private static string NameOf(MethodBase method)
        {
            var (type, name) = (method.DeclaringType!, method.Name);
            for (; type.IsNested && type.Name.StartsWith('<'); type = type.DeclaringType!)
                if (!name.StartsWith('<') && type.Name.IndexOf('>') is var end && end > 1) name = type.Name[1..end];
            if (name.StartsWith('<') && name.IndexOf('>') is var close && close > 1) name = name[1..close];
            return $"{type.Name}.{name.TrimStart('<')}";
        }

        /// <summary>
        /// Every route that sends a transaction and answers it. Before one is added here: does it wait for the send, and does its answer say
        /// what came of it (a refusal by this node's own mempool is a failure with its reason; one no peer took is accepted, and marked)? The
        /// API filter marks the answer when the send goes through TransactionData.RelayOwn while the route runs.
        /// </summary>
        private static readonly string[] Answered =
        {
            "BTCV2.CreateAdnr", "BTCV2.DeleteAdnr", "BTCV2.TokenizeBitcoin", "BTCV2.TransferAdnr", "BTCV2.TransferCoin", "BTCV2.TransferCoinMulti",
            "BTCV2.WithdrawalCoin",
            "DSTV1.CompleteNFTPurchase", "DSTV1.GetDeleteDecShop", "DSTV1.GetPublishDecShop", "DSTV1.GetUpdateDecShop",
            "PrivacyV1.ConsolidateShieldedVBTC", "PrivacyV1.ConsolidateShieldedVFX", "PrivacyV1.PrivateTransferVBTC", "PrivacyV1.PrivateTransferVFX",
            "PrivacyV1.SendRawPrivateTx", "PrivacyV1.ShieldVBTC", "PrivacyV1.ShieldVFX", "PrivacyV1.UnshieldVBTC", "PrivacyV1.UnshieldVFX",
            "RSV1.CallBackReserveAccountTx", "RSV1.PublishReserveAccount", "RSV1.RecoverReserveAccountTx", "RSV1.ReserveTransferNFT", "RSV1.SendReserveTransaction",
            "SCV1.Burn", "SCV1.BurnBypass", "SCV1.CompleteTransferSale", "SCV1.Devolve", "SCV1.Evolve", "SCV1.EvolveSpecific", "SCV1.MintSmartContract",
            "SCV1.TransferNFT", "SCV1.TransferSale",
            "TKV2.BanAddress", "TKV2.BurnToken", "TKV2.CastTokenTopicVote", "TKV2.ChangeTokenContractOwnership", "TKV2.CreateTokenTopic", "TKV2.PauseTokenContract",
            "TKV2.TokenMint", "TKV2.TransferToken",
            "TXV1.CreateAdnr", "TXV1.DeleteAdnr", "TXV1.ReplaceTransactionByFee", "TXV1.SendRawTransaction", "TXV1.SendTransaction", "TXV1.TransferAdnr",
            "V1.SendTransaction", "V1.TurnOffValidator",
            "VBTC.BridgeToBase", "VBTC.BumpWithdrawalFee", "VBTC.CancelWithdrawal", "VBTC.CompleteWithdrawal", "VBTC.CompleteWithdrawalMulti",
            "VBTC.CreateVBTCContract", "VBTC.CreateVBTCContractRaw", "VBTC.ExecuteCompleteWithdrawalRaw", "VBTC.ExecuteS3CVaultMoveRaw", "VBTC.ExitValidator",
            "VBTC.LeadS3CVaultMove", "VBTC.PrivateTransferVBTC", "VBTC.ReleaseWithdrawal", "VBTC.RequestS3CVaultMove", "VBTC.RequestWithdrawal",
            "VBTC.RequestWithdrawalMulti", "VBTC.SendRawBumpWithdrawalFeeTx", "VBTC.SendRawCancelWithdrawalTx", "VBTC.SendRawCompleteWithdrawalTx",
            "VBTC.SendRawCreateContractTx", "VBTC.SendRawReleaseWithdrawalTx", "VBTC.SendRawRequestWithdrawalTx", "VBTC.SendRawS3CVaultMoveTx",
            "VBTC.SendRawTransferVBTCTx", "VBTC.ShieldVBTC", "VBTC.SubmitBridgeExitControl", "VBTC.TransferOwnership", "VBTC.TransferVBTC", "VBTC.TransferVBTCMulti",
            "VBTC.UnshieldVBTC", "VBTC.VoteOnCancellation",
            "VOV1.CastTopicVote", "VOV1.PostNewTopic",
            "Validator.SubmitEvidence",
            "Wallet.PrivateTransferVBTC", "Wallet.PrivateTransferVFX", "Wallet.SendVFX", "Wallet.ShieldVBTC", "Wallet.ShieldVFX", "Wallet.UnshieldVBTC",
            "Wallet.UnshieldVFX", "Wallet.VBTCBridgeForceRetry", "Wallet.VBTCBridgeToBase", "Wallet.VBTCTransfer", "Wallet.VBTCWithdrawBumpFee",
            "Wallet.VBTCWithdrawCancel", "Wallet.VBTCWithdrawComplete", "Wallet.VBTCWithdrawRelease", "Wallet.VBTCWithdrawRequest",
        };

        /// <summary>The routes from which a send can be reached only behind their answer, and why that answer is no less true for it.</summary>
        private static readonly Dictionary<string, string> Behind = new()
        {
            ["BTCV2.TransferOwnership"] = "a retired token: refused before anything is made",
            ["DSTV1.GetSetShopStatus"] = "starts the shop, which sells later",
            ["V1.AddPeer"] = "connects a peer; what comes of its blocks is this node's own work",
            ["V1.ResetValidator"] = "starts a synchronisation; what comes of its blocks is this node's own work",
            ["V1.StartValidating"] = "starts validating; the registration is sent again until it is mined",
            ["VBTC.ExecuteMPCCeremonyRaw"] = "answers that the ceremony started; its state has a route of its own",
            ["VBTC.InitiateMPCCeremony"] = "answers that the ceremony started; its state has a route of its own",
            ["VBTC.StartS3CAutoBridge"] = "answers that the run started; GetS3CAutoBridgeStatus says what came of each send",
            ["Validator.BurnExitProposal"] = "between casters",
            ["Validator.ReceiveCatchUpBlock"] = "between casters",
        };

        /// <summary>A route that can come to send a transaction is on one of the lists above, and nothing else is.</summary>
        [Fact]
        public void EveryRouteThatSends_IsKnown()
        {
            var routes = Routes(Reaching(Sends(), waitedFor: false));
            None("These can send a transaction and are not listed", routes.Except(Answered).Except(Behind.Keys));
            None("These are listed and can no longer send one", Answered.Concat(Behind.Keys).Except(routes));
        }

        /// <summary>
        /// Each waits for its send, and the send comes to the step that hears the peers and marks the answer. A route that starts the send as
        /// a task of its own and answers at once ("has been started") says nothing of what came of it.
        /// </summary>
        [Fact]
        public void EveryRouteThatSends_WaitsForTheSharedStep() =>
            None("These answer before their send has come to the shared step", Answered.Except(Routes(Reaching(Named(typeof(TransactionData), "RelayOwnHeard"), waitedFor: true))));

        /// <summary>Who puts a transaction in the mempool, or sends one to the peers, without the shared step, and why it may.</summary>
        private static readonly Dictionary<string, string> RoundTheStep = new()
        {
            // the step itself
            ["TransactionData..cctor"] = "HearPeers", ["TransactionData.PoolOwnTransaction"] = "its first half", ["TransactionData.SendOwn"] = "the step",
            ["TransactionData.SubmitOwnTransaction"] = "the step; a background sender does not wait for the peers", ["TransactionData.SubmitOwnRecover"] = "the step, for Recover()",
            ["P2PClient.SendTXMempool"] = "the validators' half", ["P2PClient.SendTXMempoolAndHear"] = "the rest of the peers, once one was heard",
            ["WalletService.SendReserveTransaction"] = "the step, for a reserve account", ["PrivacyApiHelper.BroadcastAdmittedPrivateTxAsync"] = "then RelayOwn, for what is already admitted",
            // transactions signed elsewhere: admitted and refused by reason, then RelayOwn
            ["TXV1Controller.SendRawTransaction"] = "raw", ["VBTCController.AdmitRawVbtc"] = "raw", ["VBTCController.SendRawVbtc"] = "raw", ["PrivateRawTxService.SendAsync"] = "raw",
            // what this node sends by itself, with nobody waiting for an answer; what its mempool holds it sends again
            ["TransactionData.SendWaitingAgain"] = "sends what waits again", ["ReserveCallsLeftOut.SendAsync"] = "sends a reserve's call again",
            ["SignedRequestCarry..cctor"] = "sends a request that was signed for again", ["SignedRequestCarry.SendAnewAsync"] = "sends a request that was signed for again",
            ["DkgPriorityFee.SendAsync"] = "a paid creation's fee, sent until it is mined", ["EvidenceWatcher.SubmitAsync"] = "a report",
            ["ValidatorService.SendVBTCV2ReactivationTx"] = "sent again until it is mined", ["ValidatorService.SendVBTCV2RegistrationTx"] = "sent again until it is mined",
            ["VBTCValidatorHeartbeatService.SendHeartbeatTransaction"] = "sent again at the next beat", ["BridgePoolUnlockService.CreateBridgePoolUnlockTx"] = "the casters' own",
            ["VBTCService.CreateBridgeExitToBTCTx"] = "the casters' own", ["VBTCService.CreateBridgeBurnRefundTx"] = "the casters' own",
            ["VBTCService.CreateBridgeExitToBTCCompleteTx"] = "the casters' own", ["VBTCService.CreateBridgeExitToBTCFailTx"] = "the casters' own",
            // waited for where a route asks for it (waitForAPeer)
            ["BtcReportService.SubmitAsync"] = "waits for a peer for a route", ["VBTCCancellationVoteService.CastVote"] = "waits for a peer for a route",
            ["ValidatorController.SubmitEvidence"] = "waits for a peer", ["VBTCService.RequestS3CVaultMove"] = "waits for a peer",
            ["ValidatorService.SendValidatorExit"] = "then RelayOwn",
            // called by nothing
            ["WalletService.VerifyTX"] = "no caller", ["VBTCService.CreateBridgeUnlockTx"] = "no caller",
        };

        /// <summary>
        /// A new sender uses TransactionData.SendOwn, or WalletService.SendTransaction and SendReserveTransaction over it: into the mempool,
        /// then the wallet, then out to the peers, whose answers are heard and mark the route's own.
        /// </summary>
        [Fact]
        public void NothingGoesRoundTheSharedStep()
        {
            var raw = Sends().Where(m => m.Name != "RelayOwnHeard").Concat(Named(typeof(TransactionData), "SubmitOwnTransaction")).ToHashSet();
            var callers = All.Value.Where(x => x.Value.Calls.Overlaps(raw)).Select(x => NameOf(x.Key)).Distinct().ToList();
            None("These put a transaction in the mempool or send it, and are not listed", callers.Except(RoundTheStep.Keys));
            None("These are listed and no longer do", RoundTheStep.Keys.Except(callers));
        }

        /// <summary>Who waits for a send and drops what it says, and why it may.</summary>
        private static readonly Dictionary<string, string> Dropped = new()
        {
            // in the mempool by then: made, whatever the peers say, and what they say marks the answer
            ["ValidatorService.SendValidatorExit -> TransactionData.RelayOwn"] = "it waits", ["VBTCService.CreateBridgeLockTx -> TransactionData.RelayOwn"] = "it waits",
            ["TXV1Controller.SendRawTransaction -> TransactionData.RelayOwn"] = "it waits",
            // the console's commands print the answer themselves
            ["BaseCommand.ProcessCommand -> BaseCommandServices.CreateDnr"] = "printed", ["BaseCommand.ProcessCommand -> BaseCommandServices.DeleteDnr"] = "printed",
            ["BaseCommand.ProcessCommand -> BaseCommandServices.TransferDnr"] = "printed", ["Bitcoin.ProcessCommand -> BitcoinCommand.CreateDnr"] = "printed",
            // loops of this node's own
            ["EvidenceWatcher.RunAsync -> EvidenceWatcher.TickAsync"] = "a loop", ["VBTCCancellationVoteService.VoteLoop -> VBTCCancellationVoteService.RunOnce"] = "a loop",
            ["VBTCCancellationVoteService.VoteLoop -> SignedRequestCarry.ResubmitDueAsync"] = "a loop", ["DkgPriorityFee.MinedAgainAsync -> DkgPriorityFee.SendAsync"] = "sent again until it is mined",
            // retired tokens, refused before anything is made; and called by nothing
            ["TokenizationService.TransferCoin -> WalletService.SendTransaction"] = "retired", ["TokenizationService.TransferCoinMulti -> WalletService.SendTransaction"] = "retired",
            ["TransactionService.SendMultiSigTransactions -> WalletService.SendTransaction"] = "retired", ["ArbiterStartup.Configure -> WalletService.SendTransaction"] = "retired",
            ["VBTCService.CreateBridgeUnlockTx -> TransactionData.AddToPool"] = "no caller",
        };

        /// <summary>What a send says (why it was not sent) is read by whoever waits for it: dropped, the caller reports one its own mempool refused as sent.</summary>
        [Fact]
        public void NothingDropsWhatASendSays()
        {
            var tells = Reaching(Sends(), waitedFor: true).Where(m => m is MethodInfo { ReturnType: { IsGenericType: true } answer } && typeof(Task).IsAssignableFrom(answer)).ToHashSet();
            var dropped = All.Value.SelectMany(x => x.Value.Ignored.Intersect(tells).Select(t => $"{NameOf(x.Key)} -> {NameOf(t)}")).Distinct().ToList();
            None("These wait for a send and drop what it says", dropped.Except(Dropped.Keys));
            None("These are listed and no longer do", Dropped.Keys.Except(dropped));
        }

        private static void None(string what, IEnumerable<string> names)
        {
            var all = names.OrderBy(n => n, StringComparer.Ordinal).ToList();
            Assert.True(all.Count == 0, $"{what}: {string.Join(", ", all)}");
        }

        // What the reader has to tell apart.
        private static Task<string?> Sent() => Task.FromResult<string?>(null);
        private static async Task<string> StartsItAndAnswers() { _ = Task.Run(() => Sent()); await Task.Yield(); return "started"; }
        private static async Task<string> LetsItGo() { _ = Sent(); await Task.Yield(); return "sent"; }
        private static async Task<string> HandsItToTheRunner(string why) { SafeTask.Forget(Sent(), $"{why.Trim()}"); await Task.Yield(); return "sent"; }
        private static async Task<string> DropsWhatItSays() { await Sent(); return "sent"; }
        private static async Task<string> DropsItWithoutTheContext() { await Sent().ConfigureAwait(false); return "sent"; }
        private static async Task<string> SaysIt() => await Sent() ?? "sent";

        [Fact]
        public void TheReader_TellsASendThatIsWaitedForFromOneLetGo()
        {
            var sent = typeof(EverySendIsAnsweredTests).GetMethod(nameof(Sent), Own)!;
            Code Of(string name) => Read(ContractReadingRoutesTests.Calls(typeof(EverySendIsAnsweredTests).GetMethod(name, Own)!).First(m => m.Name == "MoveNext"));

            var started = Assert.Single(Of(nameof(StartsItAndAnswers)).LetGo);
            Assert.Contains(sent, ContractReadingRoutesTests.Calls(started));
            Assert.Equal(sent, Assert.Single(Of(nameof(LetsItGo)).LetGo));
            Assert.Equal(sent, Assert.Single(Of(nameof(HandsItToTheRunner)).LetGo));
            Assert.Equal(sent, Assert.Single(Of(nameof(DropsWhatItSays)).Ignored));
            Assert.Equal(sent, Assert.Single(Of(nameof(DropsItWithoutTheContext)).Ignored));
            var says = Of(nameof(SaysIt));
            Assert.Empty(says.LetGo.Concat(says.Ignored));
            Assert.Contains(sent, says.Calls);
        }
    }
}
