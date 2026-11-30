using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The reference a vault's signers are given for its part of an exit keeps the first 16 characters of the burn's id,
    /// and two burns can share them. The signers used to refuse every exit whose reference named more than one: the
    /// second burn's part stayed fixed on its coins with nothing able to sign it, whether the first exit was still open
    /// or long paid. The exit meant is now the one state fixed the transaction on, and a record of having signed for one
    /// of them does not stand against the other. Through FrostSigningAuthorization.Authorize, the Round 2 check, the
    /// record check every signing start passes, and the signer loop.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>Two burn ids with the same first 16 characters.</summary>
        private static (string First, string Second) BurnsSharingAPrefix()
        {
            var first = NewBurn();
            return (first, first[..16] + NewBurn()[16..]);
        }

        [Fact]
        public async Task TwoOpenExitsWhoseBurnsShareAPrefix_AreEachSignedOnTheTransactionFixedForThem()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 1_000_000);
            await Deposit(vault.Script, 1_000_000);
            var (burnA, burnB) = BurnsSharingAPrefix();
            var lockA = await Lock(vault.Uid, 0.004M);
            var lockB = await Lock(vault.Uid, 0.004M);
            await Mine(Exit(burnA, BtcDest, (lockA, vault.Uid, 0.004M)));
            await Mine(Exit(burnB, BtcDest, (lockB, vault.Uid, 0.004M)));
            var pinA = Assert.Single(Part(burnA, vault.Uid).Pins);
            var pinB = Assert.Single(Part(burnB, vault.Uid).Pins);
            var reference = BtcWithdrawals.ExitSigningReference(burnA, vault.Uid);
            Assert.Equal(reference, BtcWithdrawals.ExitSigningReference(burnB, vault.Uid)); // one reference, two payments

            foreach (var (burn, pin) in new[] { (burnA, pinA), (burnB, pinB) })
            {
                var (exit, _, why) = FrostSigningAuthorization.ResolveBtcExitForContract(reference, vault.Uid, pin.Txid);
                Assert.True(exit != null, why);
                Assert.Equal(burn, exit!.BaseBurnTxHash);
                var (signs, signWhy) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, BtcTx.Parse(pin.TxHex, Network.Main), Signers[2].Address));
                Assert.True(signs, signWhy);
                Assert.Null(FrostSigningAuthorization.BridgeExitNoLongerSignable(reference, vault.Uid, pin.Txid));
                Assert.Equal(new[] { pin.Txid }, BtcWithdrawals.TxidsFixedFor(vault.Uid, reference, pin.Txid));
            }
            // With no transaction named, the reference still names two open exits, and nothing is signed for either.
            Assert.Contains("Ambiguous", FrostSigningAuthorization.ResolveBtcExitForContract(reference, vault.Uid).Reason);

            // Having signed for one does not stand against the other, whichever came first.
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, reference, pinA.Txid, pinA.Inputs));
            var second = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, reference, pinB.Txid, pinB.Inputs);
            Assert.True(second.Ok, second.Reason);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, reference, pinB.Txid, pinB.Inputs));
            var first = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, reference, pinA.Txid, pinA.Inputs);
            Assert.True(first.Ok, first.Reason);

            // A transaction signed under the reference that state holds for neither exit still stands against both.
            const string signedElsewhere = "ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11ee11";
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, reference, signedElsewhere, new[] { "dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22dd22:0" }));
            foreach (var pin in new[] { pinA, pinB })
            {
                var (ok, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, reference, pin.Txid, pin.Inputs);
                Assert.False(ok);
                Assert.Contains(signedElsewhere, why);
            }

            // The signer loop leads both parts.
            var led = new List<string>();
            BtcWithdrawalSigner.SignAndBroadcast = (row, p) => { led.Add(p.Txid); return Task.FromResult((true, p.Txid)); };
            BtcWithdrawalSigner.KnownOnBitcoin = _ => Task.FromResult<bool?>(false);
            await BtcWithdrawalSigner.TickAsync(Signers[1].Address, System.Math.Max(pinA.PinnedAtVfxHeight, pinB.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks);
            Assert.Equal(new[] { pinA.Txid, pinB.Txid }.OrderBy(t => t), led.OrderBy(t => t));
        }

        /// <summary>The cheaper case: the first exit was paid long ago, and a later burn is made to share its prefix.</summary>
        [Fact]
        public async Task AnExitWhoseBurnSharesAPrefixWithAPaidOne_IsSigned()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 1_000_000);
            await Deposit(vault.Script, 1_000_000);
            var (burnA, burnB) = BurnsSharingAPrefix();
            var lockA = await Lock(vault.Uid, 0.004M);
            var lockB = await Lock(vault.Uid, 0.004M);

            await Mine(Exit(burnA, BtcDest, (lockA, vault.Uid, 0.004M)));
            var pinA = Assert.Single(Part(burnA, vault.Uid).Pins);
            var reference = BtcWithdrawals.ExitSigningReference(burnA, vault.Uid);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, reference, pinA.Txid, pinA.Inputs));
            await SignAndConfirm(pinA);
            Assert.True(Record(burnA).IsComplete);

            await Mine(Exit(burnB, BtcDest, (lockB, vault.Uid, 0.004M)));
            var pinB = Assert.Single(Part(burnB, vault.Uid).Pins);
            Assert.Equal(reference, BtcWithdrawals.ExitSigningReference(burnB, vault.Uid));

            var (signs, signWhy) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, BtcTx.Parse(pinB.TxHex, Network.Main), Signers[2].Address));
            Assert.True(signs, signWhy);
            Assert.Null(FrostSigningAuthorization.BridgeExitNoLongerSignable(reference, vault.Uid, pinB.Txid));
            // The paid exit's transaction, signed and confirmed, is its own: the open exit's is signed.
            var prior = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, reference, pinB.Txid, pinB.Inputs);
            Assert.True(prior.Ok, prior.Reason);
            // The paid exit stays paid: its transaction is not signed again.
            (signs, signWhy) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, reference, BtcTx.Parse(pinA.TxHex, Network.Main), Signers[2].Address));
            Assert.False(signs);
            Assert.Contains("already completed", signWhy);

            var led = new List<string>();
            BtcWithdrawalSigner.SignAndBroadcast = (row, p) => { led.Add(p.Txid); return Task.FromResult((true, p.Txid)); };
            BtcWithdrawalSigner.KnownOnBitcoin = _ => Task.FromResult<bool?>(false);
            await BtcWithdrawalSigner.TickAsync(Signers[1].Address, pinB.PinnedAtVfxHeight + 4 * BtcWithdrawalSigner.TurnBlocks);
            Assert.Equal(new[] { pinB.Txid }, led);
        }
    }
}
