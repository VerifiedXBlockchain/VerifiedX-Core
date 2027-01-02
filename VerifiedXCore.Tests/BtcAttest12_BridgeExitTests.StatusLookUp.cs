using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>What the look-up by hash (TXV1Controller.GetTransactionStatus) says of a Bitcoin payout and of a lock for the bridge, apart from whether their block is final.</summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The outcome of a transaction in this chain's last block (stored here: these tests' blocks are applied alone).</summary>
        private static async Task<JObject> OutcomeOf(VfxTx tx)
        {
            if (AppliedBlocks.Last(b => b.Transactions.Any(t => t.Hash == tx.Hash)) is var block && BlockchainData.GetBlockByHeight(block.Height) == null)
                BlockchainData.GetBlocks().InsertSafe(block);
            var answer = JObject.Parse(await new TXV1Controller().GetTransactionStatus(tx.Hash, block.Height));
            Assert.Equal(("InBlock", block.Height), ((string?)answer["Status"], (long?)answer["Height"]));
            Assert.Contains("see Outcome", (string?)answer["Message"]);
            return (JObject)answer["Outcome"]!;
        }

        private static (string?, string?, string?) Said(JObject outcome) => ((string?)outcome["Kind"], (string?)outcome["Status"], (string?)outcome["Parts"]!.Single()["BitcoinTxid"]);

        /// <summary>Requested while no Bitcoin transaction is fixed for it, fixed, and confirmed once a report shows it: never "paid" before.</summary>
        [Fact]
        public async Task AWithdrawal_IsRequested_Fixed_AndConfirmedByAReport()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var first = await Mine(Request(vault.Uid, 0.002M));
            var second = await Mine(Request(vault.Uid, 0.002M)); // the vault's only coin is held for the first
            var pin = WithdrawalRow(first, vault.Uid).Pins.Last();
            Assert.Equal(("Withdrawal", "Fixed", pin.Txid), Said(await OutcomeOf(first)));
            Assert.Equal(("Withdrawal", "Requested", (string?)null), Said(await OutcomeOf(second)));
            Assert.NotEqual(JTokenType.Null, (await OutcomeOf(first))["BitcoinReporting"]!.Type);

            await SignAndConfirm(pin);
            Assert.Equal(("Withdrawal", "Confirmed", pin.Txid), Said(await OutcomeOf(first)));
        }

        /// <summary>One its requester gives up is not said to be paid by the transaction that returns its coins to the vault, neither before that is confirmed nor after.</summary>
        [Fact]
        public async Task AWithdrawalGivenUp_NamesNoPayment()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var request = await Mine(Request(vault.Uid, 0.002M));
            await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_COIN_PIN,
                new { Function = BtcWithdrawals.ReleaseFunction, ContractUID = vault.Uid, WithdrawalRequestHash = request.Hash, FeeRate = 25, Nonce = Guid.NewGuid().ToString("N") }));
            var release = WithdrawalRow(request, vault.Uid).Pins.Last();
            Assert.True(release.IsRelease);
            Assert.Equal(("Withdrawal", "Releasing", (string?)null), Said(await OutcomeOf(request)));

            await SignAndConfirm(release);
            Assert.Equal(VaultWithdrawalState.Released, WithdrawalRow(request, vault.Uid).State);
            Assert.Equal(("Withdrawal", "Refunded", (string?)null), Said(await OutcomeOf(request)));
        }

        /// <summary>A lock says what the chain knows, and on the node it was made on how far its mint is; an exit, how far its payout is.</summary>
        [Fact]
        public async Task ALockForTheBridge_AndAnExitFromIt_SayTheirOwnStep()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var lockTx = Globals.LastBlock.Transactions.Single();
            var outcome = await OutcomeOf(lockTx);
            Assert.Equal(("BridgeToBase", "Locked", lockId), ((string?)outcome["Kind"], (string?)outcome["Status"], (string?)outcome["LockId"]));
            Assert.Contains("known to the node it was locked from", (string?)outcome["Message"]);

            BridgeLockRecord.Save(new BridgeLockRecord { LockId = lockId, SmartContractUID = vault.Uid, OwnerAddress = Minter.Address, VfxLockTxHash = lockTx.Hash, Status = BridgeLockStatus.MintedOnBase, BaseTxHash = "0xbase" });
            outcome = await OutcomeOf(lockTx);
            Assert.Equal(("MintedOnBase", "0xbase"), ((string?)outcome["Status"], (string?)outcome["BaseTxHash"]));
            Assert.Contains("as this node follows it", (string?)outcome["Message"]);
            // Mined after this node had stopped waiting for its block: it is locked, and nothing is to be locked again.
            BridgeLockRecord.UpdateStatus(lockId, BridgeLockStatus.Failed, errorMessage: "VFX lock not confirmed within timeout (180s).");
            BridgeLockRecord.Change(lockId, r => r.MintContract = "0xcontract");
            outcome = await OutcomeOf(lockTx);
            Assert.Equal("Locked", (string?)outcome["Status"]);
            Assert.Contains("This node takes it up again by itself. Do not lock again", (string?)outcome["Message"]);
            BridgeLockRecord.Change(lockId, r => r.AutoRetryGaveUp = true);
            outcome = await OutcomeOf(lockTx);
            Assert.Equal("Locked", (string?)outcome["Status"]);
            Assert.Contains("Retry the mint of this same lock. Do not lock again", (string?)outcome["Message"]);

            var burn = NewBurn();
            var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
            var pin = Part(burn, vault.Uid).Pins.Last();
            Assert.Equal(("BridgeExit", "Fixed", pin.Txid), Said(await OutcomeOf(exit)));
            await SignAndConfirm(pin);
            Assert.Equal(("BridgeExit", "Confirmed", pin.Txid), Said(await OutcomeOf(exit)));

            // A part closed without a payment is refunded only where that is recorded of it.
            var part = Part(burn, vault.Uid);
            (part.State, part.SettledTxid) = (VaultWithdrawalState.Void, null);
            BtcAttestStore.SaveWithdrawal(part);
            Assert.Equal(("BridgeExit", "Closed", (string?)null), Said(await OutcomeOf(exit)));
            part.ExitRefundedAtVfxHeight = Tip;
            BtcAttestStore.SaveWithdrawal(part);
            Assert.Equal(("BridgeExit", "Refunded", (string?)null), Said(await OutcomeOf(exit)));
        }
    }
}
