using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CsReportV3RulesHeight a validator sends one registration or heartbeat every ValidatorTxMinBlocks blocks, and a
    /// block carries one per sender: both are free, and each one mined rewrote the epoch's signer-set row and was parsed
    /// again by every scan of the window. Judged from the committed blocks, at admission and in a block. An exit is never
    /// limited. Below the height they are judged as before.
    /// </summary>
    public partial class ValidatorSeatsTests
    {
        private const string TooSoon = "A validator sends one registration or heartbeat every 100 blocks";

        [Fact]
        public async Task FromTheRule_OneValidatorSendsOneRegistrationOrHeartbeatEvery100Blocks()
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.LastBlock);
            try
            {
                Globals.CsReportV3RulesHeight = 700;
                var who = _old[4];
                Mine(who, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, 650);
                Assert.Equal(100, TransactionValidatorService.ValidatorTxMinBlocks);

                foreach (var type in new[] { TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_REGISTER })
                {
                    var tx = LifecycleTx(who, type);
                    var (atRule, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, 700);   // in a block, 50 after
                    Assert.False(atRule);
                    Assert.StartsWith(TooSoon, why);
                    var (_, below) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, 699);
                    Assert.DoesNotContain(TooSoon, below ?? "");
                    var (_, after) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, 750);       // 100 after
                    Assert.DoesNotContain(TooSoon, after ?? "");

                    // At admission (no height: the block after the tip) alike.
                    Globals.LastBlock = new Block { Height = 699 };
                    var (admitted, admitWhy) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.False(admitted);
                    Assert.StartsWith(TooSoon, admitWhy);
                }

                // Another validator, and an exit, are not held by it.
                var (_, other) = await TransactionValidatorService.VerifyTX(LifecycleTx(_old[5], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), false, true, false, null, false, 700);
                Assert.DoesNotContain(TooSoon, other ?? "");
                var (_, exit) = await TransactionValidatorService.VerifyTX(LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_EXIT), false, true, false, null, false, 700);
                Assert.DoesNotContain(TooSoon, exit ?? "");
            }
            finally { (Globals.CsReportV3RulesHeight, Globals.LastBlock) = prior; }
        }

        [Fact]
        public void FromTheRule_ABlockCarriesOneRegistrationOrHeartbeatPerSender_AndTheProducerLeavesTheRest()
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.LastBlock);
            try
            {
                Globals.CsReportV3RulesHeight = 700;
                var who = _old[4];
                var heartbeat = LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
                var register = LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_REGISTER);

                var state = new LedgerIntegrityRules.NftStepState();
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(heartbeat, state, 700));
                Assert.StartsWith(LedgerIntegrityRules.ValidatorTxTwiceInBlock, LedgerIntegrityRules.RegisterNftStepInBlock(register, state, 700));
                Assert.StartsWith(LedgerIntegrityRules.ValidatorTxTwiceInBlock, LedgerIntegrityRules.RegisterNftStepInBlock(LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), state, 700));
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(LifecycleTx(_old[5], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), state, 700));
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_EXIT), state, 700));

                var below = new LedgerIntegrityRules.NftStepState();
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(heartbeat, below, 699));
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(register, below, 699));

                // The producer's choice for the block at the rule keeps the first.
                Globals.LastBlock = new Block { Height = 699 };
                var kept = TransactionData.DropDuplicateContractCreations(new List<Transaction> { heartbeat, register });
                Assert.Equal(new[] { heartbeat.Hash }, kept.Select(t => t.Hash));
            }
            finally { (Globals.CsReportV3RulesHeight, Globals.LastBlock) = prior; }
        }

        /// <summary>
        /// The live testnet: heartbeats have rewritten the epoch's signer-set row there since the endorsement height, and the caps
        /// on them (one registration or heartbeat per sender a block, one per 100 blocks) come with the release that sets
        /// CsReportV3RulesTestnetHeight (22 Dec 2026, 420,700). Binaries before that release have no cap at all, so from the
        /// release no block of the testnet takes the row's rewrites uncapped. Checked at the height: two heartbeats of one
        /// sender at it, one refused; at the block before it, both taken, as every binary before the release takes them.
        /// </summary>
        [Fact]
        public void OnTheTestnet_TheHeartbeatCapsComeWithTheRelease_AndBindFromItsHeight()
        {
            Assert.Equal(420_700L, Globals.CsReportV3RulesTestnetHeight);
            Assert.True(Globals.SignerEndorsementTestnetHeight < Globals.CsReportV3RulesTestnetHeight);
            var prior = Globals.CsReportV3RulesHeight;
            try
            {
                Globals.CsReportV3RulesHeight = Globals.CsReportV3RulesTestnetHeight;
                var who = _old[4];
                var at = new LedgerIntegrityRules.NftStepState();
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), at, 420_700L));
                Assert.StartsWith(LedgerIntegrityRules.ValidatorTxTwiceInBlock,
                    LedgerIntegrityRules.RegisterNftStepInBlock(LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), at, 420_700L));
                var before = new LedgerIntegrityRules.NftStepState();
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), before, 420_699L));
                Assert.Null(LedgerIntegrityRules.RegisterNftStepInBlock(LifecycleTx(who, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), before, 420_699L));
            }
            finally { Globals.CsReportV3RulesHeight = prior; }
        }
    }
}
