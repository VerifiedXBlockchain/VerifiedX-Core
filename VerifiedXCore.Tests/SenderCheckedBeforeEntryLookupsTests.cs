using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// VerifyTX looks up chain state once for each contract, vault or bridge lock a transaction's data names. Before any
    /// of those lookups a transaction is held to the checks that cost nothing to read: its sender's signature over its
    /// hash, the input limit of a multi-vault withdrawal request or transfer, and, for a private or attestation
    /// transaction (which carry no sender's signature), its own size cap. Each test sends a transaction that a lookup
    /// would refuse with its own reason and reads which refusal comes first, in a block and at admission; a transaction
    /// that passes the early checks is still judged by the rule that does the lookup.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SenderCheckedBeforeEntryLookupsTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private const string NotSigned = "Signature Failed to verify.";
        private const string InexactUid = "does not match the stored contract";
        private const string VaultFull = "the most a vault holds";
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly long _priorMultiTransfer = Globals.V2TransferMultiHeight;

        public SenderCheckedBeforeEntryLookupsTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            Globals.V2TransferMultiHeight = 1;
        }

        public override void Dispose()
        {
            BtcVaultLedger.MaxHoldersOverride = null;
            Globals.V2TransferMultiHeight = _priorMultiTransfer;
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        private async Task Deposit(NBitcoin.Script vault, long sats)
        {
            var bitcoinHeight = _btc.Mine(Pay(vault, sats));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var report = Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1)));
            var tx = Signed(report);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        private static VfxTx SignedBy(V signer, string to, TransactionType type, object data)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = type, Data = data as string ?? JsonConvert.SerializeObject(data),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        /// <summary>The same transaction with a signature its sender did not make: one anybody can send in the sender's name.</summary>
        private static VfxTx NotSignedBySender(VfxTx tx)
        {
            var other = NewKey();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, other.Key, other.Pub);
            return tx;
        }

        private async Task<VfxTx> Mine(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
            return tx;
        }

        /// <summary>Refused for <paramref name="because"/> in a block and at admission.</summary>
        private static async Task Refused(VfxTx tx, string because)
        {
            var (inBlock, blockReason) = await Verify(tx, Tip + 1);
            Assert.False(inBlock, $"accepted in a block; expected: {because}");
            Assert.Contains(because, blockReason);
            var (admitted, admissionReason) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(admitted, $"admitted; expected: {because}");
            Assert.Contains(because, admissionReason);
        }

        /// <summary>A watched vault with a deposit, a second holder and a bridge lock of that holder's, its ledger full.</summary>
        private async Task<(string Uid, V Holder, string LockId)> FullVaultWithALock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 500_000);
            var holder = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
            await Mine(SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault.Uid, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = 0.001M }));
            var lockId = "lock-" + Guid.NewGuid().ToString("N");
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState
            {
                LockId = lockId, SmartContractUID = vault.Uid, OwnerAddress = holder.Address, Amount = 0.0005M, AmountSats = 50_000,
                LockTxHash = "h", LockTimestamp = 1, EvmDestination = "0x0",
            });
            BtcVaultLedger.MaxHoldersOverride = BtcVaultLedger.LedgerAddresses(SmartContractStateTrei.GetSmartContractState(vault.Uid)!);
            return (vault.Uid, holder, lockId);
        }

        // ── Bridge unlocks ──────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ABridgeUnlockItsSenderDidNotSign_IsRefusedForItsSignature_BeforeItsLocksAreLookedUp()
        {
            var (vault, _, lockId) = await FullVaultWithALock();
            object PoolUnlock(string destination) => new
            {
                Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.0001M, TotalAmountSats = 10_000, VfxDestinationAddress = destination,
                ExitBurnTxHash = new string('a', 64), Allocations = new[] { new { LockId = lockId, UnlockAmount = 0.0001M, SmartContractUID = vault } },
            };

            // The lock's vault is full: looked up, each of these is refused for the address it would add to the ledger.
            await Refused(NotSignedBySender(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, PoolUnlock("xNew"))), NotSigned);
            await Refused(NotSignedBySender(SignedBy(NewKey(), Minter.Address, TransactionType.VBTC_V2_BRIDGE_UNLOCK,
                new { Function = "VBTCBridgeUnlock()", LockId = lockId, ContractUID = vault, Amount = 0.0001M })), NotSigned);
            // An exit names its locks the same way.
            await Refused(NotSignedBySender(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, PoolUnlock("xNew"))), NotSigned);

            // Signed by its sender, the unlock is judged against the lock's vault as before.
            await Refused(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, PoolUnlock("xNew")), VaultFull);
        }

        // ── Bridge exits and pool unlocks from outside the committee ─────────────────────────────────────────

        /// <summary>Runs <paramref name="body"/> with the bridge's committee rules in force from the first block.</summary>
        private static async Task WithCommitteeRules(Func<Task> body)
        {
            var (binding, guard, credits, refunds) = (Globals.BridgeBurnBindingHeight, Globals.BridgeIntraBlockGuardHeight, Globals.PoolUnlockCreditsAddressHeight, Globals.BridgeBurnRefundHeight);
            Globals.BridgeBurnBindingHeight = 1;
            Globals.BridgeIntraBlockGuardHeight = 1;
            Globals.PoolUnlockCreditsAddressHeight = 1;
            Globals.BridgeBurnRefundHeight = 1;
            try { await body(); }
            finally { (Globals.BridgeBurnBindingHeight, Globals.BridgeIntraBlockGuardHeight, Globals.PoolUnlockCreditsAddressHeight, Globals.BridgeBurnRefundHeight) = (binding, guard, credits, refunds); }
        }

        /// <summary>A self-transaction with no fee, as the bridge's casters send them.</summary>
        private static VfxTx FeeFree(V signer, TransactionType type, object data)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = signer.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        private static void AssertCommitteeRefusal(string reason) =>
            Assert.True(reason.Contains(BridgeTxRules.SubmitterNotInCommitteeReason) || reason.Contains(BridgeTxRules.CommitteeUnavailableReason), reason);

        [Fact]
        public async Task ABridgeExitFromOutsideTheCommittee_IsRefusedForItsSender_BeforeItsBurnIsLookedUp()
        {
            var (vault, _, lockId) = await FullVaultWithALock();
            await WithCommitteeRules(async () =>
            {
                var sender = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 1M, Nonce = 0 });
                // A burn already redeemed: looked up, the exit would be refused as a repeat.
                var burn = new string('b', 64);
                Assert.True(VBTCBridgeConsumedBurn.TryMarkConsumed(burn, "TEST", "vfx", Tip));
                var exit = FeeFree(sender, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = vault, LockId = lockId, Amount = 0.0001M, AmountSats = 10_000,
                    TotalAmount = 0.0001M, TotalAmountSats = 10_000, BtcDestination = BtcDest, BaseBurnTxHash = burn,
                    Allocations = new[] { new { LockId = lockId, UnlockAmount = 0.0001M, SmartContractUID = vault } },
                });

                foreach (var (ok, why) in new[] { await Verify(exit, Tip + 1), await TransactionValidatorService.VerifyTX(exit) })
                {
                    Assert.False(ok);
                    AssertCommitteeRefusal(why);
                    Assert.DoesNotContain("Duplicate Base burn", why);
                }
            });
        }

        [Fact]
        public async Task APoolUnlockFromOutsideTheCommittee_IsRefusedForItsSender_BeforeItsDestinationNameIsLookedUp()
        {
            var (vault, _, lockId) = await FullVaultWithALock();
            await WithCommitteeRules(async () =>
            {
                var sender = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 0M, Nonce = 0 });
                // A destination that is a name nobody registered: looked up, the unlock would be refused for its credit.
                var unlock = FeeFree(sender, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.0001M, TotalAmountSats = 10_000, VfxDestinationAddress = "nobody",
                    VfxCreditAddress = Minter.Address, ExitBurnTxHash = new string('c', 64),
                    Allocations = new[] { new { LockId = lockId, UnlockAmount = 0.0001M, SmartContractUID = vault } },
                });

                foreach (var (ok, why) in new[] { await Verify(unlock, Tip + 1), await TransactionValidatorService.VerifyTX(unlock) })
                {
                    Assert.False(ok);
                    AssertCommitteeRefusal(why);
                    Assert.DoesNotContain("VfxCreditAddress", why);
                }
            });
        }

        [Fact]
        public async Task AnExitsCompletionOrFailureFromOutsideTheCommittee_IsRefusedForItsSender_BeforeItsExitIsLookedUp()
        {
            await Start();
            await WithCommitteeRules(async () =>
            {
                var sender = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 0M, Nonce = 0 });
                var burn = "0x" + new string('d', 64);
                foreach (var (type, data) in new (TransactionType, object)[]
                {
                    (TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, new { Function = "VBTCBridgeExitToBTCComplete()", BaseBurnTxHash = burn, BtcTxHash = new string('e', 64) }),
                    (TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, new { Function = "VBTCBridgeExitToBTCFail()", BaseBurnTxHash = burn, FailedAllocations = new[] { new { LockId = "l", UnlockAmount = 0.0001M } } }),
                })
                {
                    // Looked up, no exit is recorded for the burn.
                    var close = FeeFree(sender, type, data);
                    foreach (var (ok, why) in new[] { await Verify(close, Tip + 1), await TransactionValidatorService.VerifyTX(close) })
                    {
                        Assert.False(ok);
                        AssertCommitteeRefusal(why);
                        Assert.DoesNotContain("No pending bridge exit", why);
                    }
                }
            });
        }

        [Fact]
        public async Task ABurnRefundFromOutsideTheCommittee_IsRefusedForItsSender_BeforeItsReasonIsJudged()
        {
            await Start();
            await WithCommitteeRules(async () =>
            {
                var sender = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 0M, Nonce = 0 });
                // Judged, its reason does not hold: a burn this large can be paid by an exit.
                var refund = FeeFree(sender, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, new
                {
                    Function = BridgeBurnRefundRules.Function, BaseBurnTxHash = "0x" + new string('f', 64), BaseBurner = "0x" + new string('a', 40),
                    AmountSats = 10_000_000, Reason = VBTCBridgeRefundState.BelowSmallestExitReason, CasterConsensusVotes = Array.Empty<object>(),
                });
                foreach (var (ok, why) in new[] { await Verify(refund, Tip + 1), await TransactionValidatorService.VerifyTX(refund) })
                {
                    Assert.False(ok);
                    AssertCommitteeRefusal(why);
                    Assert.DoesNotContain("can be paid by an exit", why);
                }
            });
        }

        // ── A sender with no account ────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ATransactionFromAKeyWithNoAccount_IsRefusedForTheAccount_BeforeTheContractsItNamesAreLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var misspelt = vault.Uid.ToUpperInvariant();
            var fresh = NewKey();
            // Named under another spelling and as many inputs: looked up, the stored record is found and the spelling refused.
            object Transfer(V from) => new
            {
                Function = "TransferVBTCV2()", ContractUID = misspelt, FromAddress = from.Address, ToAddress = Signers[0].Address, Amount = 0.0001M,
                Inputs = Enumerable.Range(0, 20).Select(i => new { SCUID = $"{i:x}:1", Amount = 0.00001M }).ToArray(),
            };

            await RefusedWithoutHeaderReads(SignedBy(fresh, Signers[0].Address, TransactionType.VBTC_V2_TRANSFER, Transfer(fresh)),
                TransactionValidatorService.NewAccountNoBalanceReason);
            // Its sender with an account: judged by the rule that looks the contracts up, as before.
            await RefusedAfterHeaderReads(SignedBy(Minter, Signers[0].Address, TransactionType.VBTC_V2_TRANSFER, Transfer(Minter)), InexactUid);
        }

        // ── Inputs on a single-contract transfer ────────────────────────────────────────────────────────────

        [Fact]
        public async Task FromTheHeight_ASingleContractTransferWithMoreInputsThanAMultiTransferTakes_IsRefused_BeforeItsVaultsAreLookedUp()
        {
            var prior = Globals.TransferInputsCapHeight;
            try
            {
                // The single transfer the wallet sends (no inputs) is mined from the height.
                Globals.TransferInputsCapHeight = 1;
                var (vault, holder, _) = await FullVaultWithALock();
                BtcVaultLedger.MaxHoldersOverride = null;
                Globals.TransferInputsCapHeight = Tip + 1;
                object Single(int inputs) => new
                {
                    Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = holder.Address, ToAddress = Minter.Address, Amount = 0.0001M,
                    Inputs = Enumerable.Range(0, inputs).Select(i => new { SCUID = $"{i:x}:1", Amount = 0.00001M }).ToArray(),
                };
                var cap = $"carries at most {VBTCService.MaxMultiTransferInputs} inputs";

                await RefusedWithoutHeaderReads(SignedBy(holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER, Single(VBTCService.MaxMultiTransferInputs + 1)), cap);
                Assert.Null(TransactionValidatorService.EntryLimitRefusal(SignedBy(holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER, Single(VBTCService.MaxMultiTransferInputs)), Tip + 1));
                // The same function under another transaction type, as the holder limit reads it.
                Assert.Contains(cap, TransactionValidatorService.EntryLimitRefusal(SignedBy(holder, Minter.Address, TransactionType.SC_TX, Single(VBTCService.MaxMultiTransferInputs + 1)), Tip + 1));

                // Below the height it is not refused for its inputs.
                Assert.Null(TransactionValidatorService.EntryLimitRefusal(SignedBy(holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER, Single(VBTCService.MaxMultiTransferInputs + 1)), Tip));
                Globals.TransferInputsCapHeight = Tip + 2;
                var (below, belowWhy) = await Verify(SignedBy(holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER, Single(VBTCService.MaxMultiTransferInputs + 1)), Tip + 1);
                Assert.DoesNotContain(cap, belowWhy ?? "");
            }
            finally { Globals.TransferInputsCapHeight = prior; }
        }

        // ── Multi-vault withdrawal requests ─────────────────────────────────────────────────────────────────

        private object MultiRequest(string btcAddress, IEnumerable<string> vaults) => new
        {
            Function = VBTCService.MultiWithdrawalFunction, RequestorAddress = Minter.Address, BTCAddress = btcAddress, TotalAmount = 0.0015M, FeeRate = 10,
            UniqueId = Guid.NewGuid().ToString("N"),
            Inputs = vaults.Select(v => new { SCUID = v, Amount = 0.0001M }).ToArray(),
        };

        [Fact]
        public async Task AWithdrawalRequestOverItsInputLimit_IsRefusedForTheLimit_BeforeItsVaultsAreLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 150_000);
            const string nowhere = "not a Bitcoin address";

            // On a watched vault, looked up, a request to this destination is refused for the destination.
            var atTheLimit = Enumerable.Repeat(vault.Uid, VBTCService.MaxMultiWithdrawalInputs);
            await Refused(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, MultiRequest(nowhere, atTheLimit)), "is not an address on this network");

            // One input more: refused for the limit, whoever sent it and whatever else is wrong with it.
            var overTheLimit = Enumerable.Repeat(vault.Uid, VBTCService.MaxMultiWithdrawalInputs + 1);
            var limit = $"exceeds the maximum of {VBTCService.MaxMultiWithdrawalInputs} inputs";
            await Refused(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, MultiRequest(nowhere, overTheLimit)), limit);
            await Refused(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, MultiRequest(BtcDest, overTheLimit)), limit);
            Assert.Contains(limit, TransactionValidatorService.EntryLimitRefusal(
                SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, MultiRequest(nowhere, overTheLimit)), Tip + 1));

            // Not signed by its sender, a request within the limit never reaches the vaults either.
            await Refused(NotSignedBySender(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, MultiRequest(nowhere, atTheLimit))), NotSigned);
        }

        [Fact]
        public async Task AWithdrawalRequestOnTwoVaults_SignedByItsSender_IsStillAccepted()
        {
            await Start();
            var first = await CreateVault(H1 + 1);
            var second = await CreateVault(H1 + 2);
            await Deposit(first.Script, 150_000);
            await Deposit(second.Script, 80_000);

            var data = new
            {
                Function = VBTCService.MultiWithdrawalFunction, RequestorAddress = Minter.Address, BTCAddress = BtcDest, TotalAmount = 0.0015M, FeeRate = 10,
                UniqueId = Guid.NewGuid().ToString("N"),
                Inputs = new[] { new { SCUID = first.Uid, Amount = 0.001M }, new { SCUID = second.Uid, Amount = 0.0005M } },
            };
            Assert.Null(TransactionValidatorService.EntryLimitRefusal(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, data), Tip + 1));
            var request = await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, data));
            Assert.NotNull(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, first.Uid)));
            Assert.NotNull(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, second.Uid)));
        }

        // ── Multi-vault transfers ───────────────────────────────────────────────────────────────────────────

        private static object MultiTransfer(V from, string to, IEnumerable<string> vaults, decimal each) => new
        {
            Function = VBTCService.MultiTransferFunction, FromAddress = from.Address, ToAddress = to,
            TotalAmount = each * vaults.Count(), Inputs = vaults.Select(v => new { SCUID = v, Amount = each }).ToArray(),
        };

        [Fact]
        public async Task ATransferOverItsInputLimit_IsRefusedForTheLimit_BeforeItsVaultsAreLookedUp()
        {
            var (vault, holder, _) = await FullVaultWithALock();
            var stranger = NewKey().Address;

            // The vault is full: looked up, a transfer to a new address is refused for the address it would add.
            var atTheLimit = Enumerable.Repeat(vault, VBTCService.MaxMultiTransferInputs);
            await Refused(SignedBy(holder, stranger, TransactionType.VBTC_V2_TRANSFER, MultiTransfer(holder, stranger, atTheLimit, 0.00001M)), VaultFull);

            // One input more: refused for the limit.
            var overTheLimit = Enumerable.Repeat(vault, VBTCService.MaxMultiTransferInputs + 1);
            await Refused(SignedBy(holder, stranger, TransactionType.VBTC_V2_TRANSFER, MultiTransfer(holder, stranger, overTheLimit, 0.00001M)),
                $"exceeds the maximum of {VBTCService.MaxMultiTransferInputs} inputs");

            // Not signed by its sender, a transfer within the limit never reaches the vault either.
            await Refused(NotSignedBySender(SignedBy(holder, stranger, TransactionType.VBTC_V2_TRANSFER, MultiTransfer(holder, stranger, atTheLimit, 0.00001M))), NotSigned);

            // With room on the ledger, the holder's multi-vault transfer is accepted as before.
            BtcVaultLedger.MaxHoldersOverride = null;
            await Mine(SignedBy(holder, stranger, TransactionType.VBTC_V2_TRANSFER, MultiTransfer(holder, stranger, new[] { vault }, 0.0005M)));
        }

        [Fact]
        public async Task TheTransferInputLimit_IsReadEarlyOnlyFromTheHeightTheMultiTransferIsReadAt()
        {
            await Start();
            var overTheLimit = Enumerable.Repeat("0123456789abcdef0123456789abcdef:1790600000", VBTCService.MaxMultiTransferInputs + 1);
            var tx = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_TRANSFER, MultiTransfer(Minter, Minter.Address, overTheLimit, 0.00001M));

            Assert.Contains("exceeds the maximum", TransactionValidatorService.EntryLimitRefusal(tx, Tip + 1));
            // Below the height the data is read as a single transfer, which has no input limit to refuse it by.
            Globals.V2TransferMultiHeight = Tip + 2;
            Assert.Null(TransactionValidatorService.EntryLimitRefusal(tx, Tip + 1));
        }

        // ── Contracts named by any transaction ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task ATransactionItsSenderDidNotSign_IsRefusedForItsSignature_BeforeTheContractsItNamesAreLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            // The vault under another spelling: looked up, the stored record is found and the spelling refused.
            var misspelt = vault.Uid.ToUpperInvariant();
            Assert.NotEqual(vault.Uid, misspelt);
            object Transfer() => new { Function = "TransferVBTCV2()", ContractUID = misspelt, FromAddress = Minter.Address, ToAddress = Signers[0].Address, Amount = 0.0001M };

            await Refused(NotSignedBySender(SignedBy(Minter, Signers[0].Address, TransactionType.VBTC_V2_TRANSFER, Transfer())), NotSigned);

            // Data changed after it was signed: the signature is the sender's, but over another hash.
            var changed = SignedBy(Minter, Signers[0].Address, TransactionType.VBTC_V2_TRANSFER, Transfer());
            changed.Data = changed.Data!.Replace("0.0001", "0.0002");
            await Refused(changed, "hash is not equal to the original hash");

            // Signed by its sender, the transaction is judged by the rule that looks the contract up.
            await Refused(SignedBy(Minter, Signers[0].Address, TransactionType.VBTC_V2_TRANSFER, Transfer()), InexactUid);
        }

        // ── Transactions without a sender's signature: their own caps ───────────────────────────────────────

        [Fact]
        public async Task APrivateTransactionOverItsDataCap_IsRefusedForTheCap_BeforeTheContractsItNamesAreLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var misspelt = vault.Uid.ToUpperInvariant();
            VfxTx Private(int padding)
            {
                var tx = new VfxTx
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                    TransactionType = TransactionType.VFX_PRIVATE_TRANSFER,
                    Data = JsonConvert.SerializeObject(new { SCUID = misspelt, Pad = new string('a', padding) }),
                };
                tx.Build();
                return tx;
            }

            var withinTheCap = Private(100);
            Assert.True(withinTheCap.Data!.Length <= Globals.MaxPrivateTxDataSize);
            await Refused(withinTheCap, InexactUid);

            var overTheCap = Private(Globals.MaxPrivateTxDataSize);
            await Refused(overTheCap, "exceeds MaxPrivateTxDataSize");
        }

        [Fact]
        public async Task AnAttestationTransactionOverItsSizeCap_IsRefusedForTheCap_BeforeTheContractsItNamesAreLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var misspelt = vault.Uid.ToUpperInvariant();
            VfxTx Attestation(int padding)
            {
                var tx = new VfxTx
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = BtcAttestRules.SystemAddress, ToAddress = BtcAttestRules.SystemAddress, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_BTC_REPORT,
                    Data = JsonConvert.SerializeObject(new { SCUID = misspelt, Pad = new string('a', padding) }),
                    Signature = BtcAttestRules.SignatureSentinel,
                };
                tx.Build();
                return tx;
            }

            // Within the cap it is judged by its own validator, which does not take a report it cannot read, before the
            // contract it names is looked up.
            await RefusedWithoutHeaderReads(Attestation(100), "does not parse");
            await Refused(Attestation(BtcAttestRules.MaxReportTxBytes), $"Max size allowed is {BtcAttestRules.MaxReportTxBytes / 1024} kb");
        }

        // ── Transactions without a sender's signature: their own authority, before the contracts they name ─────────

        /// <summary>The contract headers <paramref name="work"/> reads.</summary>
        private static async Task<(T Result, int Reads)> CountingHeaderReads<T>(Func<Task<T>> work)
        {
            var reads = 0;
            var prior = SmartContractStateTrei.HeaderReadForTests;
            SmartContractStateTrei.HeaderReadForTests = _ => System.Threading.Interlocked.Increment(ref reads);
            try { return (await work(), reads); }
            finally { SmartContractStateTrei.HeaderReadForTests = prior; }
        }

        /// <summary>Refused for <paramref name="because"/> in a block and at admission, without one contract header read.</summary>
        /// <param name="atAdmission">Why admission refuses it, where that is not why a block does (a rule of the mempool's only).</param>
        private static async Task RefusedWithoutHeaderReads(VfxTx tx, string because, string? atAdmission = null)
        {
            var ((inBlock, blockReason), blockReads) = await CountingHeaderReads(() => Verify(tx, Tip + 1));
            Assert.False(inBlock, $"accepted in a block; expected: {because}");
            Assert.Contains(because, blockReason);
            Assert.Equal(0, blockReads);
            var ((admitted, admissionReason), admissionReads) = await CountingHeaderReads(() => TransactionValidatorService.VerifyTX(tx));
            Assert.False(admitted, $"admitted; expected: {atAdmission ?? because}");
            Assert.Contains(atAdmission ?? because, admissionReason);
            Assert.Equal(0, admissionReads);
        }

        /// <summary>Refused for <paramref name="because"/> in a block and at admission, after the contracts it names were read.</summary>
        private static async Task RefusedAfterHeaderReads(VfxTx tx, string because)
        {
            var ((inBlock, blockReason), blockReads) = await CountingHeaderReads(() => Verify(tx, Tip + 1));
            Assert.False(inBlock, $"accepted in a block; expected: {because}");
            Assert.Contains(because, blockReason);
            Assert.True(blockReads > 0);
            var ((admitted, admissionReason), admissionReads) = await CountingHeaderReads(() => TransactionValidatorService.VerifyTX(tx));
            Assert.False(admitted, $"admitted; expected: {because}");
            Assert.Contains(because, admissionReason);
            Assert.True(admissionReads > 0);
        }

        /// <summary>JSON naming <paramref name="first"/> and then <paramref name="others"/> distinct made-up contracts.</summary>
        private static object Naming(string first, int others) => new
        {
            asset = "VFX",
            Entries = new[] { new { SCUID = first } }.Concat(Enumerable.Range(0, others).Select(i => new { SCUID = $"{i:x}:1" })).ToArray(),
        };

        private static VfxTx Attestation(TransactionType type, object data)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = BtcAttestRules.SystemAddress, ToAddress = BtcAttestRules.SystemAddress, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data), Signature = BtcAttestRules.SignatureSentinel,
            };
            tx.Build();
            return tx;
        }

        [Fact]
        public async Task AnAttestationTransaction_IsJudgedByItsOwnValidator_BeforeAnyContractItNamesIsLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var misspelt = vault.Uid.ToUpperInvariant();

            // Thousands of contracts in a report or a burn attestation nobody signed: refused by the transaction's own
            // validator, and not one of them read.
            var report = Attestation(TransactionType.VBTC_V2_BTC_REPORT, Naming(misspelt, 5_000));
            Assert.True(LedgerIntegrityRules.ReferencedContractUids(report).Count > 5_000);
            await RefusedWithoutHeaderReads(report, "Bitcoin report does not parse");
            // A burn attestation nobody signed, naming contracts within the most a mempool takes of one without signatures:
            // refused by its own validator. Thousands of them are over that most, and admission refuses the size first.
            var burn = Attestation(TransactionType.VBTC_V2_BURN_ATTESTATION, Naming(misspelt, 30));
            Assert.InRange(burn.Data.Length, 1, BtcAttestTxValidator.MostCharsOfABurnClaim);
            Assert.True(LedgerIntegrityRules.ReferencedContractUids(burn).Count > 30);
            await RefusedWithoutHeaderReads(burn, "Burn attestation");
            await RefusedWithoutHeaderReads(Attestation(TransactionType.VBTC_V2_BURN_ATTESTATION, Naming(misspelt, 5_000)), "Burn attestation",
                atAdmission: $"carries at most {BtcAttestTxValidator.MostCharsOfABurnClaim} characters");
            foreach (var type in new[] { TransactionType.VBTC_V2_BTC_REORG, TransactionType.VBTC_V2_BTC_STALLED_REPORT, TransactionType.VBTC_V2_VAULT_REKEY,
                         TransactionType.VBTC_V2_PAYMENT_BOOKED, TransactionType.FINALITY_VOTES })
            {
                var tx = Attestation(type, Naming(misspelt, 1_000));
                var (ok, _) = await Verify(tx, Tip + 1);
                Assert.False(ok);
                Assert.Equal(0, (await CountingHeaderReads(() => Verify(tx, Tip + 1))).Reads);
                Assert.Equal(0, (await CountingHeaderReads(() => TransactionValidatorService.VerifyTX(tx))).Reads);
            }

            // A report the validators signed is still accepted, in a block and at admission.
            var bitcoinHeight = _btc.Mine(Pay(vault.Script, 100_000));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var signed = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1))));
            var (inBlock, blockReason) = await Verify(signed, Tip + 1);
            Assert.True(inBlock, blockReason);
            var (admitted, admissionReason) = await TransactionValidatorService.VerifyTX(signed);
            Assert.True(admitted, admissionReason);
        }

        private static VfxTx Shield(V from, object data, V? signer = null)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                TransactionType = TransactionType.VFX_SHIELD, Data = JsonConvert.SerializeObject(data),
            };
            tx.BuildPrivate(Tip + 1);
            var by = signer ?? from;
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        [Fact]
        public async Task AShieldItsSenderDidNotSign_IsRefusedForItsSignature_BeforeAnyContractItNamesIsLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var misspelt = vault.Uid.ToUpperInvariant();
            var many = Naming(misspelt, 400);

            var unsigned = Shield(Minter, many, signer: NewKey());
            Assert.True(unsigned.Data!.Length <= Globals.MaxPrivateTxDataSize);
            await RefusedWithoutHeaderReads(unsigned, NotSigned);

            // Data changed after it was signed: the sender's signature, over another hash.
            var changed = Shield(Minter, many);
            changed.Data = changed.Data!.Replace("\"1:1\"", "\"1:2\"");
            await RefusedWithoutHeaderReads(changed, "not equal to the private hash");

            // Signed by its sender, the shield is judged by the rule that looks the contracts up.
            await RefusedAfterHeaderReads(Shield(Minter, Naming(misspelt, 0)), InexactUid);
        }

        /// <summary>A shield as a wallet makes it: a VFX shield of <paramref name="amount"/>, or a vBTC shield of it from <paramref name="vault"/>.</summary>
        private static VfxTx ValidShield(V from, decimal amount, string? vault = null)
        {
            var units = (ulong)(amount * 100_000_000M);
            var blinding = VerifiedXCore.Privacy.PrivacyField.RandomCanonical();
            var commitment = new byte[VerifiedXCore.Privacy.PlonkNative.G1CompressedSize];
            VerifiedXCore.Privacy.PlonkNative.pedersen_commit(units, blinding, commitment);
            var payload = new VerifiedXCore.Models.Privacy.PrivateTxPayload
            {
                Version = 1, Kind = "shield", Asset = vault == null ? "VFX" : "VBTC:" + vault, TransparentInput = from.Address,
                Outs = { new VerifiedXCore.Models.Privacy.PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(commitment), NoteHashB64 = Convert.ToBase64String(VerifiedXCore.Privacy.PoseidonV1.NoteHash(units, blinding)) } },
            };
            if (vault == null) payload.TransparentAmount = amount;
            else { payload.VbtcContractUid = vault; payload.VbtcTransparentAmount = amount; }
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress,
                Amount = LedgerIntegrityRules.AsWrittenInABlock(vault == null ? amount : 0M), Fee = LedgerIntegrityRules.AsWrittenInABlock(0.00001M), Nonce = 0,
                TransactionType = vault == null ? TransactionType.VFX_SHIELD : TransactionType.VBTC_V2_SHIELD,
                Data = VerifiedXCore.Privacy.PrivateTxPayloadCodec.SerializeToJson(payload),
            };
            tx.BuildPrivate(Tip + 1);
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>
        /// The controls: a VFX shield and a vBTC shield as a wallet makes them are accepted in a block and at admission, with
        /// the shield's account check, its input cap and its contract cap in force and with them not yet in force.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AShieldAsAWalletMakesIt_IsAccepted_OnBothSidesOfTheShieldRules(bool rulesInForce)
        {
            var prior = (Globals.ShieldContractsNamedHeight, Globals.TransferInputsCapHeight);
            var priorPrivacyGate = Globals.VbtcPrivacyDisableHeight;
            try
            {
                Globals.VbtcPrivacyDisableHeight = long.MaxValue; // vBTC privacy on, whatever a test before set
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 500_000);
                (Globals.ShieldContractsNamedHeight, Globals.TransferInputsCapHeight) = rulesInForce ? (Tip + 1, Tip + 1) : (Tip + 2, Tip + 2);
                foreach (var shield in new[] { ValidShield(Minter, 1M), ValidShield(Minter, 0.002M, vault.Uid) })
                {
                    var (inBlock, blockWhy) = await Verify(shield, Tip + 1);
                    Assert.True(inBlock, $"{shield.TransactionType} in a block: {blockWhy}");
                    var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(shield);
                    Assert.True(admitted, $"{shield.TransactionType} at admission: {admittedWhy}");
                }
            }
            finally
            {
                (Globals.ShieldContractsNamedHeight, Globals.TransferInputsCapHeight) = prior;
                Globals.VbtcPrivacyDisableHeight = priorPrivacyGate;
            }
        }

        [Fact]
        public async Task AShieldFromAKeyWithNoAccount_IsRefusedForTheAccount_BeforeAnyContractItNamesIsLookedUp()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var misspelt = vault.Uid.ToUpperInvariant();
            var fresh = NewKey();

            // Signed by its sender, a fresh key: refused in the words its own validator uses, and not one contract read.
            var many = Shield(fresh, Naming(misspelt, 400));
            Assert.True(many.Data!.Length <= Globals.MaxPrivateTxDataSize);
            await RefusedWithoutHeaderReads(many, TransactionValidatorService.NewAccountNoBalanceReason);
            // Its sender with an account: judged by the rule that looks the contracts up, as before.
            await RefusedAfterHeaderReads(Shield(Minter, Naming(misspelt, 0)), InexactUid);
        }

        [Fact]
        public async Task FromTheHeight_AShieldNamingMoreContractsThanItsCap_IsRefusedForTheCount_BeforeAnyIsLookedUp()
        {
            var prior = Globals.ShieldContractsNamedHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var misspelt = vault.Uid.ToUpperInvariant();
                var max = VerifiedXCore.Privacy.PrivateTransactionValidatorService.MaxContractsNamed;
                var tooMany = VerifiedXCore.Privacy.PrivateTransactionValidatorService.TooManyShieldContractsNamedReason;
                var atTheCap = Shield(Minter, Naming(misspelt, max - 1));
                Assert.Equal(max, LedgerIntegrityRules.ReferencedContractUids(atTheCap).Count);
                var overTheCap = Shield(Minter, Naming(misspelt, max));
                Assert.Equal(max + 1, LedgerIntegrityRules.ReferencedContractUids(overTheCap).Count);
                var hundreds = Shield(Minter, Naming(misspelt, 400));

                // From the height: over the cap, refused for the count without one contract read; at the cap, judged as before.
                Globals.ShieldContractsNamedHeight = Tip + 1;
                await RefusedWithoutHeaderReads(overTheCap, tooMany);
                await RefusedWithoutHeaderReads(hundreds, tooMany);
                await RefusedAfterHeaderReads(atTheCap, InexactUid);

                // Below it the count is not judged: each is refused, as before, after the contracts it names were read.
                Globals.ShieldContractsNamedHeight = Tip + 2;
                await RefusedAfterHeaderReads(overTheCap, InexactUid);
                await RefusedAfterHeaderReads(hundreds, InexactUid);
            }
            finally { Globals.ShieldContractsNamedHeight = prior; }
        }

        [Fact]
        public async Task FromTheHeight_AShieldCarryingMoreInputsThanATransferTakes_IsRefused_BeforeItsVaultsAreLookedUp()
        {
            var prior = Globals.TransferInputsCapHeight;
            try
            {
                await Start();
                await CreateVault(H1 + 1);
                // A transfer's function and inputs carried by a shield: the holder limit reads them, as it reads a transfer's.
                object Carrying(int inputs) => new
                {
                    Function = "TransferVBTCV2()",
                    Inputs = Enumerable.Range(0, inputs).Select(i => new { SCUID = $"{i:x}:1", Amount = 0.00001M }).ToArray(),
                };
                var cap = $"carries at most {VBTCService.MaxMultiTransferInputs} inputs";
                var over = Shield(Minter, Carrying(VBTCService.MaxMultiTransferInputs + 1));

                Globals.TransferInputsCapHeight = Tip + 1;
                await RefusedWithoutHeaderReads(over, cap);
                var (_, atTheCapWhy) = await Verify(Shield(Minter, Carrying(VBTCService.MaxMultiTransferInputs)), Tip + 1);
                Assert.DoesNotContain(cap, atTheCapWhy ?? "");

                // Below the height it is not refused for its inputs.
                Globals.TransferInputsCapHeight = Tip + 2;
                var (_, belowWhy) = await Verify(over, Tip + 1);
                Assert.DoesNotContain(cap, belowWhy ?? "");
                var (_, admittedBelowWhy) = await TransactionValidatorService.VerifyTX(over);
                Assert.DoesNotContain(cap, admittedBelowWhy ?? "");
            }
            finally { Globals.TransferInputsCapHeight = prior; }
        }

        private static VfxTx PrivateTransfer(object data)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress,
                ToAddress = VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                TransactionType = TransactionType.VFX_PRIVATE_TRANSFER, Data = JsonConvert.SerializeObject(data),
                Signature = VerifiedXCore.Privacy.PrivacyConstants.PlonkSignatureSentinel,
            };
            tx.BuildPrivate(Tip + 1);
            return tx;
        }

        [Fact]
        public async Task AProofAuthorizedPrivateTransaction_NamingMoreContractsThanItsCap_IsRefusedForTheCount_BeforeAnyIsLookedUp()
        {
            var prior = Globals.PrivateTxContractsNamedHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                var misspelt = vault.Uid.ToUpperInvariant();
                var max = VerifiedXCore.Privacy.PrivateTransactionValidatorService.MaxContractsNamed;
                var tooMany = VerifiedXCore.Privacy.PrivateTransactionValidatorService.TooManyContractsNamedReason;
                // The count is of every contract the exactness rule would look up: those the Data names and the pool it spends from.
                // (whether the pool counts follows the supply rules' height).
                var pool = LedgerIntegrityRules.ReferencedContractUids(PrivateTransfer(Naming(misspelt, 0))).Count - 1;
                var atTheCap = PrivateTransfer(Naming(misspelt, max - 1 - pool));
                Assert.Equal(max, LedgerIntegrityRules.ReferencedContractUids(atTheCap).Count);
                var overTheCap = PrivateTransfer(Naming(misspelt, max - pool));
                Assert.Equal(max + 1, LedgerIntegrityRules.ReferencedContractUids(overTheCap).Count);
                var hundreds = PrivateTransfer(Naming(misspelt, 400));
                Assert.True(hundreds.Data!.Length <= Globals.MaxPrivateTxDataSize);

                // From the height: over the cap, refused for the count without one contract read; at the cap, judged as before.
                Globals.PrivateTxContractsNamedHeight = Tip + 1;
                await RefusedWithoutHeaderReads(overTheCap, tooMany);
                await RefusedWithoutHeaderReads(hundreds, tooMany);
                await RefusedAfterHeaderReads(atTheCap, InexactUid);

                // Below it the count is not judged: each is refused, as before, after the contracts it names were read.
                Globals.PrivateTxContractsNamedHeight = Tip + 2;
                await RefusedAfterHeaderReads(overTheCap, InexactUid);
                await RefusedAfterHeaderReads(hundreds, InexactUid);
            }
            finally { Globals.PrivateTxContractsNamedHeight = prior; }
        }

        /// <summary>
        /// From Globals.PrivateTxEntryLimitsHeight an unshield or private transfer is held, before any lookup, to the inputs a
        /// transfer may carry and to the contracts it may name counted whatever their fields' values: numbers in contract
        /// fields passed the count by name, and the holder limit read them as inputs and looked up a vault for each. Below
        /// the height each is judged as before.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AProofAuthorizedPrivateTransaction_IsHeldToTheInputCapAndANumericContractCount_BeforeAnyLookup()
        {
            var prior = (Globals.PrivateTxEntryLimitsHeight, Globals.PrivateTxContractsNamedHeight);
            try
            {
                await Start();
                await CreateVault(H1 + 1);
                var cap = $"carries at most {VBTCService.MaxMultiTransferInputs} inputs";
                var tooMany = VerifiedXCore.Privacy.PrivateTransactionValidatorService.TooManyContractsNamedReason;
                var max = VerifiedXCore.Privacy.PrivateTransactionValidatorService.MaxContractsNamed;
                var inputs = PrivateTransfer(new
                {
                    Function = VBTCService.MultiTransferFunction,
                    Inputs = Enumerable.Range(0, 200).Select(i => new { SCUID = i, Amount = 0.00001M }).ToArray(),
                });
                Assert.True(inputs.Data!.Length <= Globals.MaxPrivateTxDataSize);
                var numbers = PrivateTransfer(new { Entries = Enumerable.Range(0, max + 1).Select(i => new { SCUID = i }).ToArray() });
                // The count by name passes over both: numbers are not names.
                Globals.PrivateTxContractsNamedHeight = 1;
                Assert.True(LedgerIntegrityRules.ReferencedContractUids(numbers).Count <= max);

                Globals.PrivateTxEntryLimitsHeight = Tip + 1;
                await RefusedWithoutHeaderReads(inputs, cap);
                await RefusedWithoutHeaderReads(numbers, tooMany);

                // Below the height: not refused for either (their own rules judge them, as before).
                Globals.PrivateTxEntryLimitsHeight = Tip + 2;
                foreach (var tx in new[] { inputs, numbers })
                {
                    var (_, inBlock) = await Verify(tx, Tip + 1);
                    var (_, atAdmission) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.DoesNotContain(cap, inBlock);
                    Assert.DoesNotContain(cap, atAdmission);
                    Assert.NotEqual(tooMany, inBlock);
                    Assert.NotEqual(tooMany, atAdmission);
                }
            }
            finally { (Globals.PrivateTxEntryLimitsHeight, Globals.PrivateTxContractsNamedHeight) = prior; }
        }
    }
}
