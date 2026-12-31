using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// What is kept of a vault's coins is changed by comparing a coin's row before a write with the one after. A copy made before the change must
        /// therefore say all the row said, a field added later included, and nothing done to the one may show in the other.
        /// </summary>
        [Fact]
        public void ACopyOfACoinsRow_HasEveryFieldOfIt_AndSharesNoList()
        {
            object? Filled(Type type)
            {
                type = Nullable.GetUnderlyingType(type) ?? type;
                if (type == typeof(string)) return "text";
                if (type == typeof(bool)) return true;
                if (type.IsEnum) return Enum.GetValues(type).Cast<object>().Last();
                if (type == typeof(List<string>)) return new List<string> { "one", "two" };
                return type == typeof(long) || type == typeof(int) ? Convert.ChangeType(7, type) : null;
            }
            var row = new VaultCoinRow();
            var fields = typeof(VaultCoinRow).GetProperties().Where(p => p.CanWrite).ToList();
            Assert.True(fields.Count >= 19);
            foreach (var field in fields)
            {
                var value = Filled(field.PropertyType);
                Assert.True(value != null, $"{field.Name} is of a type this test does not fill yet");
                Assert.NotEqual(value, field.GetValue(row));
                field.SetValue(row, value);
            }

            var copy = row.Copy();
            Assert.NotSame(row, copy);
            foreach (var field in fields)
            {
                Assert.Equal(field.GetValue(row), field.GetValue(copy));
                if (!field.PropertyType.IsValueType && field.PropertyType != typeof(string))
                    Assert.False(ReferenceEquals(field.GetValue(row), field.GetValue(copy)), $"{field.Name} is one object of both rows");
            }
            copy.AlsoPinnedTo!.Add("three");
            Assert.Equal(2, row.AlsoPinnedTo!.Count);
            Assert.Null(new VaultCoinRow().Copy().AlsoPinnedTo);
        }

        /// <summary>
        /// A withdrawal is held for a payment, and another coin its own transaction names is free. A Bitcoin rewind drops the payment and the block
        /// that made the free coin: the withdrawal is fixed again and names that coin, which is orphaned in the same step. What the key's coins
        /// come to is then what a start of the node counts, whether the key was stranded before or is later.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARewindThatReopensAHeldWithdrawal_LeavesTheCoinsOfItsKeyAsAStartCountsThem(bool strandedBefore)
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            const string vault = "reopened", request = "held";
            var key = new VaultDepositScriptRow
            {
                SmartContractUID = vault, ScriptHex = OutputKey(1), Generation = 1, RetiredAtVfxHeight = Tip, StrandedSinceVfxHeight = strandedBefore ? Tip : 0
            };
            BtcAttestStore.SaveScript(key);
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = OutputKey(2), Generation = 2 });
            var (paid, free, payment) = (BtcAttestStore.OutpointKey(1.ToString("x64"), 0), BtcAttestStore.OutpointKey(2.ToString("x64"), 0), 3.ToString("x64"));
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
            {
                SmartContractUID = vault, Ref = request, RequestVfxHeight = Tip, State = VaultWithdrawalState.Held, HeldForTxid = payment, HeldUntilVfxHeight = Tip + 100,
                AmountSats = 90_000, DestinationScriptHex = OutputKey(3),
                Pins = new() { new() { Txid = 4.ToString("x64"), Inputs = new() { paid, free }, PinnedAtVfxHeight = Tip } },
            });
            BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                SmartContractUID = vault, ScriptHex = key.ScriptHex, Outpoint = paid, ValueSats = 60_000, CreatedInHeight = 1, Status = VaultCoinStatus.Spent,
                PinnedToRef = request, SpentInHeight = 120, SpentByTxid = payment,
            }, null);
            BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                SmartContractUID = vault, ScriptHex = key.ScriptHex, Outpoint = free, ValueSats = 70_000, CreatedInHeight = 100, Status = VaultCoinStatus.Unspent,
            }, null);
            Assert.Equal(strandedBefore ? 70_000 : 0, BtcVaultKeys.StrandedSats(vault));

            BtcWithdrawals.OnRewind(90, new Transaction { Hash = 6.ToString("x64") }, Tip);
            Assert.Equal((VaultCoinStatus.Pinned, VaultCoinStatus.Orphaned), (BtcAttestStore.Coin(paid)!.Status, BtcAttestStore.Coin(free)!.Status));
            Assert.Equal(VaultWithdrawalState.Pinned, BtcAttestStore.Withdrawal(request)!.State);
            if (!strandedBefore)
            {
                key.StrandedSinceVfxHeight = Tip;
                BtcAttestStore.SaveScript(key);
            }
            var kept = (BtcVaultKeys.StrandedSats(vault), BtcVaultKeys.BackingSats(vault));
            BtcAttestStore.RebuildHeldByKey(); // as a start does
            Assert.Equal((BtcVaultKeys.StrandedSats(vault), BtcVaultKeys.BackingSats(vault)), kept);
            Assert.Equal(60_000, kept.Item1);
        }
    }
}
