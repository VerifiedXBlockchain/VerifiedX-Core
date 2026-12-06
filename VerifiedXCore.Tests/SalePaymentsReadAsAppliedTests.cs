using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A sale completion's apply (StateData.CompleteSaleSmartContract) reads its Data with ConsensusData.ParseObjectNoDates
    /// and pays the first inner payment tagged "1/2" (seller) and the first tagged "2/2" (royalty payee). The checks before
    /// it (SameBlockDebitGuard.SalePaidTransactions: the block's debit sum, the sale's amount and payment rules) read the
    /// same Data with date parsing on, so an inner payment whose Data looked like a date was rewritten as this node's local
    /// text ("2026-01-20T12:00:00+00:00" as "01/20/2026 ..." in en-US, which holds "1/2") and could be picked instead of
    /// the one the apply pays, on some nodes and not others. From Globals.SalePaymentsReadAsAppliedHeight they read it as
    /// the apply does.
    /// </summary>
    public class SalePaymentsReadAsAppliedTests
    {
        /// <summary>Midday UTC: read as local time at any offset from -12 to +14 it is 20 or 21 January, and "01/20" and "01/21" both hold "1/2".</summary>
        private const string Dated = "2026-01-20T12:00:00+00:00";

        private static Transaction Inner(string to, decimal amount, string data) => new()
        {
            TransactionType = TransactionType.TX, FromAddress = "xBuyer", ToAddress = to, Amount = amount, Fee = 0.00001M, Data = data,
        };

        /// <summary>A royalty sale's completion whose first inner entry carries no tag but date-shaped Data.</summary>
        private static Transaction Completion() => new()
        {
            TransactionType = TransactionType.NFT_SALE, FromAddress = "xBuyer", ToAddress = "xSeller",
            Data = JsonConvert.SerializeObject(new
            {
                Function = "Sale_Complete()", ContractUID = "abc:1", Royalty = true,
                Transactions = new List<Transaction>
                {
                    Inner("xOther", 7M, Dated),
                    Inner("xSeller", 9M, "[\"1/2\"]"),
                    Inner("xPayee", 1M, "[\"2/2\"]"),
                },
            }),
        };

        [Fact]
        public void FromTheHeight_TheSalesPaymentsAndTheBuyersDebit_AreTheOnesTheApplyPays_InAnyCulture()
        {
            var priorGate = Globals.SalePaymentsReadAsAppliedHeight;
            var priorDates = Globals.DataDatesAsTextHeight;
            var priorCulture = CultureInfo.CurrentCulture;
            try
            {
                Globals.DataDatesAsTextHeight = 100;
                Globals.SalePaymentsReadAsAppliedHeight = 200;
                CultureInfo.CurrentCulture = new CultureInfo("en-US");
                var sale = Completion();

                var paid = SameBlockDebitGuard.SalePaidTransactions(sale, 200);
                Assert.Equal(new[] { "xSeller", "xPayee" }, paid.Select(p => p.Tx.ToAddress));
                // The debit block validation sums for the buyer is what the apply takes: the seller's and the payee's.
                Assert.Equal(10.00002M, SameBlockDebitGuard.GetDebits(sale, 200).Single().Amount);

                // Below the height it is read as before: the date-shaped entry, rewritten as "01/20/2026 ...", is taken as
                // the seller's payment, which the apply does not pay.
                Assert.Equal(new[] { "xOther", "xPayee" }, SameBlockDebitGuard.SalePaidTransactions(sale, 199).Select(p => p.Tx.ToAddress));
                Assert.Equal(8.00002M, SameBlockDebitGuard.GetDebits(sale, 199).Single().Amount);

                // A culture whose dates hold no "1/2" picks the same payments from the height.
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                Assert.Equal(new[] { "xSeller", "xPayee" }, SameBlockDebitGuard.SalePaidTransactions(sale, 200).Select(p => p.Tx.ToAddress));
            }
            finally
            {
                CultureInfo.CurrentCulture = priorCulture;
                Globals.DataDatesAsTextHeight = priorDates;
                Globals.SalePaymentsReadAsAppliedHeight = priorGate;
            }
        }
    }
}
