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
        /// <summary>Mined on the new chain, and its block kept as the node keeps it.</summary>
        private async Task MineAndKeep(VfxTx tx)
        {
            await Mine(tx);
            BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
        }

        /// <summary>One pass; what it puts back is mined, one block each.</summary>
        private async Task<TransactionType[]> PassAndMined(SendingAs node)
        {
            await node.Pass();
            var put = TransactionData.GetPool().FindAll().ToList();
            foreach (var tx in put) await MineAndKeep(tx);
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
                await MineAndKeep(ToTheOtherPool(vault));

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
                await Mine(SignedAgo(MoveBy(Minter, vault), Minter, 60));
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
                    v => new[] { SignedAgo(MoveBy(Minter, v), Minter, 4_000), SignedAgo(ToTheOtherPool(v), Minter, 1_800) }, _otherPool);
                await node.Pass();
                var later = Assert.Single(TransactionData.GetPool().FindAll());
                CreatorsWallet();
                Globals.ValidatorAddress = "";
                await node.Pass();
                Assert.Equal(later.Hash, Assert.Single(TransactionData.GetPool().FindAll()).Hash);
                await MineAndKeep(later);
                TransactionData.GetPool().DeleteAll();
                Globals.ValidatorAddress = Signers[0].Address;
                Assert.Equal(new[] { TransactionType.VBTC_V2_VAULT_REKEY }, await PassAndMined(node));
                Assert.Equal(key, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        private VfxTx ATransferOfTheOwners()
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Signers[1].Address, Amount = 1.0M, Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(Minter.Address), TransactionType = TransactionType.TX,
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            return SignedAgo(tx, Minter, 0);
        }

        private string SetOfTheMove(string vault) => BtcAttestStore.ScriptRowForVault(vault)!.MoveTo is not { } to ? "none"
            : to.SequenceEqual(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal)) ? "first" : "other";

        /// <summary>
        /// What the owner sent besides its moves says nothing of their order. The rewind took a transfer of the owner's with the move, so the
        /// move's nonce is still ahead of the owner's after it has named another set: that one was named since, and stays.
        /// </summary>
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task ASetNamedSinceTheRewind_Stays_WhateverElseTheRewindTook(bool nonces, bool hoursOld)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                if (hoursOld) CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                var slot = await SnapshotAtTheTip();
                await Apply(Tip + 1, ATransferOfTheOwners());
                await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, hoursOld ? 7_200 : 60));
                await GoBackTo(slot);
                await MineAndKeep(ToTheOtherPool(vault));
                Assert.Empty(await PassAndMined(node));
                Assert.Equal("other", SetOfTheMove(vault));
                Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>The move replaced one that is still there. Another transaction of the owner's, mined since the rewind, does not keep it out.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMoveThatReplacedAnother_GoesBack_AfterAnotherTransactionOfItsOwner(bool nonces)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = "";
                var key = await MovedAndRemoved(wallet: true, v => { vault = v; return new[] { MoveBy(Minter, v) }; }, v => new[] { ToTheOtherPool(v) }, _otherPool);
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                await MineAndKeep(ATransferOfTheOwners());
                Assert.Equal(new[] { TransactionType.VBTC_V2_S3C_VAULT_MOVE }, await PassAndMined(node));
                Assert.Equal(new[] { TransactionType.VBTC_V2_VAULT_REKEY }, await PassAndMined(node));
                Assert.Equal(key, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>Two moves of one key, both hours old, with transfers of the owner's before them: its wallet makes the last again, and the passes come to rest.</summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(2, false)]
        [InlineData(0, true)]
        [InlineData(2, true)]
        public async Task TwoOldMovesOfOneKey_EndWithTheSetNamedLast(int transfers, bool nonces)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var slot = await SnapshotAtTheTip();
                for (var i = 0; i < transfers; i++) await Apply(Tip + 1, ATransferOfTheOwners());
                await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, 7_200));
                await Apply(Tip + 1, SignedAgo(ToTheOtherPool(vault), Minter, 7_100));
                await GoBackTo(slot);
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                var put = new List<int>();
                for (var i = 0; i < 5; i++) put.Add((await PassAndMined(node)).Length);
                Assert.Equal(new[] { 1, 0, 0, 0, 0 }, put);
                Assert.Equal("other", SetOfTheMove(vault));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>A pass, then blocks made of the mempool as the node makes them, until none is left: the set the move ends with, and how many went in.</summary>
        private async Task<(string Set, int Mined)> PassesAndBlocks(SendingAs node, string vault, int passes)
        {
            var mined = 0;
            for (var i = 0; i < passes; i++)
            {
                await node.Pass();
                foreach (var tx in await TransactionData.ProcessTxPool())
                {
                    await MineAndKeep(tx);
                    TransactionData.GetPool().DeleteManySafe(x => x.Hash == tx.Hash);
                    mined++;
                }
            }
            return (SetOfTheMove(vault), mined);
        }

        private static async Task InThePool(VfxTx tx)
        {
            tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
            TransactionData.GetPool().InsertSafe(tx);
        }

        /// <summary>Another set named since the rewind still waits to be mined, in the mempool or in the block being made: the held move does not go in before or behind it.</summary>
        [Theory]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        public async Task ASetNamedSince_ThatStillWaits_IsNotReplaced(bool wallet, bool nonces, bool beingMined)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                if (wallet) CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                var slot = await SnapshotAtTheTip();
                await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, wallet ? 7_200 : 60));
                await GoBackTo(slot);
                TransactionData.GetPool().DeleteAll();
                await InThePool(ToTheOtherPool(vault));
                if (beingMined)
                {
                    var block = await TransactionData.ProcessTxPool();
                    await node.Pass();
                    foreach (var tx in block)
                    {
                        await MineAndKeep(tx);
                        TransactionData.GetPool().DeleteManySafe(x => x.Hash == tx.Hash);
                    }
                }
                Assert.Equal(("other", beingMined ? 0 : 1), await PassesAndBlocks(node, vault, 3));
                Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// The chain goes back twice, the second time further, before the held move is back. A set named at a height that only the first rewind
        /// had kept was named since.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task ASetNamedSinceADeeperRewind_Stays(bool wallet, bool nonces)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var (vault, _) = await RewoundTwice(wallet, nonces, v => new[] { SignedAgo(MoveBy(Minter, v), Minter, wallet ? 7_200 : 60) });
                await MineAndKeep(ToTheOtherPool(vault));
                Assert.Empty(await PassAndMined(node));
                Assert.Equal("other", SetOfTheMove(vault));
                Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>The same, and the chain gone back to has both of the owner's moves, below the height of the first rewind: neither is made again, and none stays held.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MovesTheOtherChainHas_AreNotMadeAgain_AfterADeeperRewind(bool nonces)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var (vault, moves) = await RewoundTwice(wallet: true, nonces, v => new[] { SignedAgo(MoveBy(Minter, v), Minter, 7_300), SignedAgo(ToTheOtherPool(v), Minter, 7_200) });
                foreach (var move in moves)
                {
                    await Apply(Tip + 1, move);
                    BlockchainData.GetBlocks().InsertSafe(Globals.LastBlock);
                }
                for (var i = 0; i < 3; i++) Assert.Empty(await PassAndMined(node));
                Assert.Equal("other", SetOfTheMove(vault));
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>A vault and its owner's moves, four blocks above a snapshot; a rewind takes the moves, and a second one, before a pass, those four blocks.</summary>
        private async Task<(string Vault, VfxTx[] Moves)> RewoundTwice(bool wallet, bool nonces, Func<string, VfxTx[]> asked)
        {
            var vault = await S3CVaultAndANewPool();
            if (wallet) CreatorsWallet();
            Globals.S3CVaultMoveHeight = Tip + 1;
            if (nonces) Globals.TXHeightRule4 = Tip - 1;
            var slot = await SnapshotAtTheTip();
            for (var i = 0; i < 4; i++) await Apply(Tip + 1);
            var first = Tip;
            var moves = new List<VfxTx>();
            foreach (var move in asked(vault))
            {
                moves.Add(move);
                await Apply(Tip + 1, move);
            }
            await GoBackTo(first, slot);
            Assert.Equal(first, Tip);
            Assert.NotNull(BlockchainData.GetBlockByHeight(first));
            await GoBackTo(slot);
            Assert.Null(BlockchainData.GetBlockByHeight(first));
            return (vault, moves.ToArray());
        }

        /// <summary>The first rewind took a move, the second the one its owner named since at the same nonce. Only one of them can go back as signed: the later one.</summary>
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task TwoMovesTakenByTwoRewinds_EndWithTheSetNamedLast(bool wallet, bool nonces)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                if (wallet) CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                var slot = await SnapshotAtTheTip();
                await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, 300));
                await GoBackTo(slot);
                await Apply(Tip + 1, SignedAgo(ToTheOtherPool(vault), Minter, 100));
                await GoBackTo(slot);
                TransactionData.GetPool().DeleteAll();
                Assert.Equal("other", (await PassesAndBlocks(node, vault, 4)).Set);
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>The owner named another set since, sold the vault, which closes that move, and has it back: the held move does not open one again.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AMoveReplacedSince_IsNotOpenedAgain_AfterASaleAndBack(bool wallet)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                if (wallet) CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var slot = await SnapshotAtTheTip();
                await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, wallet ? 7_200 : 60));
                await GoBackTo(slot);
                await MineAndKeep(ToTheOtherPool(vault));
                BtcVaultKeys.CloseMoveOnChangeOfHands(vault);
                Assert.Empty(await PassAndMined(node));
                Assert.Equal("none", SetOfTheMove(vault));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>The owner named a set and sold the vault, and its buyer named another. The chain has the first move and the sale again: the buyer's move was the last, and goes back.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheBuyersMove_GoesBack_AfterTheSellersMoveAndTheSale(bool sellerNamed)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.MoveClosedOnChangeOfHandsHeight);
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                (Globals.S3CVaultMoveHeight, Globals.MoveClosedOnChangeOfHandsHeight) = (Tip + 1, Tip + 1);
                var slot = await SnapshotAtTheTip();
                var buyer = Signers[1];
                var sale = SignedBy(Minter, buyer.Address, TransactionType.TKNZ_TX, new[] { new { Function = "Transfer()", ContractUID = vault, ToAddress = buyer.Address,
                    Data = SmartContractStateTrei.GetSmartContractState(vault)!.ContractData, MD5List = "NA" } });
                if (sellerNamed) await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, 600));
                await Apply(Tip + 1, sale);
                await Apply(Tip + 1, SignedAgo(MoveBy(buyer, vault, _otherPool.Select(p => p.Address)), buyer, 60));
                Assert.Equal("other", SetOfTheMove(vault));
                await GoBackTo(slot);
                Assert.Equal(Minter.Address, SmartContractStateTrei.GetSmartContractState(vault)!.OwnerAddress);

                Assert.Equal(sellerNamed ? 1 : 0, (await PassAndMined(node)).Length);
                await MineAndKeep(sale);
                Assert.Single(await PassAndMined(node));
                Assert.Equal("other", SetOfTheMove(vault));
                Assert.Empty(await PassAndMined(node));
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.MoveClosedOnChangeOfHandsHeight) = prior; }
        }

        /// <summary>The owner named one set, then another, then the first again. The chain has the first naming back: that does not stand for the third, which the second may still go before.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASetNamedReplacedAndNamedAgain_EndsAsTheSetNamedLast(bool nonces)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                var slot = await SnapshotAtTheTip();
                foreach (var move in new Func<VfxTx>[] { () => SignedAgo(MoveBy(Minter, vault), Minter, 300), () => SignedAgo(ToTheOtherPool(vault), Minter, 200), () => SignedAgo(MoveBy(Minter, vault), Minter, 100) })
                    await Apply(Tip + 1, move());
                await GoBackTo(slot);
                TransactionData.GetPool().DeleteAll();
                Assert.Equal("first", (await PassesAndBlocks(node, vault, 5)).Set);
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A move and the key made for it are removed, and the vault's Bitcoin may be at that key. The set its owner names next waits in the
        /// mempool: the held move goes in all the same, and so the chain takes the key made for it.
        /// </summary>
        [Fact]
        public async Task AMoveWhoseKeyIsHeld_GoesBack_WhileALaterSetWaits()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = (Tip + 1, 1, 1);
                var slot = await SnapshotAtTheTip();
                await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, 60));
                var made = S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address);
                await Mine(RekeyTx(vault, made.Proof));
                await GoBackTo(slot);
                TransactionData.GetPool().DeleteAll();
                await InThePool(ToTheOtherPool(vault));
                Assert.Equal("other", (await PassesAndBlocks(node, vault, 3)).Set);
                Assert.NotEqual(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);      // the later set is not kept waiting for another move
                await MineAndKeep(RekeyTx(vault, S3C(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(_otherPool.Count), Minter.Address).Proof));
                await PassesAndBlocks(node, vault, 2);
                Assert.Contains(BtcAttestStore.ScriptRowsForVault(vault), k => k.KeyUID == made.KeyUid);
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        /// <summary>
        /// Two sets were named for one key and both made one: the last one's is the vault's, the first one's is recorded beside it. One rewind
        /// takes all four, or two rewinds two each. The first one's key does not go in ahead of the second move.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task TwoMovesThatBothMadeAKey_EndWithTheLastOnesKey(bool twoRewinds, bool nonces)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = (Tip + 1, 1, 1);
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                var slot = await SnapshotAtTheTip();
                await Apply(Tip + 1, SignedAgo(MoveBy(Minter, vault), Minter, 300));
                var first = S3C(vault, _pool, FrostDkgAttestation.RekeyThreshold(_pool.Count), Minter.Address);
                if (twoRewinds)
                {
                    await Mine(RekeyTx(vault, first.Proof));
                    await GoBackTo(slot);
                }
                await Apply(Tip + 1, SignedAgo(ToTheOtherPool(vault), Minter, 100));
                var last = S3C(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(_otherPool.Count), Minter.Address);
                await Mine(RekeyTx(vault, last.Proof));
                if (!twoRewinds) await Mine(RekeyTx(vault, first.Proof));
                Assert.Equal(last.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                await GoBackTo(slot);
                TransactionData.GetPool().DeleteAll();
                await PassesAndBlocks(node, vault, 7);
                Assert.Equal(last.KeyUid, BtcAttestStore.ScriptRowForVault(vault)!.KeyUID);
                // Named at one nonce, only one of the two moves goes in once nonces are enforced, and the first one's key waits for its owner.
                Assert.Equal(!(twoRewinds && nonces), BtcAttestStore.ScriptRowsForVault(vault).Any(k => k.KeyUID == first.KeyUid));
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        /// <summary>Two moves signed in one second: the nonce says which was named last.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TwoMovesOfOneSecond_EndWithTheOneOfTheLaterNonce(bool nonces)
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var node = new SendingAs(Signers[0].Address);
            try
            {
                var vault = await S3CVaultAndANewPool();
                CreatorsWallet();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var slot = await SnapshotAtTheTip();
                var second = TimeUtil.GetTime() - 7_200;
                foreach (var ask in new Func<VfxTx>[] { () => MoveBy(Minter, vault), () => ToTheOtherPool(vault) })
                {
                    var move = ask();
                    move.Timestamp = second;
                    await Apply(Tip + 1, SignedAgo(move, Minter, 0));
                }
                await GoBackTo(slot);
                if (nonces) Globals.TXHeightRule4 = Tip - 1;
                var put = new List<int>();
                for (var i = 0; i < 3; i++) put.Add((await PassAndMined(node)).Length);
                Assert.Equal(new[] { 1, 0, 0 }, put);
                Assert.Equal("other", SetOfTheMove(vault));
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
