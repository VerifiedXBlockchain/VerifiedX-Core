using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EqualFeesAtAPageBoundary_AreTriedInTheSameOrderAfterReinsertion(bool tagged)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(tagged);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var refs = Enumerable.Range(1, 71).Select(i => $"{i:D4}|{vault.Uid}").ToList();
                StateWriteContext.SetHeight(Tip);
                try
                {
                    foreach (var reference in refs)
                        BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                        {
                            Ref = reference, SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                            AmountSats = 50_000, FeeRate = 3, RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, WaitingReason = "coins",
                        });
                }
                finally { StateWriteContext.Clear(); }
                BudgetFrom(true);
                var expected = refs.OrderBy(r => tagged ? BtcAttestStore.OrderTagOf(r) : r, StringComparer.Ordinal).ToArray();
                for (var pass = 0; pass < 2; pass++)
                {
                    if (pass == 1) WithdrawalRowsInTheOtherOrder();
                    var received = new List<string>();
                    string? after = null;
                    for (var i = 0; i < 4; i++)
                    {
                        var page = BtcAttestStore.ReportRetryPage(vault.Uid, after, 32, null);
                        if (page.Count == 0) break;
                        if (tagged) Assert.InRange(page.Count, 1, 32);
                        after = page[^1].Order;
                        received.AddRange(page.Select(p => p.Row.Ref));
                    }
                    Assert.Equal(expected, received);
                }
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
