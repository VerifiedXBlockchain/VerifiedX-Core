using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A raise of a withdrawal's Bitcoin fee that a rewind removes while the withdrawal itself stays: the payment signed at the
    /// raised fee pays less than the transaction the chain still has for the withdrawal, so from TakeoverPayoutBoundHeight it
    /// does not settle it, and the withdrawal was refunded although Bitcoin had paid it. A validator that signed for the
    /// withdrawal holds the raise and puts it back.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private VfxTx Raise(string vault, string requestHash, long feeRate, long ageSeconds = 0, bool release = false)
        {
            var tx = SignedBy(_holder, _holder.Address, TransactionType.VBTC_V2_COIN_PIN,
                new { Function = release ? BtcWithdrawals.ReleaseFunction : BtcWithdrawals.FeeBumpFunction, ContractUID = vault, WithdrawalRequestHash = requestHash, FeeRate = feeRate, Note = Guid.NewGuid().ToString("N") });
            if (ageSeconds == 0) return tx;
            tx.Timestamp -= ageSeconds;
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _holder.Key, _holder.Pub);
            return tx;
        }

        /// <summary>What a node sends while the test runs, at the network's height; everything it changes is put back at the end.</summary>
        private sealed class Resending : IDisposable
        {
            private readonly (Func<bool>, Func<VfxTx, Task>, long, string) _prior = (SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast, Globals.TakeoverPayoutBoundHeight, Globals.ValidatorAddress);
            public readonly List<string> Sent = new();
            public Resending()
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = tx => { Sent.Add(tx.Hash); return Task.CompletedTask; };
                Globals.TakeoverPayoutBoundHeight = 1;
            }
            public void Dispose()
            {
                (SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast, Globals.TakeoverPayoutBoundHeight, Globals.ValidatorAddress) = _prior;
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>A request mined and signed for, a snapshot after it, and its fee raised in a block a restore then removes. The payment is the raised one.</summary>
        private async Task<(string Vault, VfxTx Request, VfxTx Raise, BtcTx Payment)> ARaiseARewindRemoved(long ageSeconds = 0, bool release = false)
        {
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, Assert.Single(Row(request, vault.Uid).Pins).Txid, Array.Empty<string>()));
            var slot = await Snapshot();
            var raise = Raise(vault.Uid, request.Hash, 40, ageSeconds, release);
            var (ok, why) = await TransactionValidatorService.VerifyTX(raise, false, true, false, null, false, Tip + 1, raise.Timestamp + 5);
            Assert.True(ok, why);
            await Apply(Tip + 1, raise);
            BlockchainData.GetBlocks().Insert(AppliedBlocks.Last());
            var raised = Row(request, vault.Uid).Pins.Last();
            Assert.Equal(40, raised.FeeRate);
            var payment = BtcTx.Parse(raised.TxHex, Network.Main);

            await Restore(slot);
            Assert.Equal(10, Assert.Single(Row(request, vault.Uid).Pins).FeeRate);              // the request stays, its raise is gone
            return (vault.Uid, request, raise, payment);
        }

        /// <summary>
        /// The raise is put back in the mempool, mined again, and the payment signed at its fee settles the withdrawal; then it is
        /// no longer held. Left off the chain, that payment did not: the withdrawal was void and refunded, and Bitcoin had paid it.
        /// Through the snapshot restore, ResubmitDueAsync, VerifyTX and UpdateTreis, as the node runs them.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AFeeRaiseARewindRemoves_IsPutBack_AndThePaymentSignedAtItsFee_SettlesTheWithdrawal(bool putBack)
        {
            using var node = new Resending();
            var (vault, request, raise, payment) = await ARaiseARewindRemoved();
            Assert.Equal(raise.Hash, Assert.Single(SignedRequestCarry.Held()).TxHash);
            var before = await Spendable(vault, _holder);

            if (putBack)
            {
                Assert.Equal(new[] { raise.Hash }, await SignedRequestCarry.ResubmitDueAsync());
                Assert.Equal(new[] { raise.Hash }, node.Sent);
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());                      // waiting to be mined: nothing more to do
                var proposed = Assert.Single(await TransactionData.ProcessTxPool());
                Assert.Equal(raise.Hash, proposed.Hash);
                await MineStored(proposed);
                Assert.Equal(40, Row(request, vault).Pins.Last(p => !p.Dead).FeeRate);
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
            }
            await MineAndReport(payment);
            var row = Row(request, vault);
            Assert.Equal(putBack ? VaultWithdrawalState.Settled : VaultWithdrawalState.Void, row.State);
            Assert.Equal(putBack ? before : before + 0.0003M, await Spendable(vault, _holder));
            if (putBack) Assert.Equal(payment.GetHash().ToString(), row.SettledTxid);
        }

        /// <summary>
        /// It is let go too when the withdrawal is paid by another of its transactions, or has one at a higher rate; not while the
        /// only one at that rate gives the withdrawal up. A validator that signed nothing for the withdrawal holds no raise of it.
        /// </summary>
        [Fact]
        public async Task AHeldFeeRaise_IsLetGo_OnceTheWithdrawalNeedsItNoMore()
        {
            using var node = new Resending();
            var (vault, request, raise, _) = await ARaiseARewindRemoved();
            var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
            var held = Assert.Single(SignedRequestCarry.Held());

            var row = Row(request, vault);
            var pin = Assert.Single(row.Pins);
            async Task<bool> LetGoWhen(Action<VaultWithdrawalRow> change)
            {
                var now = Row(request, vault);
                change(now);
                BtcAttestStore.SaveWithdrawal(now);
                TransactionData.GetPool().DeleteAll();
                await SignedRequestCarry.ResubmitDueAsync();
                BtcAttestStore.SaveWithdrawal(row);
                var gone = SignedRequestCarry.Held().Count == 0;
                if (gone) rows.Insert(held);
                return gone;
            }
            VaultPin At(long rate, bool release = false, bool dead = false) => new()
                { Txid = Guid.NewGuid().ToString("N"), TxHex = pin.TxHex, Inputs = pin.Inputs, DestinationSats = 1_000, FeeRate = rate, IsRelease = release, Dead = dead };
            Assert.False(await LetGoWhen(r => { }));
            Assert.False(await LetGoWhen(r => r.Pins.Add(At(39))));
            Assert.False(await LetGoWhen(r => r.Pins.Add(At(50, dead: true))));
            Assert.False(await LetGoWhen(r => r.Pins.Add(At(50, release: true))));
            Assert.False(await LetGoWhen(r => r.State = VaultWithdrawalState.Void));
            Assert.True(await LetGoWhen(r => r.Pins.Add(At(40))));
            Assert.True(await LetGoWhen(r => r.Pins.Add(At(50))));
            Assert.True(await LetGoWhen(r => r.State = VaultWithdrawalState.Settled));
            Assert.True(await LetGoWhen(r => r.State = VaultWithdrawalState.Released));

            rows.DeleteAll();
            int Hold(string of, bool release) => SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { Raise(vault, of, 40, release: release) } } });
            Assert.Equal(0, Hold("a request it did not sign for", false));
            Assert.Equal(1, Hold(request.Hash, true));
            // The wallet that sent it holds a raise, and no release: its user may have chosen otherwise since.
            HoldersWallet();
            Assert.Equal(0, Hold("a request it did not sign for", true));
            Assert.Equal(1, Hold("a request it did not sign for", false));
        }

        /// <summary>
        /// A release is taken for the withdrawal's own only as the transaction it is. With another at a higher rate on the new chain the
        /// signed one cannot go in, and when it confirms the withdrawal is refunded in full, its Bitcoin fee left to the vault: it
        /// stays held, and the operator is told.
        /// </summary>
        [Fact]
        public async Task AHeldRelease_IsNotLetGo_ForAnotherAtAHigherRate()
        {
            using var node = new Resending();
            var (vault, request, _, released) = await ARaiseARewindRemoved(ageSeconds: 2 * 3_600, release: true);
            await MineStored(Raise(vault, request.Hash, 60, release: true));
            Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
            Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);

            await MineAndReport(released);
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault).State);
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Single(SignedRequestCarry.Held());
        }

        /// <summary>
        /// The same release at the same rate is another Bitcoin transaction when the withdrawal has other coins on the new chain: the
        /// signed one is still held then. Where the chain fixes the very transaction again, it is let go. Where the state could not
        /// say which one it was, the same rate does not answer for it: it is held until the withdrawal is released.
        /// </summary>
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task AHeldRelease_MinedAgain_IsLetGo_OnlyWhenItIsTheSameBitcoinTransaction(bool otherCoins, bool known)
        {
            using var node = new Resending();
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            var slot = await Snapshot();
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, Assert.Single(Row(request, vault.Uid).Pins).Txid, Array.Empty<string>()));
            var release = await MineStored(Raise(vault.Uid, request.Hash, 40, release: true));
            var (signed, signedHex) = (Row(request, vault.Uid).Pins.Single(p => p.IsRelease).Txid, Row(request, vault.Uid).Pins.Single(p => p.IsRelease).TxHex);
            await Restore(slot);
            SignedRequestCarry.Carried Held() => SignedRequestCarry.Held().Single(h => h.TxHash == release.Hash);
            Assert.Equal(new[] { signed }, Held().ReleaseTxids);
            if (!known)
            {
                var unread = Held();
                unread.ReleaseTxids.Clear();
                DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName).Update(unread);
            }

            if (otherCoins) await MineAndReport(Pay(vault.Script, 60_000));
            await MineStored(request);
            Assert.Contains(release.Hash, await SignedRequestCarry.ResubmitDueAsync());
            await MineStored(release);
            TransactionData.GetPool().DeleteAll();
            Assert.Equal(!otherCoins, Row(request, vault.Uid).Pins.Single(p => p.IsRelease).Txid == signed);
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Equal(otherCoins || !known, SignedRequestCarry.Held().Any(h => h.TxHash == release.Hash));
            if (!known)
            {
                await MineAndReport(BtcTx.Parse(signedHex, Network.Main));
                Assert.Equal(VaultWithdrawalState.Released, Row(request, vault.Uid).State);
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.DoesNotContain(SignedRequestCarry.Held(), h => h.TxHash == release.Hash);
            }

            // Removed a second time, both transactions made for it are kept in mind.
            if (!otherCoins) return;
            SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { release } } });
            Assert.Equal(new[] { signed, Row(request, vault.Uid).Pins.Single(p => p.IsRelease).Txid }, Held().ReleaseTxids);
        }

        private void HoldersWallet() =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = _holder.Address, PublicKey = _holder.Pub, PrivateKey = "0" + _holder.Key.secret.ToString("x"), Balance = 100M });

        /// <summary>
        /// The request and its raise are both removed, and both too old for a block. The request goes in again, as a key holder
        /// may still mine it; the raise then too where its requester's wallet is, which makes it again, and the payment signed at it
        /// settles the withdrawal. Elsewhere the operator is told, and the request is not kept off the chain for it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARequestAndItsRaise_BothTooOldForABlock_ComeBack_WhereTheRequestersWalletIs(bool wallet)
        {
            using var node = new Resending();
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.VreeActivationHeight);
            try
            {
                (Globals.OrphanedPaymentBookingHeight, Globals.VreeActivationHeight) = (1, 1);
                async Task MineAt(VfxTx tx, long time, string? by = null)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, Tip + 1, time, by);
                    Assert.True(ok, why);
                    await Apply(Tip + 1, tx);
                    BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                    TransactionData.GetPool().DeleteAll();
                }
                var vault = await StoredChainWithAVaultTheValidatorsHold();
                if (wallet) HoldersWallet();
                var slot = await Snapshot();
                var request = RequestTx(vault.Uid, 0.0003M, ageSeconds: Globals.MaxTxAgeSeconds + 1_200);
                await MineAt(request, request.Timestamp + 5);
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, Assert.Single(Row(request, vault.Uid).Pins).Txid, Array.Empty<string>()));
                var raise = Raise(vault.Uid, request.Hash, 40, Globals.MaxTxAgeSeconds + 600);
                await MineAt(raise, raise.Timestamp + 5);
                var payment = BtcTx.Parse(Row(request, vault.Uid).Pins.Last().TxHex, Network.Main);
                await Restore(slot);
                Assert.Equal(2, SignedRequestCarry.Held().Count);

                Assert.Equal(new[] { request.Hash }, await SignedRequestCarry.ResubmitDueAsync());
                await MineAt(request, TimeUtil.GetTime(), Signers[0].Address);
                var put = await SignedRequestCarry.ResubmitDueAsync();
                if (!wallet)
                {
                    Assert.Empty(put);
                    Assert.True(Assert.Single(SignedRequestCarry.Held()).Reported);
                    return;
                }
                var made = TransactionData.GetPool().FindOne(x => x.Hash == Assert.Single(put))!;
                Assert.Equal(raise.Data, made.Data);
                await MineAt(made, TimeUtil.GetTime());
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
                await MineAndReport(payment);
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
            }
            finally { (Globals.OrphanedPaymentBookingHeight, Globals.VreeActivationHeight) = prior; }
        }

        /// <summary>
        /// Past the age a block takes, a raise cannot go in as it is: it stays held, the operator is told at once, not after days,
        /// and once. Raised again by its requester to that rate, it is let go.
        /// </summary>
        [Fact]
        public async Task AFeeRaiseTooOldForABlock_StaysHeld_AndTheOperatorIsToldOnce()
        {
            using var node = new Resending();
            var (vault, request, raise, payment) = await ARaiseARewindRemoved(ageSeconds: Globals.MaxTxAgeSeconds + 60);
            for (var pass = 1; pass <= 2; pass++)
            {
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                var held = Assert.Single(SignedRequestCarry.Held());
                Assert.True(held.Reported, held.LastRefusal);
                Assert.Equal(pass, held.Attempts);
            }
            Assert.Empty(node.Sent);

            await MineStored(Raise(vault, request.Hash, 40));
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Empty(SignedRequestCarry.Held());

            // Of a request that is not on the chain nothing is told: the request itself is held and reported.
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, "a request not here", new string('b', 64), Array.Empty<string>()));
            Assert.Equal(1, SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { Raise(vault, "a request not here", 40, Globals.MaxTxAgeSeconds + 60) } } }));
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.False(Assert.Single(SignedRequestCarry.Held()).Reported);
            await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault).State);
        }

        /// <summary>
        /// The requester's own wallet, on a node that does not validate, makes its raise again when it is too old for a block as
        /// it was signed: the same rate for the same withdrawal, and the payment signed at it settles the withdrawal.
        /// </summary>
        [Fact]
        public async Task AFeeRaiseTooOldForABlock_IsMadeAgain_ByTheWalletThatSentIt()
        {
            using var node = new Resending();
            Globals.ValidatorAddress = "";
            HoldersWallet();
            var (vault, request, raise, payment) = await ARaiseARewindRemoved(ageSeconds: 2 * 3_600);
            await SignedRequestCarry.OwnPassAsync();
            await SignedRequestCarry.OwnPassAsync();                                            // it waits: not made twice
            var made = Assert.Single(await TransactionData.ProcessTxPool());
            Assert.NotEqual(raise.Hash, made.Hash);
            Assert.Equal(raise.Data, made.Data);
            await MineStored(made);
            TransactionData.GetPool().DeleteAll();
            await SignedRequestCarry.OwnPassAsync();
            Assert.Empty(SignedRequestCarry.Held());
            await MineAndReport(payment);
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault).State);
        }
    }
}
