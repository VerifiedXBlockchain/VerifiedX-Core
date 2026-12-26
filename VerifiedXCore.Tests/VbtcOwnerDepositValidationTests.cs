using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The vBTC V2 owner deposit check through VerifyTX, the same-block debit guard and block building: the owner's
    /// deposit is enforced by validators at admission and block proposal, "could not verify" is never reported as
    /// "insufficient", block validation never asks Electrum, and block building keeps an unverifiable transaction in
    /// the mempool instead of deleting it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VbtcOwnerDepositValidationTests : IDisposable
    {
        private const string Vault = "d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0:1786715889";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly string _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly bool _priorIsBlockCaster = Globals.IsBlockCaster;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _recipient = NewKey();

        public VbtcOwnerDepositValidationTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"ownerdeposit_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            _priorLastBlock = Globals.LastBlock;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 1_018_200, Timestamp = TimeUtil.GetTime() };
            foreach (var k in new[] { _owner, _recipient })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 100M, Nonce = 0 });

            // A vault the owner holds no ledger rows on: every debit must come from the Bitcoin deposit.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = Vault, ContractData = VbtcTestContracts.VaultContractData(Vault, _owner.Address, "tb1pvault"),
                MinterAddress = _owner.Address, OwnerAddress = _owner.Address, SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX>(),
            });
            Globals.ValidatorAddress = "";
            Globals.IsBlockCaster = false;
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            Globals.ValidatorAddress = _priorValidatorAddress;
            Globals.IsBlockCaster = _priorIsBlockCaster;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private Transaction OwnerTransfer(decimal amount)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _recipient.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = Vault, FromAddress = _owner.Address, ToAddress = _recipient.Address, Amount = amount }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        private static async Task<(bool Ok, string Reason)> VerifyAs(ElectrumCheckMode mode, Transaction tx)
        {
            using (ElectrumCheckScope.Enter(mode))
                return await TransactionValidatorService.VerifyTX(tx);
        }

        /// <summary>
        /// A transfer naming an ordinary contract of the owner's (a vault's features, but code that reads the clock, so the
        /// chain does not read it as a vault) whose code gives a long text as its deposit address: the balance is asked for
        /// that text, and nothing of it is remembered.
        /// </summary>
        [Fact]
        public async Task LocalSubmit_AContractWhoseDepositAddressIsNotAnAddress_LeavesNothingInTheBalanceLookup()
        {
            const string ordinary = "d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1:1786715889";
            var body = NEW29_ContractCodeTests.WithCode(VbtcTestContracts.VaultContractData(ordinary, _owner.Address, "tb1q" + new string('q', 20_000)),
                "function Clock() : bool\n{\n   return dateProc(\"5\")\n}");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = ordinary, ContractData = body, MinterAddress = _owner.Address, OwnerAddress = _owner.Address,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX>(),
            });
            using var electrum = new FakeElectrum(("a", true, 0M), ("b", true, 0M));
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _recipient.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = ordinary, FromAddress = _owner.Address, ToAddress = _recipient.Address, Amount = 0.01M }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);

            var (ok, _) = await TransactionValidatorService.VerifyTX(tx);

            Assert.False(ok);
            Assert.NotEmpty(electrum.Asked); // the text was asked for, as the deposit address
            Assert.Equal(0, VerifiedXCore.Bitcoin.ElectrumX.DepositBalanceLookup.RememberedCount);
        }

        /// <summary>An ordinary contract of the owner's: a vault's features, but code that reads the clock, so not a vault.</summary>
        private string OrdinaryContract(string uid, string depositAddress)
        {
            var body = NEW29_ContractCodeTests.WithCode(VbtcTestContracts.VaultContractData(uid, _owner.Address, depositAddress),
                "function Clock() : bool\n{\n   return dateProc(\"5\")\n}");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = _owner.Address, OwnerAddress = _owner.Address,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX>(),
            });
            return body;
        }

        private Transaction OwnerTransferOn(string uid, decimal amount)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _recipient.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = _owner.Address, ToAddress = _recipient.Address, Amount = amount }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        /// <summary>Runs <paramref name="test"/> with the plain-code and smallest-position rules in force, as on a network that has them.</summary>
        private static async Task WithPositionRules(Func<Task> test)
        {
            var (priorPlain, priorPosition) = (Globals.PathAuditRulesHeight, Globals.VaultMinimumPositionHeight);
            Globals.PathAuditRulesHeight = 1;
            Globals.VaultMinimumPositionHeight = 1;
            try { await test(); }
            finally { (Globals.PathAuditRulesHeight, Globals.VaultMinimumPositionHeight) = (priorPlain, priorPosition); }
        }

        /// <summary>
        /// The smallest-position rule holds on watched vaults only: for a debit on another contract it answers without asking
        /// the balance, so the contract's code is not run for its deposit address there.
        /// </summary>
        [Fact]
        public Task MinimumPosition_OnAContractThatIsNotAWatchedVault_RunsNoCode() => WithPositionRules(async () =>
        {
            const string ordinary = "d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2:1786715889";
            var body = OrdinaryContract(ordinary, "tb1q" + new string('q', 2_000));
            Globals.ValidatorAddress = "xValidator";
            using var electrum = new FakeElectrum(("a", true, 0M));
            var reads = 0;
            VerifiedXCore.Models.SmartContracts.SmartContractMain.DecompileForTests = text => { if (text == body) Interlocked.Increment(ref reads); };
            try
            {
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                    Assert.Null(SameBlockDebitGuard.MinimumPositionRefusal(OwnerTransferOn(ordinary, 0.01M)));
            }
            finally { VerifiedXCore.Models.SmartContracts.SmartContractMain.DecompileForTests = null; }
            Assert.Equal(0, reads);
            Assert.Empty(electrum.Asked);
            await Task.CompletedTask;
        });

        /// <summary>
        /// Many refused debits on an ordinary contract of the sender's, offered by a peer at once to a validator: the contract's
        /// code is read only in the places admission keeps for contract reads, never more at once.
        /// </summary>
        [Fact]
        public Task PeerAdmission_ManyRefusedDebitsAtOnce_ReadTheContractOnlyInAdmissionsPlaces() => WithPositionRules(async () =>
        {
            const string ordinary = "d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3:1786715889";
            var body = OrdinaryContract(ordinary, "tb1q" + new string('q', 2_000));
            Globals.ValidatorAddress = "xValidator";
            using var electrum = new FakeElectrum(("a", true, 0M), ("b", true, 0M));
            var reading = 0;
            var most = 0;
            VerifiedXCore.Models.SmartContracts.SmartContractMain.DecompileForTests = text =>
            {
                if (text != body) return;
                var now = Interlocked.Increment(ref reading);
                int seen;
                do { seen = most; } while (now > seen && Interlocked.CompareExchange(ref most, now, seen) != seen);
                Thread.Sleep(50); // a read that takes a while, as a heavy body's does
                Interlocked.Decrement(ref reading);
            };
            try
            {
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                    await TransactionValidatorService.VerifyTX(OwnerTransferOn(ordinary, 0.01M)); // the node learns it is no vault
                most = 0;
                var debits = Enumerable.Range(1, 16).Select(i => OwnerTransferOn(ordinary, 0.01M + i * 0.00000001M)).ToList();
                var verdicts = await Task.WhenAll(debits.Select(tx => Task.Run(async () =>
                {
                    using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                        try { return (await TransactionValidatorService.VerifyTX(tx)).Item1; }
                        catch (VerifiedXCore.Data.NodeStateFaultException) { return false; } // not judged now: no place or no allowance
                })));
                Assert.DoesNotContain(true, verdicts);
            }
            finally { VerifiedXCore.Models.SmartContracts.SmartContractMain.DecompileForTests = null; }
            Assert.InRange(most, 0, VerifiedXCore.Trillium.ContractAdmissionReads.Places);
        });

        [Fact]
        public async Task LocalSubmit_DepositCovers_Accepted()
        {
            using var electrum = new FakeElectrum(("a", true, 1.0M));
            var result = await TransactionValidatorService.VerifyTX(OwnerTransfer(0.5M));
            Assert.True(result.Item1, result.Item2);
        }

        [Fact]
        public async Task LocalSubmit_NoServerAnswers_SaysRetry_NotInsufficient()
        {
            using var electrum = new FakeElectrum(("a", false, 0M), ("b", false, 0M));
            var (ok, reason) = await TransactionValidatorService.VerifyTX(OwnerTransfer(0.5M));
            Assert.False(ok);
            Assert.True(VbtcOwnerDeposit.IsUnverifiable(reason), reason);
            Assert.DoesNotContain("Insufficient", reason);
        }

        [Fact]
        public async Task LocalSubmit_ShortfallConfirmedByTwoServers_Insufficient()
        {
            using var electrum = new FakeElectrum(("a", true, 0.1M), ("b", true, 0.1M));
            var (ok, reason) = await TransactionValidatorService.VerifyTX(OwnerTransfer(0.5M));
            Assert.False(ok);
            Assert.Contains("Insufficient", reason);
        }

        [Fact]
        public async Task PeerAdmission_PlainNode_DoesNotAskElectrum_AndDoesNotDropTheTransaction()
        {
            using var electrum = new FakeElectrum(("a", false, 0M));
            var (ok, reason) = await VerifyAs(ElectrumCheckMode.PeerAdmission, OwnerTransfer(0.5M));
            Assert.True(ok, reason);
            Assert.Empty(electrum.Asked);
        }

        [Fact]
        public async Task PeerAdmission_Validator_NoAnswer_Admits_ButAConfirmedShortfallIsRefused()
        {
            Globals.ValidatorAddress = "xValidator";
            using (var electrum = new FakeElectrum(("a", false, 0M)))
            {
                var (ok, reason) = await VerifyAs(ElectrumCheckMode.PeerAdmission, OwnerTransfer(0.5M));
                Assert.True(ok, reason);
                Assert.NotEmpty(electrum.Asked);
            }
            using (new FakeElectrum(("a", true, 0.1M)))
            {
                var (ok, reason) = await VerifyAs(ElectrumCheckMode.PeerAdmission, OwnerTransfer(0.5M));
                Assert.False(ok);
                Assert.Contains("Insufficient", reason);
            }
        }

        [Fact]
        public async Task BlockProposal_NoAnswer_IsUnverifiable()
        {
            Globals.ValidatorAddress = "xValidator";
            using var electrum = new FakeElectrum(("a", false, 0M));
            var (ok, reason) = await VerifyAs(ElectrumCheckMode.BlockProposal, OwnerTransfer(0.5M));
            Assert.False(ok);
            Assert.True(VbtcOwnerDeposit.IsUnverifiable(reason), reason);
        }

        [Fact]
        public async Task BlockValidation_NeverAsksElectrum()
        {
            using var electrum = new FakeElectrum(("a", true, 0M));
            var result = await TransactionValidatorService.VerifyTX(OwnerTransfer(0.5M), false, true, false, null, false, 1_018_201);
            Assert.True(result.Item1, result.Item2); // trusts the producer, as before
            Assert.Empty(electrum.Asked);
        }

        [Fact]
        public void DebitGuard_PlainNodeRelaying_DoesNotJudgeOwners_ProposalUsesTheLedgerLowerBound()
        {
            var ownerKey = new SameBlockDebitGuard.DebitKey(SameBlockDebitGuard.LedgerKind.VbtcV2, Vault, _owner.Address);
            using var electrum = new FakeElectrum(("a", false, 0M));

            using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                Assert.Null(SameBlockDebitGuard.PolicyBalance(ownerKey));
            Assert.Empty(electrum.Asked);

            Globals.ValidatorAddress = "xValidator";
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                Assert.Null(SameBlockDebitGuard.PolicyBalance(ownerKey)); // no answer: block proposal judges it
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                Assert.Equal(0M, SameBlockDebitGuard.PolicyBalance(ownerKey)); // ledger alone (none here)
        }

        /// <summary>
        /// An owner's second debit of a vault is judged beside the one that waits, by what the owner has. A store with no room at that moment
        /// says nothing of that: at admission there is no verdict, and the transaction is taken when it comes again. A block proposal goes on
        /// without it.
        /// </summary>
        [Fact]
        public async Task DebitGuard_ABalanceThisNodeCouldNotRead_IsNoOverspend()
        {
            Globals.ValidatorAddress = "xValidator";
            using var electrum = new FakeElectrum(("a", true, 1M));
            var (waiting, tx) = (OwnerTransfer(0.2M), OwnerTransfer(0.5M));
            TransactionData.GetPool().InsertSafe(waiting);
            foreach (var mode in new[] { ElectrumCheckMode.PeerAdmission, ElectrumCheckMode.LocalSubmit })
                using (ElectrumCheckScope.Enter(mode))
                {
                    using (new FullStoreTests.Full(DbContext.DB_VBTCWithdrawalRequests))
                    {
                        var fault = await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionData.DoubleSpendReplayCheck(tx));
                        Assert.Contains("could not be read on this node", fault.Message);
                        var (refused, added) = await TransactionData.AdmitSubmitted(tx, () => Task.FromResult<string?>(null));       // a raw route
                        Assert.Contains("could not check it", refused);
                        Assert.False(added);
                        Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash));
                    }
                    Assert.False(await TransactionData.DoubleSpendReplayCheck(tx));
                    Assert.True(await TransactionData.DoubleSpendReplayCheck(OwnerTransfer(1.5M)));
                }

            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
            {
                using (new FullStoreTests.Full(DbContext.DB_VBTCWithdrawalRequests))
                    Assert.Equal(waiting.Hash, Assert.Single(TransactionData.ClosingPasses(new List<Transaction> { waiting, tx })).Hash);
                Assert.Equal(2, TransactionData.ClosingPasses(new List<Transaction> { waiting, tx }).Count);
            }
        }

        [Fact]
        public async Task BlockBuilding_KeepsAnUnverifiableTransactionInTheMempool()
        {
            Globals.ValidatorAddress = "xValidator";
            var tx = OwnerTransfer(0.5M);
            tx.TransactionRating = TransactionRating.A; // set on receipt; block building skips unrated transactions
            TransactionData.GetPool().InsertSafe(tx);

            using (new FakeElectrum(("a", false, 0M)))
            {
                var proposed = await TransactionData.ProcessTxPool();
                Assert.DoesNotContain(proposed, t => t.Hash == tx.Hash);
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash)); // kept for a later block
            }

            using (new FakeElectrum(("a", true, 1.0M)))
            {
                var proposed = await TransactionData.ProcessTxPool();
                Assert.Contains(proposed, t => t.Hash == tx.Hash);
            }
        }

        [Fact]
        public async Task BlockBuilding_StillDeletesAConfirmedShortfall()
        {
            Globals.ValidatorAddress = "xValidator";
            var tx = OwnerTransfer(0.5M);
            tx.TransactionRating = TransactionRating.A; // set on receipt; block building skips unrated transactions
            TransactionData.GetPool().InsertSafe(tx);

            using (new FakeElectrum(("a", true, 0.1M)))
            {
                var proposed = await TransactionData.ProcessTxPool();
                Assert.DoesNotContain(proposed, t => t.Hash == tx.Hash);
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash));
            }
        }
    }
}
