using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using VerifiedXCore.Arbiter;
using VerifiedXCore.Models;
using VerifiedXCore.Trillium;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>The list of the routes that read contract code (ContractReadingRoutes), held against the compiled code and the hosts' routes.</summary>
    [Trait("Category", "CodeRules")]
    public class ContractReadingRoutesTests
    {
        /// <summary>Routes from which a read can be reached, and that are held back only once they were seen to read.</summary>
        private static readonly string[] OnlyAtTimes =
        {
            // what they start reads after they have answered
            "DSTV1.ConnectToDecShop", "DSTV1.GetSetShopStatus", "V1.AddPeer", "V1.ResetValidator", "V1.StartValidating", "VBTC.ExecuteMPCCeremonyRaw",
            "VBTC.InitiateMPCCeremony", "VBTC.StartS3CAutoBridge", "WebShopV1.ConnectToDecShop",
            // a check beside their work: what a sender's waiting transactions spend, whether this validator still keeps its bond or a vault's share
            "PrivacyV1.SendRawPrivateTx", "TXV1.SendRawTransaction", "V1.GetDecryptWallet", "Wallet.VBTCBridgeRefund", "Wallet.VBTCBridgeRefundSignatures", "Wallet.VBTCBridgeRetry",
            // a restore of the wallet's contracts that it never makes: it saves nothing
            "V1.CreateSignatureFromPrivateKey",
        };

        /// <summary>
        /// Where the search ends: what is read to judge or apply takes no place, a node's start is no route's work, and leaving validation
        /// (any route that sends can come to it) asks for the bond only. Nor does it go past which of a sender's waiting transactions still
        /// count (StillCovered): any route that sends can come to that too, and it is asked only where they come to a limit or take more
        /// than the sender has. Its reads take their places, and a route seen to come to one is held back from then on.
        /// </summary>
        private static readonly string[] Ends = { "VerifyTX", "ValidateBlock", "ProcessTxPool", "UpdateTreis", "Main", "StopValidating", "StopValidatingAsync", "StillCovered" };

        /// <summary>A route that can come to read contract code is on the list, or among those above. A new one fails here.</summary>
        [Fact]
        public void EveryRouteThatCanReadContractCode_IsKnown()
        {
            var routes = RoutesThatReach(typeof(ContractRequestReads).GetMethod(nameof(ContractRequestReads.Place), Own)!);
            var listed = ContractReadingRoutes.Names.Where(n => !n.StartsWith('/')).Concat(OnlyAtTimes);
            None("These can come to read contract code and are not listed", routes.Except(listed));
            None("These are listed and can no longer come to read contract code", listed.Except(routes));
        }

        /// <summary>A route that can come to go over the contracts of the state is held back too, whether it reads their code or not.</summary>
        [Fact]
        public void EveryRouteThatCanListTheContracts_IsKnown()
        {
            var contracts = typeof(SmartContractStateTrei);
            var routes = RoutesThatReach(contracts.GetMethods(Own).Where(m => m.Name is nameof(SmartContractStateTrei.GetSmartContractsOwnedByAddress)
                or nameof(SmartContractStateTrei.GetvBTCSmartContracts) or nameof(SmartContractStateTrei.WithLedgerNaming) or nameof(SmartContractStateTrei.All)).ToArray());
            var listed = ContractReadingRoutes.Names.Concat(ContractReadingRoutes.Listings).Concat(OnlyAtTimes);
            None("These can come to go over the contracts and are not listed", routes.Except(listed));
            None("These are listed and can no longer come to go over the contracts", ContractReadingRoutes.Listings.Except(routes));
        }

        /// <summary>Names every route (Assert.Empty shows the first five).</summary>
        private static void None(string what, IEnumerable<string> routes)
        {
            var all = routes.OrderBy(r => r, StringComparer.Ordinal).ToList();
            Assert.True(all.Count == 0, $"{what}: {string.Join(", ", all)}");
        }

        /// <summary>The routes from which one of these methods can be reached, by the compiled code.</summary>
        private static HashSet<string> RoutesThatReach(params MethodBase[] methods)
        {
            var callers = new Dictionary<MethodBase, List<MethodBase>>();
            foreach (var type in typeof(Globals).Assembly.GetTypes())
                foreach (var method in type.GetMethods(Own).Cast<MethodBase>().Concat(type.GetConstructors(Own)))
                    foreach (var called in Calls(method))
                        (callers.TryGetValue(called, out var known) ? known : callers[called] = new()).Add(method);
            var reached = new HashSet<MethodBase>(methods);
            for (var next = new Queue<MethodBase>(reached); next.Count > 0;)
                foreach (var caller in callers.TryGetValue(next.Dequeue(), out var known) ? known : new())
                    if (!Ends.Any(e => caller.Name == e || caller.DeclaringType!.Name.StartsWith($"<{e}>")) && reached.Add(caller))
                        next.Enqueue(caller);
            return reached.Where(m => m.DeclaringType!.IsSubclassOf(typeof(ControllerBase)) && LockedWalletPolicyTests.AllApiActions().Contains(NameOf(m))).Select(NameOf).ToHashSet();
        }

        /// <summary>Each name on the list is one of a route as the door names it.</summary>
        [Fact]
        public void EveryNameOnTheList_IsARoutes()
        {
            var routes = new[] { new WebHostBuilder().UseStartup<Startup>(), new WebHostBuilder().UseStartup<ArbiterStartup>() }.SelectMany(b =>
            {
                using var host = new TestServer(b);
                return host.Services.GetRequiredService<EndpointDataSource>().Endpoints.Select(ContractReadingRoutes.NameOf).ToList();
            }).ToHashSet();
            Assert.Empty(ContractReadingRoutes.Names.Concat(ContractReadingRoutes.Listings).Where(n => !routes.Contains(n)));
        }

        private static string NameOf(MethodBase action) => $"{action.DeclaringType!.Name[..^"Controller".Length]}.{action.Name}";

        private const BindingFlags Own = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)!).ToDictionary(c => c.Value);

        /// <summary>The methods of this assembly that a method's compiled code names: those it calls, and those it makes a delegate or a task of.</summary>
        internal static IEnumerable<MethodBase> Calls(MethodBase method)
        {
            if (method.GetCustomAttribute<StateMachineAttribute>() is { } machine) yield return machine.StateMachineType.GetMethod("MoveNext", Own)!;
            foreach (var (_, names) in Instructions(method))
                if (names != null && AsWritten(method, names) is { } called) yield return called;
        }

        /// <summary>A method's compiled code, instruction by instruction, with the method an instruction names (of any assembly).</summary>
        internal static IEnumerable<(OpCode Op, MethodBase? Names)> Instructions(MethodBase method)
        {
            if (method.GetMethodBody()?.GetILAsByteArray() is not { } code) yield break;
            for (var at = 0; at < code.Length;)
            {
                short value = code[at++];
                if (value == 0xFE) value = (short)(0xFE00 | code[at++]);
                var operand = Codes[value].OperandType;
                yield return (Codes[value], operand is OperandType.InlineMethod or OperandType.InlineTok ? Named(method, BitConverter.ToInt32(code, at)) : null);
                at += operand switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(code, at),
                    _ => 4,
                };
            }
        }

        private static MethodBase? Named(MethodBase by, int token) =>
            by.Module.ResolveMember(token, by.DeclaringType!.IsGenericType ? by.DeclaringType.GetGenericArguments() : null, by.IsGenericMethod ? by.GetGenericArguments() : null) as MethodBase;

        /// <summary>A method of this assembly as it is written, not as it is used; null for one of another.</summary>
        internal static MethodBase? AsWritten(MethodBase by, MethodBase called) =>
            called.Module == by.Module ? by.Module.ResolveMethod(called.MetadataToken) : null;
    }
}
