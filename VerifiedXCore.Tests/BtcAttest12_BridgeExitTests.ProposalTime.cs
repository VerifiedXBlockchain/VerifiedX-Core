using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MeasuredTime_TransfersAndLocksOnTheSameVaultCanBothBeProposed(bool slowLocks)
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 2_000_000);
            var rows = new List<Transaction>();
            for (var i = 0; i < 13; i++)
            {
                var from = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = from.Address, Balance = 100M, Nonce = 0 });
                await Mine(Transfer(vault.Uid, 0.001M, to: from));
                var locking = i < 12 ? slowLocks : !slowLocks;
                var tx = locking
                    ? SignedBy(from, from.Address, TransactionType.VBTC_V2_BRIDGE_LOCK, new
                    {
                        Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = Guid.NewGuid().ToString("N"),
                        Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x" + new string('a', 40),
                    })
                    : Transfer(vault.Uid, 0.001M, from);
                tx.TransactionRating = TransactionRating.A;
                rows.Add(tx);
            }

            var prior = (TransactionData.ProposalMilliseconds, TransactionData.FullCheckingForTests, Globals.LastBlock.Hash);
            try
            {
                foreach (var tx in rows)
                {
                    var (ok, why) = await Verify(tx, Tip + 1);
                    Assert.True(ok, why);
                    Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));
                    MempoolEvictionUtility.NoteInserted(tx);
                }
                var lane = MempoolSizeUtility.Lane.Rest;
                var pool = TransactionData.GetPool().FindAll().ToList();
                var late = rows.Last().Hash;
                for (var seed = 0; ; seed++)
                {
                    Assert.InRange(seed, 0, 100);
                    Globals.LastBlock.Hash = $"turns{seed}";
                    var order = new MempoolSizeUtility.BlockCut(pool, Globals.LastBlock.Hash).Order(lane);
                    Assert.Equal(rows.Count, order.Count);
                    if (!order.Take(8).Any(t => t.Hash == late)) break;
                }
                var seen = new List<string>();
                long clock = 0;
                TransactionData.ProposalMilliseconds = () => clock;
                TransactionData.FullCheckingForTests = tx =>
                {
                    seen.Add(tx.Hash);
                    if (tx.Hash != late) clock += (MempoolSizeUtility.ProposalTimeMs + 7) / 8;
                };
                var chosen = await TransactionData.ProcessTxPool();
                Assert.Equal(late, seen[1]);
                Assert.Contains(chosen, tx => tx.Hash == late);
                Assert.Contains(chosen, tx => tx.Hash == seen[0]);
            }
            finally
            {
                (TransactionData.ProposalMilliseconds, TransactionData.FullCheckingForTests, Globals.LastBlock.Hash) = prior;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }
    }
}
