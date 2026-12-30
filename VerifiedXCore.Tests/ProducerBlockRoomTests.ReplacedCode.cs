using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An owner can replace the stored code of a contract while calls and payments that name it wait. Those the new code makes
    /// invalid leave the pool unread once this node knows the code, and until then what is read for them has a share of its own:
    /// the others are proposed as if they were not there.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        private readonly (long, long, long, long, long) _priorReplaced =
            (Globals.EvolveRulesHeight, Globals.PathAuditRulesHeight, Globals.VaultLedgerHeight, Globals.MaxBlockContractReadWork, Globals.TXHeightRule4);

        private void RestoreReplaced()
        {
            (Globals.EvolveRulesHeight, Globals.PathAuditRulesHeight, Globals.VaultLedgerHeight, Globals.MaxBlockContractReadWork, Globals.TXHeightRule4) = _priorReplaced;
            SmartContractMain.DecompileForTests = null;
            RestoreLanes();
        }

        /// <summary>Every rule on stored contract code in force from the next block, and the vault ledger.</summary>
        private async Task StartWithCodeRules()
        {
            ContractReadRules();
            Globals.EvolveRulesHeight = Globals.PathAuditRulesHeight = 1;
            await Start();
            Globals.VaultLedgerHeight = Tip + 1;
            ClockStandsStill();
        }

        private static readonly string[] EvolutionCalls = { "Evolve()", "Devolve()", "ChangeEvolveStateSpecific()" };

        private static List<SmartContractFeatures> EvolvingFeatures() => new()
        {
            new SmartContractFeatures
            {
                FeatureName = FeatureName.Evolving,
                FeatureFeatures = JArray.FromObject(new[]
                {
                    new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" },
                    new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" },
                }),
            },
        };

        private static string CodeOf(string uid, Key minter, bool evolving, string description = "test fixture") =>
            VbtcTestContracts.BuildContractData(uid, minter.Address, evolving ? EvolvingFeatures() : null, name: "Plain", description: description);

        /// <summary><paramref name="code"/> with functions that nothing calls behind it: it reads alike, and counts for its text.</summary>
        private static string Longer(string code, int functions)
        {
            var source = NEW29_ContractCodeTests.Source(code).Replace("\r\n", "\n");
            return NEW29_ContractCodeTests.Body(source + "\n" + string.Concat(Enumerable.Range(0, functions).Select(i => $"function Unused{new string((char)('a' + i % 26), 1 + i / 26)}() : int {{\n return 1\n}}\n")));
        }

        /// <summary><paramref name="code"/> with a function that draws a number: what it answers can differ from one block to the next.</summary>
        private static string Drawing(string code) => NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(code).Replace("\r\n", "\n") + "\nfunction Roll() : int {\n return rand(5)\n}\n");

        private static void Store(string uid, string code, Key minter, Key owner) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = uid, ContractData = code, MinterAddress = minter.Address, OwnerAddress = owner.Address,
        });

        private static void Replace(string uid, string code)
        {
            var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
            contract.ContractData = code;
            SmartContractStateTrei.UpdateSmartContract(contract);
        }

        private static Transaction ContractCall(string function, string uid, string? code, Key by, Key to, long? timestamp = null) => Sign(new Transaction
        {
            FromAddress = by.Address, ToAddress = to.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = code, MD5List = "NA", ToAddress = to.Address } }),
        }, by, timestamp);

        /// <summary>A payment that names the contract <paramref name="uid"/> and carries <paramref name="code"/>.</summary>
        private static Transaction PaymentNaming(string uid, string? code, long? timestamp = null)
        {
            var from = Funded();
            return Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = AKey().Address, Amount = (0.1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                Data = JsonConvert.SerializeObject(new { ContractUID = uid, Data = code }),
            }, from, timestamp);
        }

        /// <summary>The units a producer counts for one transaction by itself.</summary>
        private static long UnitsAlone(Transaction tx)
        {
            using var clock = ContractClock.ForBlock(Now, Tip + 1);
            using var block = ContractReadWork.BeginBlock();
            using var carried = ContractReadWork.Begin();
            LedgerIntegrityRules.ContractBodyAllowed(tx, Tip + 1, inBlock: true);
            return carried.Units + LedgerIntegrityRules.StoredReadUnitsAsJudged(tx, Tip + 1);
        }

        /// <summary>One transaction of each kind a wallet sends that reads contract code or names a contract, a payment and a Recover(), each valid and of a sender of its own.</summary>
        private List<Transaction> OneOfEachKind()
        {
            var list = new List<Transaction>();
            foreach (var function in new[] { "Update()", "Transfer()" }.Concat(EvolutionCalls))
            {
                var (minter, owner) = (Funded(), Funded());
                var uid = NewContractUid();
                var code = CodeOf(uid, minter, evolving: true);
                Store(uid, code, minter, owner);
                list.Add(function == "Transfer()" ? ContractCall(function, uid, code, owner, AKey())
                    : function == "Update()" ? ContractCall(function, uid, CodeOf(uid, minter, evolving: true, "renamed"), owner, owner)
                    : ContractCall(function, uid, CodeOf(uid, minter, evolving: true, "evolved"), minter, owner));
            }
            list.Add(AMint(heavy: false));
            var (named, by) = (NewContractUid(), Funded());
            Store(named, CodeOf(named, by, evolving: false), by, by);
            list.Add(PaymentNaming(named, null));
            var token = TokenUid(900);
            Token(token);
            list.Add(Transfer(Holder(token), token, AKey().Address, Now));
            foreach (var type in new[] { TransactionType.VBTC_V2_TRANSFER, TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST })
                list.Add(OnAVault(type));
            list.Add(Pay(Funded(), 0));
            list.Add(Recover(AReserve()));
            return list;
        }

        /// <summary>A holder's transfer, bridge lock or withdrawal request on a vault of its own that the chain does not watch.</summary>
        private static Transaction OnAVault(TransactionType type)
        {
            var (holder, uid) = (Funded(), NewContractUid());
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, OwnerAddress = AKey().Address, ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = new() { new() { FromAddress = "+", ToAddress = holder.Address, Amount = 0.002M } },
            });
            var to = type == TransactionType.VBTC_V2_TRANSFER ? AKey().Address : holder.Address;
            return Sign(new Transaction
            {
                FromAddress = holder.Address, ToAddress = to, Amount = 0.0M, Nonce = 0, TransactionType = type,
                Data = type switch
                {
                    TransactionType.VBTC_V2_TRANSFER => JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = holder.Address, ToAddress = to, Amount = 0.001M }),
                    TransactionType.VBTC_V2_BRIDGE_LOCK => JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = uid, LockId = Guid.NewGuid().ToString("N"),
                        Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x" + new string('1', 40) }),
                    _ => JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = uid, BTCAddress = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4",
                        Amount = 0.001M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
                },
            }, holder);
        }

        /// <summary>The node restarted: what it kept in memory of the code and of the transactions is gone.</summary>
        private static void ForgetWhatWasJudged()
        {
            ContractAdmissionReads.Forget();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            CandidateFacts.ForgetAllForTests();
        }

        /// <summary>Counts how often each stored or carried body is run.</summary>
        private static System.Collections.Concurrent.ConcurrentDictionary<string, int> CountRuns()
        {
            var runs = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            SmartContractMain.DecompileForTests = body => runs.AddOrUpdate(body, 1, (_, n) => n + 1);
            return runs;
        }

        /// <summary><paramref name="tx"/> at <paramref name="times"/> its fee.</summary>
        private static Transaction Dearer(Transaction tx, Key by, decimal times)
        {
            tx.Fee = (tx.Fee * times).ToNormalizeDecimal();
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Priv, by.Pub);
            return tx;
        }

        /// <summary>
        /// Evolutions of contracts whose owners have since stored code without the Evolving feature, each by a sender of its own and at a
        /// better fee than the others: every one of the others is in the next proposal, however many wait, and the evolutions leave the
        /// pool. So it is for those that come after the node has restarted, which knows nothing of the evolutions any more. Their senders
        /// pay for what was read and no more, also where the code before could have answered otherwise at another time (<paramref name="drew"/>).
        /// </summary>
        [Theory]
        [InlineData("Evolve()", 15, false)]
        [InlineData("Evolve()", 60, false)]
        [InlineData("Evolve()", 60, true)]
        [InlineData("Devolve()", 15, false)]
        [InlineData("Devolve()", 60, false)]
        [InlineData("ChangeEvolveStateSpecific()", 15, false)]
        [InlineData("ChangeEvolveStateSpecific()", 60, false)]
        [InlineData("Evolve()", 15, false, true)]
        [InlineData("Evolve()", 60, false, true)]
        public async Task EvolutionsOfContractsThatNoLongerEvolve_TakeNoOthersPlace(string function, int waiting, bool restarted, bool drew = false)
        {
            try
            {
                await StartWithCodeRules();
                var others = OneOfEachKind();
                Globals.MaxBlockContractReadWork = others.Sum(UnitsAlone) / 9 * 13;
                var (evolutions, flat) = (new List<Transaction>(), new List<(string Uid, string Code)>());
                for (var i = 0; i < waiting; i++)
                {
                    var (minter, owner) = (Funded(), Funded());
                    var uid = NewContractUid();
                    var stored = CodeOf(uid, minter, evolving: true);
                    Store(uid, drew ? Drawing(stored) : stored, minter, owner);
                    var call = Dearer(ContractCall(function, uid, CodeOf(uid, minter, evolving: true, "evolved"), minter, owner, Now - 60), minter, 30M);
                    Assert.True(await PeerTakes(call), function);
                    Assert.Equal(drew, ContractAdmissionReads.CodeCanChange(call.Hash));
                    evolutions.Add(call);
                    flat.Add((uid, CodeOf(uid, minter, evolving: false)));
                }
                foreach (var (uid, code) in flat) Replace(uid, code);
                if (restarted) ForgetWhatWasJudged();
                foreach (var tx in others) Assert.True(await PeerTakes(tx), tx.TransactionType + " " + tx.Data);

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(others, t => Assert.True(chosen.Contains(t.Hash), t.TransactionType + " " + t.Data));
                Assert.All(evolutions, t => Assert.DoesNotContain(t.Hash, chosen));
                // The senders did nothing wrong: at most the one read is counted against each, not the quarter that code which changes by itself costs.
                if (!restarted) Assert.All(evolutions, t => Assert.True(ContractAdmissionReads.UnitsOf(t.FromAddress) < ContractAdmissionReads.MostUnitsPerSender / 4));
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>
        /// Evolutions of one contract that no longer evolves, once the code its owner stored was read: each leaves the pool with no code run,
        /// and says why as the full check does. One contract that still evolves keeps its calls.
        /// </summary>
        [Fact]
        public async Task AnEvolutionOfAContractThatNoLongerEvolves_LeavesThePoolUnread_OnceItsCodeIsKnown()
        {
            try
            {
                await StartWithCodeRules();
                var (minter, owner) = (Funded(), Funded());
                var uid = NewContractUid();
                Store(uid, CodeOf(uid, minter, evolving: true), minter, owner);
                var calls = EvolutionCalls.Select((f, i) => ContractCall(f, uid, CodeOf(uid, minter, evolving: true, "evolved " + i), minter, owner)).ToList();
                foreach (var tx in calls)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                }
                Assert.All(calls, tx => Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(tx)));

                Replace(uid, CodeOf(uid, minter, evolving: false));
                // Nothing has read the new code yet: the full check tells, and leaves what it found.
                Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(calls[0]));
                var (valid, refusal) = await TransactionValidatorService.VerifyTX(calls[0], blockVerify: true, blockHeight: Tip + 1);
                Assert.False(valid);
                Assert.Equal("Only a contract with the Evolving feature can be evolved or devolved.", refusal);

                var runs = CountRuns();
                Assert.All(calls, tx => Assert.Equal(refusal, new ProposalPrecheck(Tip + 1).DeadReason(tx)));
                Assert.Empty(runs);

                // The code that evolves again, or below the rule: nothing is refused.
                Globals.EvolveRulesHeight = Tip + 2;
                Assert.All(calls, tx => Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(tx)));
                Globals.EvolveRulesHeight = 1;
                Replace(uid, CodeOf(uid, minter, evolving: true, "again"));
                Assert.All(calls, tx => Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(tx)));
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>
        /// The owner's Update() was judged here as any transaction is, or it stored no code at all: the evolutions that waited leave the pool with
        /// no read of any code, not even one, and the full check gives the same reason.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AfterAnUpdateThisNodeJudged_TheEvolutionsItMadeInvalidLeaveUnread(bool empty)
        {
            try
            {
                await StartWithCodeRules();
                var (minter, owner) = (Funded(), Funded());
                var uid = NewContractUid();
                Store(uid, CodeOf(uid, minter, evolving: true), minter, owner);
                var calls = EvolutionCalls.Select((f, i) => ContractCall(f, uid, CodeOf(uid, minter, evolving: true, "evolved " + i), minter, owner)).ToList();
                foreach (var tx in calls)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                }
                var plain = empty ? "" : CodeOf(uid, minter, evolving: false);
                if (!empty)
                {
                    var (taken, why) = await TransactionValidatorService.VerifyTX(ContractCall("Update()", uid, plain, owner, owner));
                    Assert.True(taken, why);
                }
                Replace(uid, plain);

                var runs = CountRuns();
                var reasons = calls.Select(tx => new ProposalPrecheck(Tip + 1).DeadReason(tx)).ToList();
                Assert.Empty(runs);
                foreach (var (tx, reason) in calls.Zip(reasons))
                {
                    var (valid, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1);
                    Assert.False(valid);
                    Assert.Equal(why, reason);
                }
                // A contract that is not there: its own rule tells, not this one.
                Assert.NotEqual(reasons[0], new ProposalPrecheck(Tip + 1).DeadReason(ContractCall("Evolve()", NewContractUid(), CodeOf(uid, minter, evolving: true), minter, owner)));
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>A plain contract, payments that name it and carry code of their own, and what it and they count.</summary>
        private async Task<(string Uid, Key Owner, List<Transaction> Payments, string Grown)> PaymentsNamingOneContract(int waiting, IReadOnlyCollection<Transaction> others)
        {
            var owner = Funded();
            var uid = NewContractUid();
            Store(uid, CodeOf(uid, owner, evolving: false), owner, owner);
            var carried = Longer(CodeOf(NewContractUid(), owner, evolving: false), 900);
            var grown = Longer(CodeOf(uid, owner, evolving: false), 900);
            // A block has room for the payment with the code stored now, not with the longer one; and for all the others.
            var before = UnitsAlone(PaymentNaming(uid, carried));
            Replace(uid, grown);
            var after = UnitsAlone(PaymentNaming(uid, carried));
            Replace(uid, CodeOf(uid, owner, evolving: false));
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            var room = (before + after) / 2;
            Assert.True(others.Sum(UnitsAlone) < room, $"{others.Sum(UnitsAlone)} {before} {after}");
            Globals.MaxBlockContractReadWork = room / 9 * 10;
            var payments = new List<Transaction>();
            for (var i = 0; i < waiting; i++)
            {
                var from = Funded();
                var tx = Dearer(Sign(new Transaction
                {
                    FromAddress = from.Address, ToAddress = AKey().Address, Amount = (0.1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                    Data = JsonConvert.SerializeObject(new { ContractUID = uid, Data = carried }),
                }, from, Now - 60), from, 30M);
                Assert.True(await PeerTakes(tx));
                payments.Add(tx);
            }
            return (uid, owner, payments, grown);
        }

        /// <summary>
        /// Payments that name a contract whose owner has since stored longer code, so that no block has room for the code of both: every other
        /// transaction is in the next proposal, however many of them wait, and they leave the pool with that code run once.
        /// </summary>
        [Theory]
        [InlineData(10, false)]
        [InlineData(40, false)]
        [InlineData(40, true)]
        public async Task PaymentsThatFitNoBlockSinceTheirContractsCodeGrew_TakeNoOthersPlace(int waiting, bool restarted)
        {
            try
            {
                await StartWithCodeRules();
                var others = OneOfEachKind();
                var (uid, _, payments, grown) = await PaymentsNamingOneContract(waiting, others);
                Replace(uid, grown);
                if (restarted) ForgetWhatWasJudged();
                foreach (var tx in others) Assert.True(await PeerTakes(tx), tx.TransactionType + " " + tx.Data);
                var full = 0;
                TransactionData.FullCheckingForTests = tx => { if (payments.Any(p => p.Hash == tx.Hash)) full++; };

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(others, t => Assert.True(chosen.Contains(t.Hash), t.TransactionType + " " + t.Data));
                Assert.All(payments, t => Assert.DoesNotContain(t.Hash, chosen));
                Assert.InRange(full, 1, 2);
                if (restarted) return;
                await Proposed();
                Assert.All(payments, t => Assert.False(InPool(t)));
                Assert.InRange(full, 1, 2);
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>
        /// The node restarts while both wait, those the new code made invalid and the others, and knows nothing of either: each is read once, a
        /// share of a proposal at a time. The invalid ones leave the pool, and every other is proposed.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AfterARestart_TheInvalidOnesLeaveThePool_AndEveryOtherIsProposed(bool payments)
        {
            try
            {
                await StartWithCodeRules();
                var others = OneOfEachKind();
                var invalid = new List<Transaction>();
                const int waiting = 10;
                if (payments)
                {
                    var (uid, _, naming, grown) = await PaymentsNamingOneContract(waiting, others);
                    invalid = naming;
                    Replace(uid, grown);
                }
                else
                {
                    Globals.MaxBlockContractReadWork = others.Sum(UnitsAlone) / 9 * 13;
                    for (var i = 0; i < waiting; i++)
                    {
                        var (minter, owner) = (Funded(), Funded());
                        var uid = NewContractUid();
                        Store(uid, CodeOf(uid, minter, evolving: true), minter, owner);
                        var call = Dearer(ContractCall("Evolve()", uid, CodeOf(uid, minter, evolving: true, "evolved"), minter, owner, Now - 60), minter, 30M);
                        Assert.True(await PeerTakes(call));
                        invalid.Add(call);
                        Replace(uid, CodeOf(uid, minter, evolving: false));
                    }
                }
                foreach (var tx in others) Assert.True(await PeerTakes(tx), tx.TransactionType + " " + tx.Data);
                ForgetWhatWasJudged();

                Assert.InRange(await ProposalTheyAreIn(others, waiting + 1), 1, waiting + 1);
                for (var i = 0; i < waiting && invalid.Any(InPool); i++) await Proposed();
                Assert.All(invalid, t => Assert.False(InPool(t)));
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>
        /// The same through blocks: the owner's Update() comes in from a peer and is mined, the payments that name the contract fit no block after
        /// it, and the next block has every other transaction. Peers take both blocks.
        /// </summary>
        [Fact]
        public async Task OnceAnUpdateIsMined_TheNextBlockHasEveryOtherTransaction()
        {
            try
            {
                await StartWithCodeRules();
                var others = OneOfEachKind();
                var (uid, owner, payments, grown) = await PaymentsNamingOneContract(12, others);
                var update = Dearer(ContractCall("Update()", uid, grown, owner, owner), owner, 1_000M);
                Assert.True(await PeerTakes(update));
                var first = await CraftAndRelay();
                Assert.Contains(first.Transactions, t => t.Hash == update.Hash);
                Assert.Equal(grown, SmartContractStateTrei.GetSmartContractState(uid)!.ContractData);
                var left = payments.Where(p => first.Transactions.All(t => t.Hash != p.Hash)).ToList();
                Assert.InRange(left.Count, 10, 12);

                foreach (var tx in others) Assert.True(await PeerTakes(tx), tx.TransactionType + " " + tx.Data);
                var second = (await CraftAndRelay()).Transactions.Select(t => t.Hash).ToHashSet();

                Assert.All(others, t => Assert.True(second.Contains(t.Hash), t.TransactionType + " " + t.Data));
                Assert.All(left, t => Assert.DoesNotContain(t.Hash, second));
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>
        /// From ContractTextReadCountHeight a carried body counts for two reads and no more for four. What a payment counted before says
        /// nothing from there on: one that a block has room for by the new count is not refused for the old.
        /// </summary>
        [Fact]
        public async Task WhatAPaymentCountedBeforeTheCountChanged_DoesNotRefuseIt()
        {
            try
            {
                await StartWithCodeRules();
                Globals.ContractTextReadCountHeight = Tip + 2;
                var owner = Funded();
                var uid = NewContractUid();
                Store(uid, CodeOf(uid, owner, evolving: false), owner, owner);
                var payment = PaymentNaming(uid, Longer(CodeOf(NewContractUid(), owner, evolving: false), 900));
                Assert.True(await PeerTakes(payment));
                var before = ContractAdmissionReads.BlockUnitsOf(payment.Hash)!.Value;
                Replace(uid, Longer(CodeOf(uid, owner, evolving: false), 100));

                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false)); // the next block is the first the new count is for
                Assert.Equal(Globals.ContractTextReadCountHeight, Tip + 1);
                var now = UnitsAlone(payment); // (which reads the new stored code, so that this node knows it)
                Assert.True(now < before, $"{now} {before}");
                Globals.MaxBlockContractReadWork = (before / 9 + 1) * 10; // room for it by the new count, and by the old for its own code alone
                var (valid, why) = await TransactionValidatorService.VerifyTX(payment, blockVerify: true, blockHeight: Tip + 1);
                Assert.True(valid, why);
                Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(payment));
                Assert.Contains((await Proposed()).Select(t => t.Hash), h => h == payment.Hash);
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>
        /// The owner stores other code that still leaves room for them: the payments that name the contract, and a call on it, are proposed as before.
        /// </summary>
        [Fact]
        public async Task WhatNamesAContractWithNewCode_IsStillProposed_WhereItIsStillValid()
        {
            try
            {
                await StartWithCodeRules();
                var others = OneOfEachKind();
                var (uid, _, payments, _) = await PaymentsNamingOneContract(1, others);
                var (minter, owner) = (Funded(), Funded());
                var evolving = NewContractUid();
                Store(evolving, CodeOf(evolving, minter, evolving: true), minter, owner);
                var call = ContractCall("Evolve()", evolving, CodeOf(evolving, minter, evolving: true, "evolved"), minter, owner);
                Assert.True(await PeerTakes(call));
                Replace(uid, CodeOf(uid, AKey(), evolving: false, "other text"));
                Replace(evolving, CodeOf(evolving, minter, evolving: true, "other text"));
                Assert.InRange(await ProposalTheyAreIn(payments.Append(call).ToList(), 2), 1, 2);
            }
            finally { RestoreReplaced(); }
        }

        /// <summary>A vote whose sender has spent what a vote needs since it came: refused by the quick check as by the full one.</summary>
        [Fact]
        public async Task AVoteWhoseSenderNoLongerHoldsTheBalanceItNeeds_LeavesThePool()
        {
            var prior = (Globals.BlocksDownloadSlim.CurrentCount, Globals.BlocksDownloadV2Slim.CurrentCount);
            await Start();
            Assert.True(prior is { Item1: > 0, Item2: > 0 }); // this node downloads no blocks
            var topic = Guid.NewGuid().ToString("N");
            TopicTrei.GetTopics()!.InsertSafe(new TopicTrei
            {
                TopicUID = topic, TopicName = "t", TopicDescription = "d", TopicOwnerAddress = Producer.Address, TopicOwnerSignature = "s", BlockHeight = Tip,
                TopicCreateDate = DateTime.UtcNow, VotingEndDate = DateTime.UtcNow.AddDays(30), VoterType = TopicVoterType.Validator, VoteTopicCategory = VoteTopicCategories.Other,
            });
            var voter = Funded(ValidatorService.ValidatorRequiredAmount() + 1M);
            var vote = Sign(new Transaction
            {
                FromAddress = voter.Address, ToAddress = "Vote_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.VOTE,
                Data = JsonConvert.SerializeObject(new { Function = "TopicVote()", Vote = new { TopicUID = topic, Address = voter.Address, VoteType = VoteType.Yes } }),
            }, voter);
            foreach (var enough in new[] { true, false })
            {
                if (!enough)
                {
                    var account = StateData.GetSpecificAccountStateTrei(voter.Address)!;
                    account.Balance = ValidatorService.ValidatorRequiredAmount();
                    StateData.GetAccountStateTrei().UpdateSafe(account);
                }
                var (valid, why) = await TransactionValidatorService.VerifyTX(vote, blockVerify: true, blockHeight: Tip + 1);
                Assert.True(valid == enough, why);
                Assert.Equal(enough, new ProposalPrecheck(Tip + 1).DeadReason(vote) == null);
            }
        }

        /// <summary>
        /// The quick check against the full one, for every kind and for stored code of every sort: whatever it refuses, the full check
        /// refuses for the same reason, or the transaction fits no block; one a block can take it lets through, whether this node knows the
        /// code or not.
        /// </summary>
        [Fact]
        public async Task TheQuickCheckRefusesOnlyWhatTheFullCheckRefuses_WhateverCodeIsStoredSince()
        {
            try
            {
                await StartWithCodeRules();
                var (refused, taken) = (0, 0);
                foreach (var function in EvolutionCalls.Concat(new[] { "Update()", "Transfer()", "" }))
                    foreach (var sort in new[] { "same", "evolving", "plain", "longer", "longer evolving", "never alike", "does not compile", "none" })
                    {
                        var (minter, owner) = (Funded(), Funded());
                        var uid = NewContractUid();
                        var first = CodeOf(uid, minter, evolving: true);
                        Store(uid, first, minter, owner);
                        var tx = function == "" ? PaymentNaming(uid, Longer(CodeOf(NewContractUid(), minter, evolving: false), 400))
                            : function == "Transfer()" ? ContractCall(function, uid, first, owner, AKey())
                            : function == "Update()" ? ContractCall(function, uid, Longer(CodeOf(uid, minter, evolving: true, "renamed"), 400), owner, owner)
                            : ContractCall(function, uid, Longer(CodeOf(uid, minter, evolving: true, "evolved"), 400), minter, owner);
                        Globals.MaxBlockContractReadWork = 12_000_000;
                        var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                        Assert.True(ok, $"{function} {sort}: {why}");
                        var now = sort switch
                        {
                            "same" => first,
                            "evolving" => CodeOf(uid, minter, evolving: true, "other"),
                            "plain" => CodeOf(uid, minter, evolving: false),
                            "longer" => Longer(CodeOf(uid, minter, evolving: false), 400),
                            "longer evolving" => Longer(CodeOf(uid, minter, evolving: true, "other"), 400),
                            "never alike" => Drawing(CodeOf(uid, minter, evolving: false)),
                            "does not compile" => NEW29_ContractCodeTests.Body("var x = = 1\n"),
                            _ => "",
                        };
                        Replace(uid, now);
                        foreach (var tight in new[] { false, true })
                        {
                            // Tight: room for what the transaction counted when it came, and a little more.
                            Globals.MaxBlockContractReadWork = tight ? ContractAdmissionReads.BlockUnitsOf(tx.Hash)!.Value / 9 * 11 : 12_000_000;
                            foreach (var known in new[] { false, true })
                            {
                                if (!known) LedgerIntegrityRules.ForgetStoredFeatureReads(); // nothing read of any code
                                var quick = new ProposalPrecheck(Tip + 1).DeadReason(tx);
                                if (!known) Assert.Equal(sort == "none" && EvolutionCalls.Contains(function), quick != null); // no code to read, so no read is needed
                                if (known && EvolutionCalls.Contains(function) && sort is "plain" or "longer") Assert.NotNull(quick);
                                var (valid, reason) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1);
                                var fits = UnitsAlone(tx) <= Globals.MaxBlockContractReadWork / 10 * 9;
                                if (quick == null) taken++;
                                else
                                {
                                    refused++;
                                    Assert.False(valid && fits, $"{function} {sort}, tight {tight}, known {known}: {quick}");
                                    if (!valid) Assert.Equal(reason, quick);
                                }
                            }
                        }
                    }
                Assert.True(refused >= 10 && taken >= 40, $"{refused} {taken}");
            }
            finally { RestoreReplaced(); }
        }
    }
}
