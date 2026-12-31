using System;
using System.Linq;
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
        private static VaultCoinRow ARecentCoin(string vault, string script, int n, long sats) => new()
        {
            Outpoint = $"{n:x64}:0", SmartContractUID = vault, ScriptHex = script, ValueSats = sats, Status = VaultCoinStatus.Unspent,
            CreatedInHeight = BtcAttestStore.GetMeta()!.EventsThroughHeight, CreditedAtVfxHeight = Tip, RequiredDepthAtCredit = BtcDepositMaturity.MostRequired,
        };

        /// <summary>
        /// Requests to withdraw, too, take the recent deposits of their vault from what another admission read, also when many come at once and
        /// while coins of another vault are written; what is written of their own vault they see at once.
        /// </summary>
        [Fact]
        public async Task RequestsAdmittedAtOneTip_ReadTheRecentDepositsOnce_WhileOtherVaultsCoinsAreWritten()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 2_000_000);
            await Mine(Transfer(vault.Uid, 0.002M));
            var other = await CreateVault(Tip + 1, keyHolders: Signers);
            for (var i = 0; i < 40; i++) BtcAttestStore.SaveCoin(ARecentCoin(vault.Uid, vault.Script.ToHex(), i, 1_000), null);
            using var reads = CountedAttestStore.Install();
            var state = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
            var spendable = VBTCService.AttestedOwnerSpendable(state, Minter.Address, Tip + 1);
            Assert.True(spendable > 0.001M);
            async Task<(bool, string)> Judge(decimal amount) => await TransactionValidatorService.VerifyTX(Request(vault.Uid, amount, Minter));
            async Task Same(decimal amount, bool taken)
            {
                var kept = await Judge(amount);
                Assert.True(kept.Item1 == taken, kept.Item2);
                VaultFigureReads.OffForTests = true;
                try { Assert.Equal(await Judge(amount), kept); }
                finally { VaultFigureReads.OffForTests = false; }
            }
            var above = spendable + 0.0001M;

            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = VaultFigureReads.ReadsForTests;
            var many = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => { await start.Task; return await Judge(above); })).ToArray();
            start.SetResult(true);
            Assert.All(await Task.WhenAll(many), answer => Assert.False(answer.Item1));
            Assert.InRange(VaultFigureReads.ReadsForTests - before, 1, 3);

            for (var i = 0; i < 5; i++)
            {
                BtcAttestStore.SaveCoin(ARecentCoin(other.Uid, other.Script.ToHex(), 1_000 + i, 1_000), null);
                before = VaultFigureReads.ReadsForTests;
                reads.Reset();
                Assert.False((await Judge(above)).Item1);
                Assert.Equal((0, 0), (VaultFigureReads.ReadsForTests - before, reads.Documents(BtcAttestStore.Coins)));
            }
            await Same(above, taken: false);

            // A coin of its own vault: read again, and as it is now.
            BtcAttestStore.SaveCoin(ARecentCoin(vault.Uid, vault.Script.ToHex(), 2_000, 1_000), null);
            before = VaultFigureReads.ReadsForTests;
            await Same(above, taken: false);
            Assert.True(VaultFigureReads.ReadsForTests > before);
        }

        /// <summary>
        /// A block's rows are written before they are committed, and until then every other thread reads the ones before them, at the
        /// tip the block has already moved. What an admission reads in between counts no longer once they are committed.
        /// </summary>
        [Fact]
        public async Task WhatAnAdmissionReadsWhileABlocksRowsAreOpen_EndsWithTheCommit()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 2_000_000);
            using var other = new NodeThread();
            (long Young, long Backing) Admission() => other.Run(() =>
            {
                using var scope = VaultFigureReads.Open(admission: true);
                return Task.FromResult((BtcDepositMaturity.YoungSats(vault.Uid), BtcVaultKeys.BackingSats(vault.Uid)));
            });
            var before = Admission();
            Assert.True(BtcAttestStore.Db.BeginTrans());
            BtcAttestStore.SaveCoin(ARecentCoin(vault.Uid, vault.Script.ToHex(), 1, 70_000), null);
            Assert.Equal(before, Admission());          // read again, and still the rows of before
            other.Run(() => { DbContext.Commit(); return Task.FromResult(true); }); // another thread's commit is not that of these rows
            Assert.Equal(before, Admission());
            DbContext.Commit();

            Assert.Equal((before.Young + 70_000, before.Backing + 70_000), Admission());
        }
    }
}
