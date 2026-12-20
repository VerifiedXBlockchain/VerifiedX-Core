using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From VaultAccountingV3Height the fees a vault's sweeps will pay are kept back from its owner's figure at the most a
    /// sweep can be fixed or raised to (BtcWithdrawals.SweepMaxFeeRate): kept back at the floor, a sweep fixed or raised
    /// above it took the difference from the holders after the owner had spent it. Block validation judges an owner's
    /// transfer by the same figure.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ASweepsFeeIsKeptBackAtTheCeiling(bool rule)
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height);
            Globals.VaultFeesBookedHeight = 1;
            Globals.VaultAccountingV3Height = rule ? 1 : long.MaxValue;
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                var kept = BtcCanonicalWithdrawal.VSize(1) * (rule ? BtcWithdrawals.SweepMaxFeeRate : BtcWithdrawals.SweepFeeRate);
                Assert.Equal(kept, BtcWithdrawals.SweepFeesAhead(vault, null, Tip + 1));
                var spendable = 0.002M - kept / 100_000_000M;
                Assert.Equal(spendable, await Spendable(vault, Minter));

                // An owner's transfer of more than that is refused in a block; of that much, taken.
                var holder = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder.Address, Balance = 100M, Nonce = 0 });
                VerifiedXCore.Models.Transaction VfxTxOf(decimal amount) => SignedBy(Minter, holder.Address, TransactionType.VBTC_V2_TRANSFER,
                    new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = holder.Address, Amount = amount });
                Assert.False((await Verify(VfxTxOf(spendable + 0.00000001M), Tip + 1)).Ok);
                var (ok, why) = await Verify(VfxTxOf(spendable), Tip + 1);
                Assert.True(ok, why);
            }
            finally { (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height) = prior; }
        }

        /// <summary>
        /// A vault with an open bridge lock can have an exit part pinned on its moving key at any block, and a sweep then outbids
        /// it up to BtcCanonicalWithdrawal.MaxFeeRate once it stalls: from the height its sweeps are kept back at that ceiling
        /// from the start (never more than the coins can pay), not only once a part is pinned. Kept back lower until then, an
        /// owner that spent its surplus first left the difference to the holders. A vault no lock draws on keeps the sweep ceiling.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AVaultWithAnOpenBridgeLock_KeepsItsSweepsBackAtTheExitOutbidCeiling()
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight);
            Globals.VaultFeesBookedHeight = 1;
            Globals.VaultAccountingV3Height = 1;
            Globals.SweepAndStepAgreeHeight = 1;   // below the accounting height on every network that sets it
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                var held = BtcAttestStore.Total(vault).HeldSats;
                Assert.Equal(System.Math.Min(BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepMaxFeeRate, held - BtcCanonicalWithdrawal.DustSats), BtcWithdrawals.SweepFeesAhead(vault, null, Tip + 1));

                // A lock made before the key fell due (a due vault takes no new one) is still open.
                VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.GetCollection().Insert(new VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState
                {
                    LockId = "a-lock", SmartContractUID = vault, Amount = 0.0005M, OwnerAddress = Minter.Address,
                });
                var ceiling = System.Math.Min(BtcCanonicalWithdrawal.VSize(1) * BtcCanonicalWithdrawal.MaxFeeRate, held - BtcCanonicalWithdrawal.DustSats);
                Assert.Equal(ceiling, BtcWithdrawals.SweepFeesAhead(vault, null, Tip + 1));
                Assert.Equal(0.002M - ceiling / 100_000_000M, await Spendable(vault, Minter));
            }
            finally { (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight) = prior; }
        }

        /// <summary>
        /// A reserve's delayed vBTC send settles in the block it falls due at, and the sender's figure was judged at the block
        /// after: in the block just below VaultAccountingV3Height the ceiling's fee was already kept back, and a send the old
        /// rules covered was refused a block early. That block is judged at its own height now; from the height, at the ceiling.
        /// </summary>
        [Fact]
        public async Task AReservesDelayedSend_InTheBlockBelowTheHeight_IsJudgedWithoutTheCeiling()
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height);
            Globals.VaultFeesBookedHeight = 1;
            try
            {
                var (vault, _, _, _) = await DueWithCeremonies(1);
                var floorKept = BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepFeeRate;
                var send = 0.002M - floorKept / 100_000_000M;                                   // covered with the floor's fee kept back
                var settling = Globals.LastBlock;

                Globals.VaultAccountingV3Height = settling.Height + 1;                           // the settling block is just below the height
                Assert.Equal(settling.Height, StateData.SettlementFeesHeight(settling));
                Assert.True(StateData.DeferredVbtcTransferStillCovered(vault, Minter.Address, send, StateData.SettlementFeesHeight(settling)));

                Globals.VaultAccountingV3Height = settling.Height;                               // the settling block is at the height
                Assert.Equal(settling.Height + 1, StateData.SettlementFeesHeight(settling));
                Assert.False(StateData.DeferredVbtcTransferStillCovered(vault, Minter.Address, send, StateData.SettlementFeesHeight(settling)));
            }
            finally { (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height) = prior; }
        }

        /// <summary>
        /// An exit part fixed on two coins of a key the vault then replaces: once it stalls, a sweep outbids it and takes both
        /// coins in its place. From VaultAccountingV3Height the fee kept back is that sweep's, at the rate a sweep outbids an
        /// exit part up to; booked by the part's change, one small coin, it kept back too little for it.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_APaymentsOwnCoinsOnAReplacedKey_AreBookedForTheSweepThatCanTakeThem()
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight,
                Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight);
            (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight) = (1, 1, 1, 1);
            (Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = (1, 1);
            var caster = Signers[0];
            Globals.BootstrapCasterAddresses.Add(caster.Address);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 600_000);
                await Deposit(vault.Script, 600_000);
                const long partSats = 1_000_000;
                var lockId = System.Guid.NewGuid().ToString("N");
                await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = partSats / 100_000_000M, AmountSats = partSats, EvmDestination = "0x" + new string('a', 40) }));
                var burn = "0x" + System.Guid.NewGuid().ToString("N") + System.Guid.NewGuid().ToString("N");
                var exit = SignedBy(caster, caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = vault.Uid, LockId = lockId,
                    Amount = partSats / 100_000_000M, AmountSats = partSats, TotalAmount = partSats / 100_000_000M, TotalAmountSats = partSats,
                    BtcDestination = BtcDest, BaseBurnTxHash = burn,
                    Allocations = new System.Collections.Generic.List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = partSats / 100_000_000M } },
                });
                exit.Fee = 0; exit.Build(); exit.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(exit.Hash, caster.Key, caster.Pub);
                await Mine(exit);
                var partRef = BtcWithdrawals.ExitRefOf(VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.GetByBurnHash(burn)!, vault.Uid);
                var pin = System.Linq.Enumerable.Single(Part(partRef).Pins);
                Assert.Equal(2, pin.Inputs.Count);

                // The vault is re-keyed; both coins stay under the old key, held by the part.
                var stillHere = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Take(Signers, 3));
                await ToNextEpoch(stillHere, leaving: System.Linq.Enumerable.Skip(Signers, 3));
                await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, caster.Address).Proof));
                Assert.True(BtcAttestStore.ScriptRowsForVault(vault.Uid)[0].RetiredAtVfxHeight > 0);

                var sweepOfBoth = System.Math.Min(BtcCanonicalWithdrawal.VSize(2) * BtcCanonicalWithdrawal.MaxFeeRate, 1_200_000 - BtcCanonicalWithdrawal.DustSats);
                Assert.Equal(sweepOfBoth, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1));
                Assert.True(sweepOfBoth > BtcCanonicalWithdrawal.VSize(1) * BtcCanonicalWithdrawal.MaxFeeRate);   // more than one coin's

                // A second payment holding the same coins (as a takeover leaves two) books them once: they are two coins.
                var twin = Newtonsoft.Json.JsonConvert.DeserializeObject<VaultWithdrawalRow>(Newtonsoft.Json.JsonConvert.SerializeObject(Part(partRef)))!;
                twin.Ref = partRef + "-twin";
                twin.IsBridgeExit = false;
                BtcAttestStore.SaveWithdrawal(twin);
                Assert.Equal(sweepOfBoth, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1));
            }
            finally
            {
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight,
                    Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = prior;
                Globals.BootstrapCasterAddresses.Remove(caster.Address);
            }
        }
    }
}
