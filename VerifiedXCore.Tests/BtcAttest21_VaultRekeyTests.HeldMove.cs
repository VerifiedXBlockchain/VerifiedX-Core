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
        /// for the key it was asked for: the second waits for the first one's key. The first was signed hours ago and is made again by its
        /// owner's wallet.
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

        private static VfxTx SignedAgo(VfxTx tx, V by, long seconds)
        {
            tx.Timestamp -= seconds;
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private VfxTx ToTheOtherPool(string vault) => MoveBy(Minter, vault, _otherPool.Select(p => p.Address));

        /// <summary>A vault, the owner's moves of it before and after the point a rewind goes back to, and the key the last one's set made.</summary>
        private async Task<string> MovedAndRemoved(bool wallet, Func<string, VfxTx[]> before, Func<string, VfxTx[]> after, List<V> last)
        {
            var vault = await S3CVaultAndANewPool();
            if (wallet) CreatorsWallet();
            Globals.S3CVaultMoveHeight = Tip + 1;
            foreach (var move in before(vault)) await Apply(Tip + 1, move);
            var slot = await SnapshotAtTheTip();
            foreach (var move in after(vault)) await Apply(Tip + 1, move);
            var made = S3C(vault, last, FrostDkgAttestation.RekeyThreshold(last.Count), Minter.Address);
            await Mine(RekeyTx(vault, made.Proof));
            await GoBackTo(slot);
            return made.KeyUid;
        }

        /// <summary>
        /// The owner named one set and then, before a key was made, another in its place; or the first again after that. The rewind removes
        /// only the last move and its key. What the chain has was named before it, so the last one goes back in its place.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task AMoveThatReplacedAnother_GoesBackInItsPlace(bool toTheFirstAgain, bool hoursOld)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = "";
                var key = await MovedAndRemoved(wallet: hoursOld,
                    v => { vault = v; return toTheFirstAgain ? new[] { MoveBy(Minter, v), ToTheOtherPool(v) } : new[] { MoveBy(Minter, v) }; },
                    v => new[] { SignedAgo(toTheFirstAgain ? MoveBy(Minter, v) : ToTheOtherPool(v), Minter, hoursOld ? 7_200 : 0) }, toTheFirstAgain ? _pool : _otherPool);
                Assert.Equal(new[] { TransactionType.VBTC_V2_S3C_VAULT_MOVE }, await PassAndMined(node));
                Assert.Equal(new[] { TransactionType.VBTC_V2_VAULT_REKEY }, await PassAndMined(node));
                Assert.Equal(key, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                Assert.Empty(await PassAndMined(node));
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// Two moves of one key are removed. Where each sender's transactions go in their order, the first goes back a block before the second.
        /// </summary>
        [Fact]
        public async Task TwoMovesOfOneKey_EndWithTheSetNamedLast_OnceNoncesAreEnforced()
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                (Globals.S3CVaultMoveHeight, Globals.TXHeightRule4) = (Tip + 1, Tip - 1);
                var slot = await SnapshotAtTheTip();
                await Mine(MoveBy(Minter, vault));
                await Mine(ToTheOtherPool(vault));
                var made = S3C(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(_otherPool.Count), Minter.Address);
                await Mine(RekeyTx(vault, made.Proof));
                await GoBackTo(slot);
                for (var i = 0; i < 3; i++) Assert.Single(await PassAndMined(node));
                Assert.Equal(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// Of the two the first is past the age a block takes, and a validator has put back the second. The owner's wallet does not make the
        /// first again behind it: the set named last would not be the one the key is moved to.
        /// </summary>
        [Fact]
        public async Task AnEarlierMove_IsNotMadeAgainBehindALaterOne()
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = "";
                var key = await MovedAndRemoved(wallet: false, v => { vault = v; return Array.Empty<VfxTx>(); },
                    v => new[] { SignedAgo(MoveBy(Minter, v), Minter, 4_000) }, _pool);
                // The second one, at its owner's next nonce, as a validator sends it.
                var later = ToTheOtherPool(vault);
                later.Nonce++;
                SignedAgo(later, Minter, 0);
                TransactionData.GetPool().InsertSafe(later);
                CreatorsWallet();
                Globals.ValidatorAddress = "";
                await node.Pass();
                Assert.Equal(later.Hash, Assert.Single(TransactionData.GetPool().FindAll()).Hash);
                Assert.Contains("later move", SignedRequestCarry.Held().Single(h => h.TxJson.Contains(BtcVaultKeys.MoveFunction)).LastRefusal);
                Assert.NotNull(key);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// Days after the rewind the owner may want the vault's key where it is (it may have sold the vault and have it back): the wallet
        /// makes a move again within three days, and leaves it to its owner after that.
        /// </summary>
        [Theory]
        [InlineData(1, true)]
        [InlineData(4, false)]
        public async Task AMove_IsMadeAgainWithinDaysOnly(int days, bool made)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                await MovedAndRemoved(wallet: true, _ => Array.Empty<VfxTx>(), v => new[] { SignedAgo(MoveBy(Minter, v), Minter, 7_200) }, _pool);
                var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
                foreach (var row in rows.FindAll().ToList())
                {
                    row.HeldAt -= days * 86_400L;
                    rows.Update(row);
                }
                await node.Pass();
                Assert.Equal(made ? 1 : 0, TransactionData.GetPool().Count(t => t.TransactionType == TransactionType.VBTC_V2_S3C_VAULT_MOVE));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>A restore that failed after it wiped the state holds the same blocks again: each move keeps the key it was asked for, which only the first reading could say.</summary>
        [Fact]
        public async Task AMoveHeldAgainFromAWipedState_KeepsTheKeyItWasAskedFor()
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var slot = await SnapshotAtTheTip();
                await Mine(MoveBy(Minter, vault));
                await Mine(RekeyTx(vault, S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address).Proof));
                await Mine(ToTheOtherPool(vault));
                var last = S3C(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(_otherPool.Count), Minter.Address);
                await Mine(RekeyTx(vault, last.Proof));
                StoreApplied(slot);
                SignedRequestCarry.HoldAbove(slot);
                BlockRollbackUtility.WipeChainDerivedState();
                await GoBackTo(slot);
                for (var i = 0; i < 4; i++) Assert.Single(await PassAndMined(node));
                Assert.Equal(last.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// The move goes back hours after its key was made: the key falls due anew then, and the chain takes no ceremony run before that. The
        /// operator is told at once what brings the key in, and it does: with another key of the same set recorded, this one is
        /// recorded beside it.
        /// </summary>
        [Fact]
        public async Task AKeyTooOldForItsMovePutBack_IsReported_AndIsRecordedBesideTheNextOne()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.RekeyDueTimeHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight, Globals.RekeyCeremonyTimeHeight);
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                CreatorsWallet();
                (Globals.S3CVaultMoveHeight, Globals.RekeyDueTimeHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight, Globals.RekeyCeremonyTimeHeight) = (Tip + 1, 1, 1, 1, 1);
                var slot = await SnapshotAtTheTip();
                async Task At(VfxTx tx, long ago)
                {
                    var block = new Block { Height = Tip + 1, Hash = $"b{Tip + 1}", StateRoot = "root", Timestamp = TimeUtil.GetTime() - ago, Transactions = new List<VfxTx> { tx } };
                    Assert.True(await StateData.UpdateTreis(block));
                    Globals.LastBlock = block;
                    AppliedBlocks.Add(block);
                }
                await At(SignedAgo(MoveBy(Minter, vault), Minter, 7_200), 7_200);
                var made = S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address, ago: 6_900);
                await At(RekeyTx(vault, made.Proof), 6_840);
                Assert.Equal(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                await GoBackTo(slot);
                Assert.Equal(new[] { TransactionType.VBTC_V2_S3C_VAULT_MOVE }, await PassAndMined(node));
                Assert.Empty(await PassAndMined(node));
                var held = Assert.Single(SignedRequestCarry.Held());
                Assert.True(held.Reported, held.LastRefusal);
                Assert.Contains(BtcVaultKeys.CeremonyBeforeDue, held.LastRefusal);

                await Mine(RekeyTx(vault, S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address).Proof));
                Assert.Equal(new[] { TransactionType.VBTC_V2_VAULT_REKEY }, await PassAndMined(node));
                Assert.Contains(BtcAttestStore.ScriptRowsForVault(vault), k => k.KeyUID == made.KeyUid && k.SiblingOfScriptHex != null);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.RekeyDueTimeHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight, Globals.RekeyCeremonyTimeHeight) = prior; }
        }
    }
}
