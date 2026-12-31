using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From StoredReadOncePerBlockHeight a stored contract body's read counts toward a block's read work once in the block.
    /// Below it every transaction naming a vault counted the vault's whole read (the V1 check reads the named contract's
    /// code), so a block held only as many of them as fit that many reads, and the producer left the rest out behind a
    /// few heavy ones. Block validation, the producer's final choice and its pass over the pool count the same way.
    /// </summary>
    public class StoredReadOncePerBlockTests : MembershipChainTestBase
    {
        private const string LockVault = "readonceblock:1";
        private readonly (long, long, long, long, long, long) _prior =
            (Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight, Globals.VbtcV1RetirementHeight,
             Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork);

        public StoredReadOncePerBlockTests()
        {
            SaveVault(LockVault, VbtcTestContracts.VbtcV2ContractData);
            Globals.StoredBodyReadCountHeight = 1;
            Globals.StoredReadBudgetHeight = 1;
            Globals.VbtcV1RetirementHeight = 1;
            Globals.ContractBlockReadBudgetHeight = 1;
        }

        public override void Dispose()
        {
            (Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight, Globals.VbtcV1RetirementHeight,
             Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork) = _prior;
            base.Dispose();
        }

        private void SaveVault(string uid, string contractData) =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, OwnerAddress = "xContractOwnerNotAHolder000000002", ContractData = contractData,
                SCStateTreiTokenizationTXes = Casters.Select(c => new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = c.Address, Amount = 1.0M }).ToList(),
            });

        private static VfxTx LockBy(V holder, string lockId, string vault = LockVault)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = holder.Address, ToAddress = holder.Address, Amount = 0.0M, Fee = 0.00001M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()", ContractUID = vault, LockId = lockId, Amount = 0.0003M, AmountSats = 30_000,
                    EvmDestination = "0x" + new string('1', 40),
                }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, holder.Key, holder.Pub);
            return tx;
        }

        /// <summary>A block's cap that holds two and a half reads of the vault: one block of three locks of it counts three below the height, one from it.</summary>
        private static long CapForTwoAndAHalf(long oneRead) => oneRead * 5 / 2;

        [Fact]
        public async Task FromTheHeight_ABlockOfLocksOfOneVault_CountsTheVaultsReadOnce_AndBelowItEveryTime()
        {
            await Start();
            var oneRead = LedgerIntegrityRules.StoredReadUnitsAsJudged(LockBy(Casters[0], "probe"), Tip + 1);
            Assert.True(oneRead > 0, "a lock naming the vault reads its code (the V1 check)");
            Globals.MaxBlockContractReadWork = CapForTwoAndAHalf(oneRead);
            var tip = Globals.LastBlock;

            // Below the height: three reads of the vault, over the block's cap.
            Globals.StoredReadOncePerBlockHeight = Tip + 10;
            Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockBy(Casters[0], "lock-a"), LockBy(Casters[1], "lock-b"), LockBy(Casters[2], "lock-c"))), false));
            Assert.Same(tip, Globals.LastBlock);
            var three = new List<VfxTx> { LockBy(Casters[0], "lock-a"), LockBy(Casters[1], "lock-b"), LockBy(Casters[2], "lock-c") };
            Assert.Equal(2, LedgerIntegrityRules.WithinContractReadBudget(three, Tip + 1, TimeUtil.GetTime()).Count);   // the producer took two

            // From the height: one read of the vault for the block.
            Globals.StoredReadOncePerBlockHeight = Tip + 1;
            Assert.Equal(3, LedgerIntegrityRules.WithinContractReadBudget(three, Tip + 1, TimeUtil.GetTime()).Count);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, LockBy(Casters[0], "lock-a"), LockBy(Casters[1], "lock-b"), LockBy(Casters[2], "lock-c"))), false));
            Assert.Equal(tip.Height + 1, Tip);
        }

        /// <summary>
        /// The producer's pass over its pool counts the same way. The allowance holds two vaults' reads, not three: the lock
        /// whose read does not fit waits, and one that reads only bodies the block has counted already is still taken from the
        /// height. Below it that lock counts its read again. The vaults take their turns from the previous block's hash, so
        /// the lane order breaks ties between equally priced reads.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ThePoolPass_TakesALockOfACountedVault_AfterTheAllowanceIsUsed_FromTheHeight(bool rule)
        {
            const string second = "readonceblock:2", third = "readonceblock:3";
            SaveVault(second, VbtcTestContracts.VaultContractData(second, Minter.Address, "bc1q" + new string('2', 38)));
            SaveVault(third, VbtcTestContracts.VaultContractData(third, Minter.Address, "bc1q" + new string('3', 38)));
            await Start();
            long Read(string vault) => LedgerIntegrityRules.StoredReadUnitsAsJudged(LockBy(Casters[4], "probe", vault), Tip + 1);
            var (a, b, c) = (Read(LockVault), Read(second), Read(third));
            Assert.True(a > 0 && b > 0 && c > 0);
            Globals.MaxBlockContractReadWork = (a + b + c / 2) * 10 / 9 + 10;   // the producer's nine tenths hold two vaults' reads, not three
            Globals.StoredReadOncePerBlockHeight = rule ? Tip + 1 : long.MaxValue;
            var laterOfFirst = LockBy(Casters[3], "pool-d");
            var (first, ofSecond) = (LockBy(Casters[0], "pool-a"), LockBy(Casters[1], "pool-b", second));
            foreach (var tx in new[] { first, ofSecond, LockBy(Casters[2], "pool-c", third), laterOfFirst })
                Assert.True(await TransactionData.AddToPool(tx), "the pool refused a lock");

            // A lock whose vault the block counted already reads nothing more (from the height); any other
            // is taken while its vault's read fits what is left.
            var units = new Dictionary<string, long> { [LockVault] = a, [second] = b, [third] = c };
            string VaultOf(VfxTx t) => units.Keys.Single(v => t.Data!.Contains($"\"{v}\""));
            var expected = new List<string>();
            var (used, counted) = (0L, new HashSet<string>());
            var lane = new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock?.Hash)
                .Order(MempoolSizeUtility.Lane.Rest).Where(t => t.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK).ToList();
            // The first reader gets the lane's first place. The other locks have equal fees and no measured reads,
            // so shorter transactions come first, with ties in lane order. Even the signatures can differ in length.
            foreach (var t in lane.Take(1).Concat(lane.Skip(1).OrderBy(MempoolSizeUtility.CandidateBytes)))
            {
                var read = rule && counted.Contains(VaultOf(t)) ? 0 : units[VaultOf(t)];
                if (used + read > Globals.MaxBlockContractReadWork / 10 * 9) continue;
                used += read;
                counted.Add(VaultOf(t));
                expected.Add(t.Hash);
            }

            var approved = (await TransactionData.ProcessTxPool()).Where(t => t.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK).ToList();
            Assert.Equal(expected.OrderBy(h => h, StringComparer.Ordinal), approved.Select(t => t.Hash).OrderBy(h => h, StringComparer.Ordinal));
            Assert.Equal(rule ? 3 : 2, approved.Count);                                      // from the height the counted vault's second lock fits too
        }

        /// <summary>
        /// A transaction the producer leaves out gives the bodies it counted first back, so the next one reading them counts
        /// them, as block validation will; and an attestation transaction naming a contract counts no stored read, as block
        /// validation judges it before any.
        /// </summary>
        [Fact]
        public void ALeftOutTransactionsBodies_AreCountedByTheNext_AndAnAttestationTransactionCountsNone()
        {
            using (var block = VerifiedXCore.Trillium.ContractReadWork.BeginBlock())
            {
                var first = VerifiedXCore.Trillium.ContractReadWork.Begin();
                VerifiedXCore.Trillium.ContractReadWork.NoteFirstRead("body", 7, null);
                first.Dispose();
                Assert.Equal(7, first.Units);
                first.GiveBackBodies();                                        // left out of the block
                using var next = VerifiedXCore.Trillium.ContractReadWork.Begin();
                VerifiedXCore.Trillium.ContractReadWork.NoteFirstRead("body", 7, null);
                VerifiedXCore.Trillium.ContractReadWork.NoteFirstRead("body", 7, null);
                Assert.Equal(7, next.Units);                                   // counted again once, and once only
            }

            var rekey = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, JsonConvert.SerializeObject(new { ContractUID = LockVault }));
            Assert.Equal(0, LedgerIntegrityRules.StoredReadUnitsAsJudged(rekey, (Globals.LastBlock?.Height ?? 0) + 1));
        }
    }
}
