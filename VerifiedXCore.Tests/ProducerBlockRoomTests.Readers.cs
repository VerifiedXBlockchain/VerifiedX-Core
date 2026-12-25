using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The block's contract read allowance among the rows that may read code: from Globals.ContractBlockReadBudgetHeight they
    /// take their turns with the rest lane's readers, whatever their type, and the readers' order leaves no honest reader out
    /// for good behind cheaper reads.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        /// <summary>The contract read rules of the devnet in force from the next block, the read allowance among them.</summary>
        private static void ContractReadRules()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = 1;
            Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = Globals.TypeDefinedFieldsHeight = 1;
            Globals.ContractBlockReadBudgetHeight = 1;
        }

        private static string NewContractUid() => Guid.NewGuid().ToString("N") + ":" + Now;

        /// <summary>A contract body whose reading costs a block's allowance: <paramref name="calls"/> calls of a thousand-line function, and 60 functions of <paramref name="chain"/> steps, then <paramref name="tail"/>.</summary>
        private static string HeavyBody(string uid, string minter, int calls, int chain, string tail = "")
        {
            static string Name(int i) { var s = ""; do { s = (char)('a' + i % 26) + s; i /= 26; } while (i > 0); return s; }
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, minter, null, name: "Plain")).Replace("\r\n", "\n");
            var leaf = "function Leaf() : int {\n var a = 0\n" + string.Concat(Enumerable.Repeat(" a = a + 1\n", 1_000)) + " return a\n}\n";
            var heavy = "function Heavy() : int { return " + string.Join(" + ", Enumerable.Repeat("Leaf()", calls)) + " }\n";
            var chains = chain == 0 ? "" : string.Concat(Enumerable.Range(0, 60).Select(f => "function Chain" + Name(f) + "() : int {\n var q = 0\n q = " + string.Concat(Enumerable.Repeat("q = ", chain)) + "1\n return q\n}\n"));
            return NEW29_ContractCodeTests.Body(source.Replace("   return SmartContractUID\n", "   var heavy = Heavy()\n   return SmartContractUID\n", StringComparison.Ordinal) + "\n" + leaf + heavy + chains + tail);
        }

        /// <summary>A mint of a contract of its own by a funded sender; with <paramref name="heavy"/>, one whose code takes a large part of the allowance.</summary>
        private static Transaction AMint(bool heavy, long? timestamp = null)
        {
            var minter = Funded();
            var uid = NewContractUid();
            return Sign(new Transaction
            {
                FromAddress = minter.Address, ToAddress = minter.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = heavy ? HeavyBody(uid, minter.Address, 1, 0) : VbtcTestContracts.BuildContractData(uid, minter.Address, null, name: "Plain") } }),
            }, minter, timestamp);
        }

        /// <summary>A validator's heartbeat or registration as a validator sends it; with <paramref name="code"/>, a field carrying contract code too.</summary>
        private static Transaction AValidatorRow(TransactionType type, string? code)
        {
            var v = AKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 60_000M, Nonce = 0 });
            var data = JObject.FromObject(new
            {
                ValidatorAddress = v.Address, IPAddress = "203.113.7.9", FrostPublicKey = v.Pub,
                BaseAddress = VerifiedXCore.Bitcoin.Services.ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(v.Pub),
                RegistrationBlockHeight = Tip, IsS3C = false, Signature = SignatureService.CreateSignature(v.Address, v.Priv, v.Pub),
            });
            if (type == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) { data.Remove("RegistrationBlockHeight"); data["ReactivationBlockHeight"] = Tip; data["PreviousIPAddress"] = ""; }
            if (code != null) data["Data"] = code;
            var tx = new Transaction { Timestamp = Now, FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0, TransactionType = type, Data = data.ToString(Formatting.None) };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Priv, v.Pub);
            return tx;
        }

        /// <summary>The transactions a producer puts in the next block, as BlockchainData.CraftNewBlock chooses them (within the cap and the read allowance).</summary>
        private static async Task<List<Transaction>> Proposed()
        {
            var (height, now) = (Tip + 1, Now);
            List<Transaction> passed;
            using (ContractClock.ForBlock(now, height)) passed = await TransactionData.ProcessTxPool();
            return LedgerIntegrityRules.WithinContractReadBudget(LedgerIntegrityRules.WithinTransactionCap(passed, 1, height), height, now);
        }

        /// <summary>Proposals until <paramref name="all"/> are in one (each proposal's rows then leave the pool, as a block takes them): the proposal they are in, or 0 after <paramref name="most"/>.</summary>
        private static async Task<int> ProposalTheyAreIn(IReadOnlyCollection<Transaction> all, int most)
        {
            var waiting = all.Select(t => t.Hash).ToHashSet();
            for (var proposal = 1; proposal <= most; proposal++)
            {
                var chosen = await Proposed();
                waiting.ExceptWith(chosen.Select(t => t.Hash));
                if (waiting.Count == 0) return proposal;
                foreach (var t in chosen) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash); // a block takes them
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
            return 0;
        }

        /// <summary>
        /// Right after a restart, when this node has counted no row's reads: 12 valid payments carrying heavy contract code,
        /// older than two larger mints, keep them out of no proposal: both are in the first.
        /// </summary>
        [Fact]
        public async Task AfterARestart_LargerMints_AreProposedFirst_BesidePaymentsCarryingHeavyCode()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var now = Now;
                for (var i = 0; i < 12; i++)
                {
                    var from = Funded();
                    var bodies = Enumerable.Range(0, 21).Select(_ => new { Data = HeavyBody(NewContractUid(), from.Address, 1, 13, "\nvar x = = 1\n") }).ToArray(); // each with a line that does not compile
                    var payment = Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = AKey().Address, Amount = (0.1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                        Data = JsonConvert.SerializeObject(bodies),
                    }, from, now - 100 + i);
                    Assert.True(await PeerTakes(payment), "a payment carrying code is taken");
                }
                var mints = new[] { AMint(heavy: true, now - 20), AMint(heavy: true, now - 19) };
                foreach (var m in mints) Assert.True(await PeerTakes(m));
                ContractAdmissionReads.Forget(); // a node just restarted has counted none of their reads
                Assert.Null(ContractAdmissionReads.BlockUnitsOf(mints[0].Hash));

                Assert.Equal(1, await ProposalTheyAreIn(mints, 6));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// From the read allowance's height a Recover(), a heartbeat and a validator registration carrying no contract code keep
        /// their place in the priority lane; one carrying code takes its turn with the rest lane's readers.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.RESERVE, false)]
        [InlineData(TransactionType.RESERVE, true)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, false)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, true)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER, false)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER, true)]
        public async Task APriorityRow_KeepsItsLane_UnlessItCarriesContractCode(TransactionType type, bool carriesCode)
        {
            ContractReadRules();
            await Start();
            var code = carriesCode ? HeavyBody(NewContractUid(), AKey().Address, 1, 13) : null;
            var tx = type == TransactionType.RESERVE ? Recover(AReserve(), code: code) : AValidatorRow(type, code);
            Pooled(tx);
            MempoolEvictionUtility.NoteInserted(tx);
            var row = TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash);
            Assert.Equal(carriesCode, CandidateFacts.Of(row).MayReadCode);
            Assert.Equal(carriesCode ? MempoolSizeUtility.Lane.Rest : MempoolSizeUtility.Lane.Priority,
                new MempoolSizeUtility.BlockCut(new List<Transaction> { row }, Globals.LastBlock.Hash).LaneOf(row));
        }

        /// <summary>
        /// 24 reserves' Recover()s carrying contract code, older than the owner's plain Recover() and two larger mints: the
        /// Recover()s carrying code take their turn with the rest lane's readers, by what they pay for their reads, and the owner's
        /// Recover() and the mints are in the first block.
        /// </summary>
        [Fact]
        public async Task RecoversCarryingContractCode_TakeTheirTurnWithTheReaders_AndTheOwnersRecoverAndTheMintsGoIn()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var now = Now;
                var carrying = new List<Transaction>();
                for (var i = 0; i < 24; i++)
                {
                    var r = AReserve(10M);
                    var tx = Recover(r, signedAt: now, timestamp: now - 300 + i, code: HeavyBody(NewContractUid(), r.Address, 1, 13));
                    Assert.True(await PeerTakes(tx), "a Recover() carrying code is taken");
                    carrying.Add(tx);
                }
                var owners = Recover(AReserve());
                Assert.True(await PeerTakes(owners));
                var mints = new[] { AMint(heavy: true, now - 20), AMint(heavy: true, now - 19) };
                foreach (var m in mints) Assert.True(await PeerTakes(m));

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(owners.Hash, hashes);
                Assert.All(mints, m => Assert.Contains(m.Hash, hashes));
            }
            finally { RestoreLanes(); }
        }
    }
}
