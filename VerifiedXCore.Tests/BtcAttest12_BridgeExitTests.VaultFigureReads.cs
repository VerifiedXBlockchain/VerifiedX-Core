using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault transaction on several coins that no withdrawal holds any more (a release, or a spend that voided the
    /// holder) is matched against the vault's waiting requests once for each coin after the first. Each match used to work
    /// out the vault's owner figure again for every waiting request; it is worked out once per coin now, as nothing is
    /// written until a request takes the payment; each retry of a waiting request reads it once, not twice. Driven through VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task ASpendOnManyCoins_IsMatchedToTheWaitingRequests_WithOneOwnerFigurePerCoin()
        {
            var priorVree = Globals.VreeActivationHeight;
            var priorShortfall = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VreeActivationHeight = 1;                   // payments are attributed by destination
            Globals.VaultShortfallSharedFromStartHeight = 1;    // a waiting request's share is worked out when matched
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                _paidVault = vault.Script;
                const int coins = 5;
                var deposits = new System.Collections.Generic.List<NBitcoin.Transaction>();
                for (var i = 0; i < coins; i++) deposits.Add(await Deposit(vault.Script, 100_000));

                // One withdrawal holds all five coins; the next waits, and is copied until 200 wait.
                var holds = await Mine(Request(vault.Uid, 0.0049M, Minter, feeRate: 1));
                Assert.Equal(coins, WithdrawalRow(holds, vault.Uid).Pins[0].Inputs.Count);
                var waits = await Mine(Request(vault.Uid, 0.0001M, Minter, feeRate: 1));
                var waiting = WithdrawalRow(waits, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Waiting, waiting.State);
                const int requests = 200;
                var rows = BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals);
                for (var i = 1; i < requests; i++)
                {
                    var copy = rows.FindById(waiting.Ref);
                    copy.RequestHash = $"{i:x64}";
                    copy.Ref = BtcWithdrawals.RefOf(copy.RequestHash, vault.Uid);
                    rows.Insert(copy);
                }
                Assert.Equal(requests, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Waiting).Count);

                // A transaction the chain never fixed spends all five coins and pays an address that is no request's.
                var spend = Pay(deposits.Select(d => new OutPoint(d.GetHash(), 0)).ToArray(), (Elsewhere(), 490_000));
                var before = BtcWithdrawals.OwnerFigureReads;
                await Report(_btc.Mine(spend));
                var reads = BtcWithdrawals.OwnerFigureReads - before;

                Assert.Equal(VaultWithdrawalState.Void, WithdrawalRow(holds, vault.Uid).State);       // its coins went elsewhere
                Assert.NotNull(BtcAttestStore.Payment(spend.GetHash().ToString(), vault.Uid));         // kept for a later request
                // Four coins after the first, each matched against 200 waiting requests, were 800 owner figures, and the report's
                // retry of each waiting request read two (its kept payments, then its own share): about 1,200 in all. Now one per
                // coin, and one per retry.
                Assert.True(reads <= requests + coins, $"{reads} owner figures for a report matching {coins - 1} coins against {requests} waiting requests");
            }
            finally
            {
                Globals.VreeActivationHeight = priorVree;
                Globals.VaultShortfallSharedFromStartHeight = priorShortfall;
            }
        }

        private static decimal CompletedFromRows(string vault) =>
            VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetCompletedWithdrawalRows(vault, long.MaxValue).Sum(x => x.Amount);

        /// <summary>
        /// From the height a watched vault's completed withdrawals are one total: built at the height's block from the
        /// completed requests, moved when Bitcoin shows a withdrawal paid and when a rewind opens it again, and equal at
        /// every step to reading the completed requests. The owner's figure reads the total, not every completed request.
        /// </summary>
        [Fact]
        public async Task AWatchedVaultsCompletedWithdrawals_AreOneTotal_FromTheHeight()
        {
            var prior = Globals.VaultFiguresHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                _paidVault = vault.Script;
                await Deposit(vault.Script, 1_000_000);
                await Deposit(vault.Script, 1_000_000);

                // Paid before the height: read from the rows.
                var first = await Mine(Request(vault.Uid, 0.001M, Minter, feeRate: 1));
                await SignAndConfirm(WithdrawalRow(first, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, WithdrawalRow(first, vault.Uid).State);
                Assert.Null(VaultFigures.CompletedBtc(vault.Uid, Tip + 1));

                // The height: built from the requests at its block's start.
                Globals.VaultFiguresHeight = Tip + 1;
                await Mine(Transfer(vault.Uid, 0.0001M));
                Assert.True(VaultFigures.Built());
                Assert.Equal(CompletedFromRows(vault.Uid), VaultFigures.CompletedBtc(vault.Uid, Tip + 1));
                Assert.Equal(0.001M, VaultFigures.CompletedBtc(vault.Uid, Tip + 1));

                // Paid after it: the total moves with the request.
                var second = await Mine(Request(vault.Uid, 0.002M, Minter, feeRate: 1));
                var settledAt = _btc.Mine(BtcTx.Parse(WithdrawalRow(second, vault.Uid).Pins[0].TxHex, Network.Main));
                await Report(settledAt);
                Assert.Equal(VaultWithdrawalState.Settled, WithdrawalRow(second, vault.Uid).State);
                Assert.Equal(CompletedFromRows(vault.Uid), VaultFigures.CompletedBtc(vault.Uid, Tip + 1));
                Assert.Equal(0.003M, VaultFigures.CompletedBtc(vault.Uid, Tip + 1));

                // Bitcoin drops the block that paid it: the request is open again, and the total with it.
                await Reorganise(settledAt - 1);
                Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(second, vault.Uid).State);
                Assert.Equal(CompletedFromRows(vault.Uid), VaultFigures.CompletedBtc(vault.Uid, Tip + 1));
                Assert.Equal(0.001M, VaultFigures.CompletedBtc(vault.Uid, Tip + 1));

                // Five thousand completed requests more: the owner's figure reads the total, not them.
                var requests = VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!;
                var template = requests.FindAll().First(x => x.TransactionHash == first.Hash);
                requests.InsertBulk(Enumerable.Range(0, 5_000).Select(i => { var c = requests.FindById(template.Id); c.Id = 0; c.TransactionHash = $"{i:x64}"; return c; }));
                var state = VerifiedXCore.Models.SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                long Allocated(System.Action read) { var b = System.GC.GetTotalAllocatedBytes(true); read(); return System.GC.GetTotalAllocatedBytes(true) - b; }
                Allocated(() => VerifiedXCore.Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(state, Minter.Address, Tip + 1));
                var withTotal = Allocated(() => VerifiedXCore.Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(state, Minter.Address, Tip + 1));
                var oneRead = Allocated(() => CompletedFromRows(vault.Uid));
                Assert.True(withTotal * 10 < oneRead, $"the owner's figure allocated {withTotal:N0} bytes; one read of the completed requests allocates {oneRead:N0}");
            }
            finally { Globals.VaultFiguresHeight = prior; }
        }
    }
}
