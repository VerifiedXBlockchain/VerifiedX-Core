using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Theory]
        [InlineData(1)]
        [InlineData(500)]
        public async Task TransferAdmissionsKeepTheVaultsFiguresAtThisTipAndABlockReadsItsOwn(int count)
        {
            var prior = Globals.VaultFeesBookedHeight;
            try
            {
                await Start();
                Globals.VaultFeesBookedHeight = 1;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var uid = vault.Uid;
                await Deposit(vault.Script, 150_000);
                using (StateWriteContext.WritingAt(Tip))
                {
                    var key = BtcAttestStore.ScriptRowForVault(uid)!;
                    key.RekeyDueSinceVfxHeight = Tip;
                    BtcAttestStore.SaveScript(key);
                    for (int i = 0; i < count; i++)
                        BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                        {
                            Ref = "fixed-" + i, SmartContractUID = uid, State = VaultWithdrawalState.Pinned,
                            DestinationScriptHex = "0014" + i.ToString("x40"), AmountSats = 10_000,
                            Pins = new() { new VaultPin { Txid = i.ToString("x64"), PinnedAtVfxHeight = Tip, FeeRate = 10 } }
                        });
                }
                using var counts = CountedAttestStore.Install();
                var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                decimal Balance() => VBTCService.AttestedOwnerSpendable(state, Minter.Address, Tip + 1);
                var balance = Balance();
                Assert.True(balance > 0);
                long Rows() => counts.Documents(BtcAttestStore.Withdrawals) + counts.Documents(FixedFigures.Collection);
                const decimal sat = 0.00000001M;
                counts.Reset();
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var checks = Enumerable.Range(0, 4).Select(async _ =>
                {
                    var send = Transfer(uid, balance, _other);
                    await start.Task;
                    return await TransactionValidatorService.VerifyTX(send);
                }).ToArray();
                var before = VaultFigureReads.ReadsForTests;
                start.SetResult(true);
                foreach (var (allowed, reason) in await Task.WhenAll(checks)) Assert.True(allowed, reason);
                Assert.Equal(3, VaultFigureReads.ReadsForTests - before);
                Assert.True(Rows() >= count);
                Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new Transaction
                {
                    FromAddress = Minter.Address, Hash = new string('3', 64), Height = Tip
                }, "another-vault", "other-lock", 0.0006m, 60_000, "dest", Tip));
                foreach (var amount in new[] { balance - sat, balance, balance + sat })
                {
                    var tx = Transfer(uid, amount, _other);
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = "other", SmartContractUID = "another-vault", State = VaultWithdrawalState.Pinned
                    });
                    BtcAttestStore.NoteLedgerWritten();
                    BtcAttestStore.NoteWritten();
                    counts.Reset();
                    var result = await TransactionValidatorService.VerifyTX(tx);
                    Assert.Equal(amount <= balance, result.Item1);
                    Assert.Equal(0, Rows());
                    Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));
                    VaultFigureReads.OffForTests = true;
                    try { Assert.Equal(await TransactionValidatorService.VerifyTX(tx), result); }
                    finally { VaultFigureReads.OffForTests = false; }
                    counts.Reset();
                    Assert.Equal(result.Item1, (await Verify(tx, Tip + 1)).Item1);
                    Assert.True(Rows() >= count);
                }

                var current = BtcAttestStore.ScriptRowForVault(uid)!;
                current.RekeyDueSinceVfxHeight = 0;
                BtcAttestStore.SaveScript(current);
                Assert.True(Balance() > balance);
                var above = Transfer(uid, balance + sat, _other);
                var (now, why) = await TransactionValidatorService.VerifyTX(above);
                Assert.True(now, why);

                // A ledger debit affects the very next transfer, even with the three inputs kept.
                VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX
                {
                    FromAddress = Minter.Address, ToAddress = "-", Amount = -0.0001M
                });
                SmartContractStateTrei.UpdateSmartContract(state);
                counts.Reset();
                var after = await TransactionValidatorService.VerifyTX(above);
                Assert.False(after.Item1);
                Assert.Equal(0, Rows());
                VaultFigureReads.OffForTests = true;
                try { Assert.Equal(await TransactionValidatorService.VerifyTX(above), after); }
                finally { VaultFigureReads.OffForTests = false; }
            }
            finally { Globals.VaultFeesBookedHeight = prior; }
        }
    }
}
