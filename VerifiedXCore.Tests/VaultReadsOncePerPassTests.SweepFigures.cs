using System;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task SweepFeesAndYoungCoins_StayAcrossLedgerWrites_AndFollowTheLocksAndPins()
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            const string uid = "sweep-figures";
            var script = new VaultDepositScriptRow
            {
                SmartContractUID = uid, Generation = 1, ScriptHex = "5120" + new string('e', 64), RekeyDueSinceVfxHeight = Tip
            };
            BtcAttestStore.SaveScript(script);
            var meta = BtcAttestStore.GetMeta() ?? new AttestationMetaRow { EventsThroughHeight = 4000 };
            BtcAttestStore.SaveMeta(meta);
            var point = BtcAttestStore.OutpointKey(7123.ToString("x64"), 0);
            BtcAttestStore.SaveCoin(new VaultCoinRow
            {
                SmartContractUID = uid, ScriptHex = script.ScriptHex, Outpoint = point,
                CreatedInHeight = meta.EventsThroughHeight, CreditedAtVfxHeight = Tip,
                RequiredDepthAtCredit = BtcDepositMaturity.MostRequired, ValueSats = 10_000_000, Status = VaultCoinStatus.Unspent
            }, null);
            var prior = Globals.VaultAccountingV3Height;
            Globals.VaultAccountingV3Height = 0;
            try
            {
                long Fees() => BtcWithdrawals.SweepFeesAhead(uid, null, Tip);
                using var scope = VaultFigureReads.Open(settling: true);
                var withoutLock = Fees();
                Assert.Equal(BtcCanonicalWithdrawal.VSize(1) * BtcWithdrawals.SweepMaxFeeRate, withoutLock);
                var young = BtcDepositMaturity.YoungSats(uid);
                Assert.Equal(10_000_000, young);
                var before = VaultFigureReads.ReadsInScope;
                var version = BtcAttestStore.WritesVersion;
                var state = new SmartContractStateTrei { SmartContractUID = uid, LedgerMoved = true };
                VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "holder", Amount = 1m });
                VaultLedgerStore.SaveMovedLedger(state);
                Assert.True(BtcAttestStore.WritesVersion > version);
                Assert.Equal(young, BtcDepositMaturity.YoungSats(uid));
                Assert.Equal(withoutLock, Fees());
                Assert.Equal(before, VaultFigureReads.ReadsInScope);

                var tx = new Transaction { FromAddress = "holder", Hash = new string('3', 64), Height = Tip };
                Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(tx, uid, "sweep-lock", 0.0006m, 60_000, "dest", Tip));
                Assert.Equal(BtcCanonicalWithdrawal.VSize(1) * BtcCanonicalWithdrawal.MaxFeeRate, Fees());
                Assert.True(VBTCBridgeLockState.ApplyPartialUnlock("sweep-lock", 0.0006m, 60_000));
                Assert.Equal(withoutLock, Fees());

                var pinned = BtcAttestStore.Coin(point)!;
                pinned.Status = VaultCoinStatus.Pinned;
                pinned.PinnedToRef = "sweep:scheduled";
                BtcAttestStore.SaveCoin(pinned, BtcAttestStore.Coin(point));
                Assert.Equal(0, Fees());
                Assert.Equal(young, BtcDepositMaturity.YoungSats(uid));
                var now = VaultFigureReads.ReadsInScope;
                VBTCBridgeLockState.NoteChanged();
                Assert.Equal(0, Fees());
                Assert.True(VaultFigureReads.ReadsInScope > now);
            }
            finally { Globals.VaultAccountingV3Height = prior; }
        }
    }
}
