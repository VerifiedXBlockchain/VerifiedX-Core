using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class StoreBufferPoolTests
    {
        // ── What a step writes of the state ──────────────────────────────────────────────────────

        /// <summary>
        /// What leaves a vault's transparent balance for the shielded one, or comes back, is written to the vault's ledger, which is state:
        /// a write that fails there leaves the block's apply incomplete, as one anywhere else does.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.VBTC_V2_SHIELD, false)]
        [InlineData(TransactionType.VBTC_V2_SHIELD, true)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD, false)]
        [InlineData(TransactionType.VBTC_V2_UNSHIELD, true)]
        public async Task ALedgerWriteOfAShieldedTransfer_ThatFails_MakesTheApplyIncomplete(TransactionType type, bool fails)
        {
            await Start();
            const string holder = "xHolderOfTheVault";
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            (vault.LedgerMoved, vault.LedgerHolders, vault.LedgerNegative) = (true, 0, 0M);
            SmartContractStateTrei.UpdateSmartContract(vault);
            var failing = false;
            DbContext.DB_SmartContractStateTrei = WatchedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI, (call, collection) =>
            {
                if (failing && call == "Upsert" && collection == VaultLedgerStore.Entries().Name) throw new IOException("There is not enough space on the disk.");
            });
            var tx = new VfxTx
            {
                Hash = "shielded", TransactionType = type, Timestamp = 50, Fee = 0.000003M,
                FromAddress = type == TransactionType.VBTC_V2_SHIELD ? holder : PrivacyConstants.ShieldedPoolAddress,
                ToAddress = type == TransactionType.VBTC_V2_SHIELD ? PrivacyConstants.ShieldedPoolAddress : holder,
                Data = JsonConvert.SerializeObject(new PrivateTxPayload { Asset = "VBTC:" + Vault, Kind = type == TransactionType.VBTC_V2_SHIELD ? "t2z" : "z2t", VbtcContractUid = Vault, VbtcTransparentAmount = 0.5M }),
            };
            StateData.BlockStartFailedAtHeight = -1;

            failing = fails;
            var applied = await StateData.UpdateTreis(new VfxBlock { Height = 7, StateRoot = "sr", Transactions = new List<VfxTx> { tx } });
            failing = false;

            var balance = VaultLedgerStore.Entries().FindAll().SingleOrDefault(e => e.Address == holder)?.Balance ?? 0M;
            Assert.Equal(fails ? 0M : type == TransactionType.VBTC_V2_SHIELD ? -0.5M : 0.5M, balance);
            Assert.Equal(!fails, applied);
            Assert.Equal(fails ? 7 : -1, StateData.BlockStartFailedAtHeight);
        }
    }
}
