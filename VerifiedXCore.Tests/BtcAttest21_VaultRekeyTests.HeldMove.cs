using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An S3C vault's owner moved its key to a new pool, whose key was recorded and may hold the vault's Bitcoin by now, and a
    /// rewind removes both. The re-key is held, and the chain takes it only once it has the owner's move again.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>One pass; what it puts back is mined, one block each.</summary>
        private async Task<TransactionType[]> PassAndMined(SendingAs node)
        {
            await node.Pass();
            var put = TransactionData.GetPool().FindAll().ToList();
            foreach (var tx in put) await Mine(tx);
            TransactionData.GetPool().DeleteAll();
            return put.Select(t => t.TransactionType).ToArray();
        }

        /// <summary>A snapshot at the tip; the blocks that registered the pools stay the stored ones at their heights.</summary>
        private static async Task<long> SnapshotAtTheTip()
        {
            StoreApplied(Tip - 1);
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            VBTCValidatorRegistry.GetActiveValidatorsAt(10);                 // another height: the last test's list for this one is kept by the block's hash
            return Tip;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AMove_ThatARewindRemoves_IsPutBack_AndTheKeyMadeForItIsTheVaultsAgain(bool putBack)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var slot = await SnapshotAtTheTip();
                var move = MoveBy(Minter, vault);
                await Mine(move);
                var made = S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address);
                var rekey = RekeyTx(vault, made.Proof);
                await Mine(rekey);
                Assert.Equal(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                await GoBackTo(slot);
                Assert.NotEqual(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);

                Assert.False((await Verify(rekey, Tip + 1)).Ok);
                if (!putBack) return;
                Assert.Equal(new[] { TransactionType.VBTC_V2_S3C_VAULT_MOVE }, await PassAndMined(node));
                Assert.Equal(new[] { TransactionType.VBTC_V2_VAULT_REKEY }, await PassAndMined(node));
                Assert.Equal(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                Assert.Empty(await PassAndMined(node));
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// The key made for the first move was moved on as well, and the rewind removes both moves and both keys. Each move goes back
        /// for the key it was asked for: the second waits for the first one's key. The first is hours old and made again by its owner's wallet.
        /// </summary>
        [Fact]
        public async Task MovesOneAfterTheOther_GoBackEachForItsOwnKey()
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var slot = await SnapshotAtTheTip();
                var move = MoveBy(Minter, vault);
                move.Timestamp -= 7_200;
                move.Build();
                move.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                await Apply(Tip + 1, move);
                await Mine(RekeyTx(vault, S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address).Proof));
                await Mine(MoveBy(Minter, vault, _otherPool.Select(p => p.Address)));
                var last = S3C(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(_otherPool.Count), Minter.Address);
                await Mine(RekeyTx(vault, last.Proof));
                await GoBackTo(slot);
                Assert.Equal(4, SignedRequestCarry.Held().Count);

                Assert.Equal(new[] { TransactionType.VBTC_V2_S3C_VAULT_MOVE }, await PassAndMined(node));
                Assert.Equal(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), BtcAttestStore.ScriptRowForVault(vault)!.MoveTo);
                Assert.Equal(new[] { TransactionType.VBTC_V2_VAULT_REKEY }, await PassAndMined(node));
                Assert.Equal(new[] { TransactionType.VBTC_V2_S3C_VAULT_MOVE }, await PassAndMined(node));
                Assert.Equal(new[] { TransactionType.VBTC_V2_VAULT_REKEY }, await PassAndMined(node));
                Assert.Equal(last.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                Assert.Empty(await PassAndMined(node));
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// Since the rewind the vault's owner has named another set on the new chain: the held move does not take its place, not by
        /// the owner's own wallet either. It stays held, and the operator is told at once.
        /// </summary>
        [Fact]
        public async Task AHeldMove_IsNotSentInPlaceOfTheSetItsOwnerHasNamedSince()
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var slot = await SnapshotAtTheTip();
                await Mine(MoveBy(Minter, vault));
                await GoBackTo(slot);
                await Mine(MoveBy(Minter, vault, _otherPool.Select(p => p.Address)));

                Assert.Empty(await PassAndMined(node));
                Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);
                Assert.Equal(_otherPool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), BtcAttestStore.ScriptRowForVault(vault)!.MoveTo);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }
    }
}
