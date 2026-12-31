using System;
using System.Collections.Generic;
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
        /// <summary>
        /// A send its owner's waiting ones leave nothing for is refused once the vault's figure is known. A write to another vault leaves that figure
        /// as it is known. One to the vault itself makes it be worked out again: from what is kept of the vault's keys, not from their coins, with a
        /// sweep fixed on the key as well.
        /// </summary>
        [Fact]
        public async Task SendsRefusedForWhatWaits_GoThroughTheVaultsFreeCoinsOnce()
        {
            const int free = 50_000, sends = 12;
            using var heights = new FixedRowHeights();
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var other = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(other.Script, 1_000_000);
            var uid = vault.Uid;
            await Deposit(vault.Script, 3_000_000_000);
            FixedOnOneCoinEach(uid, 1, true, "swept");
            SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, free, i => 5_000 + i % 100, (coin, _) => coin.CreatedInHeight = 1);
            ReplaceTheKey(uid);

            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            var balance = VBTCService.AttestedOwnerSpendable(state, Minter.Address, Tip + 1);
            Assert.True(balance > 0);
            var expected = BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: false);
            Assert.True(expected > 0);
            var pool = TransactionData.GetPool();
            pool.Insert(Transfer(uid, balance * 0.6M));
            var waiting = TransactionData.WaitingRows(pool, x => x.FromAddress == Minter.Address);
            Assert.Single(waiting);

            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation); // nothing kept yet
            var visited = new List<long>();
            var rows = new List<long>();
            void Refused()
            {
                var send = Transfer(uid, balance * 0.6M, _other);
                Assert.Equal(waiting, SameBlockDebitGuard.StillCovered(waiting, pool));
                var (ok, why) = SameBlockDebitGuard.CheckAgainstPending(send, waiting.Select(w => w.WithoutData()), x => pool.FindById(x.Id));
                Assert.False(ok);
                Assert.Contains(SameBlockDebitGuard.ReasonPrefix, why);
            }
            for (var i = 0; i < sends; i++)
            {
                var (coin, was) = (BtcAttestStore.CoinsOf(other.Uid).Single(), BtcAttestStore.CoinsOf(other.Uid).Single());
                coin.CreatedInHeight--;
                BtcAttestStore.SaveCoin(coin, was);
                if (i > 0)
                {
                    var known = VaultFigureReads.ReadsForTests;
                    Refused();
                    Assert.Equal(known, VaultFigureReads.ReadsForTests);
                }
                BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(uid)!);
                counts.Reset();
                var (before, reads) = (BtcAttestStore.FreeCoinsVisitedForTests, VaultFigureReads.ReadsForTests);
                Refused();
                Assert.True(VaultFigureReads.ReadsForTests > reads); // worked out again
                visited.Add(BtcAttestStore.FreeCoinsVisitedForTests - before);
                rows.Add(counts.Documents(BtcAttestStore.Coins));
            }
            Console.WriteLine($"refused sends went through {string.Join(", ", visited)} free coins and read {string.Join(", ", rows)} coin rows");
            Assert.Equal(expected, FeesAsWalked(uid));
            Assert.InRange(visited[0], 0, 2 * free);
            Assert.All(visited.Skip(1), n => Assert.InRange(n, 0, 5));
            Assert.All(rows.Skip(1), n => Assert.InRange(n, 0, 20));
        }
    }
}
