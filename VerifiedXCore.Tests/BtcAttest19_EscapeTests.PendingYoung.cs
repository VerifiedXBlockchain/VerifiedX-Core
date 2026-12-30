using System.Threading.Tasks;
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
        [Fact]
        public async Task ComparingWithAWaitingSend_ReadsRecentDepositsOnceUntilACoinChanges()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 150_000);
            for (int i = 0; i < 4; i++) await Deposit(vault.Script, 20_000);
            using var reads = CountedAttestStore.Install();
            var state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
            var balance = VBTCService.AttestedOwnerSpendable(state, Minter.Address, Tip + 1);
            Assert.True(balance > 0);
            var waiting = Transfer(vault.Uid, balance * 0.6M);
            var next = Transfer(vault.Uid, balance * 0.6M, _other);
            var summary = new Transaction
            {
                Hash = waiting.Hash, FromAddress = waiting.FromAddress, ToAddress = waiting.ToAddress, Amount = waiting.Amount,
                Fee = waiting.Fee, Nonce = waiting.Nonce, TransactionType = waiting.TransactionType,
                Signature = waiting.Signature, Timestamp = waiting.Timestamp
            };
            (bool Ok, string Why) Compare() => SameBlockDebitGuard.CheckAgainstPending(next, new[] { summary }, _ => waiting);
            (bool Ok, string Why) Fresh()
            {
                VaultFigureReads.OffForTests = true;
                try { return Compare(); }
                finally { VaultFigureReads.OffForTests = false; }
            }
            var expected = Fresh();
            Assert.False(expected.Ok);
            reads.Reset();
            Assert.Equal(expected, Compare());
            var once = reads.Documents(BtcAttestStore.Coins);
            using (VaultFigureReads.Open(admission: true, transfer: true))
                BtcDepositMaturity.YoungSats(vault.Uid);
            Assert.Equal(once, reads.Documents(BtcAttestStore.Coins));
            Assert.InRange(once, 4, 5);
            BtcAttestStore.NoteAccountingWrite(); // neither the coins nor their wait changed
            Assert.Equal(expected, SameBlockDebitGuard.CheckAgainstPending(next, new[] { waiting }));
            Assert.Equal(expected, Compare());
            Assert.Equal(once, reads.Documents(BtcAttestStore.Coins));

            await Deposit(vault.Script, 150_000);
            var after = Fresh();
            Assert.True(after.Ok, after.Why);
            reads.Reset();
            using (VaultFigureReads.Open(admission: true, transfer: true))
                BtcDepositMaturity.YoungSats(vault.Uid);
            Assert.True(reads.Documents(BtcAttestStore.Coins) > 0);
            reads.Reset();
            Assert.Equal(after, Compare());
            Assert.Equal(0, reads.Documents(BtcAttestStore.Coins));
        }

        [Fact]
        public async Task CountingWaitingSendsForAPlainPayment_SharesTheAdmissionRead()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 150_000);
            for (int i = 0; i < 4; i++) await Deposit(vault.Script, 20_000);
            var pool = TransactionData.GetPool();
            var send = Transfer(vault.Uid, 0.0001m);
            pool.Insert(send);
            var waiting = TransactionData.WaitingRows(pool, x => x.Hash == send.Hash);
            Assert.Single(waiting);
            using var reads = CountedAttestStore.Install();
            VaultFigureReads.OffForTests = true;
            try { Assert.Equal(waiting, SameBlockDebitGuard.StillCovered(waiting, pool)); }
            finally { VaultFigureReads.OffForTests = false; }
            reads.Reset();
            Assert.Equal(waiting, SameBlockDebitGuard.StillCovered(waiting, pool));
            Assert.InRange(reads.Documents(BtcAttestStore.Coins), 4, 5);
            BtcAttestStore.NoteAccountingWrite();
            reads.Reset();
            Assert.Equal(waiting, SameBlockDebitGuard.StillCovered(waiting, pool));
            Assert.Equal(0, reads.Documents(BtcAttestStore.Coins));
            Assert.False(VaultFigureReads.InAdmission);
        }
    }
}
