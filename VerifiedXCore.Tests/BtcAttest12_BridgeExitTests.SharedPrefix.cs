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
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            await BtcWithdrawalSigner.TickAsync(Signers[1].Address, System.Math.Max(pinA.PinnedAtVfxHeight, pinB.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks);
            Assert.Equal(new[] { pinA.Txid, pinB.Txid }.OrderBy(t => t), led.OrderBy(t => t));
        }

        /// <summary>
        /// A record written before exact spellings may be the only trace of two transactions (one signed under another
        /// spelling was recorded over). It stands against every payment its reference could name until its operator
        /// releases it, also when the transaction it names is one state holds for the other exit.
        /// </summary>
        [Fact]
        public async Task ARecordFromBeforeExactSpellings_StandsAgainstBothExits_UntilItsOperatorReleasesIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 1_000_000);
            await Deposit(vault.Script, 1_000_000);
            var (burnA, burnB) = BurnsSharingAPrefix();
            await Mine(Exit(burnA, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            await Mine(Exit(burnB, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pinA = Assert.Single(Part(burnA, vault.Uid).Pins);
            var pinB = Assert.Single(Part(burnB, vault.Uid).Pins);
            var reference = BtcWithdrawals.ExitSigningReference(burnA, vault.Uid);

            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, reference, pinA.Txid, pinA.Inputs));
            var records = VerifiedXCore.Data.DbContext.DB_vBTC.GetCollection<FrostSignedWithdrawalEvidence>(FrostSignedWithdrawalEvidence.CollectionName);
            var old = records.FindOne(r => r.BtcTxId == pinA.Txid);
            old.FirstSignedAt = 0;                                                        // as a record from before exact spellings
            Assert.True(records.Update(old));

            var (ok, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, reference, pinB.Txid, pinB.Inputs);
            Assert.False(ok, "a record that still needs its operator's release was passed over");
            Assert.Contains("before exact spellings", why);

            Assert.Equal(1, FrostSignedWithdrawalEvidence.ReleaseByOperator(vault.Uid, reference));
            (ok, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, reference, pinB.Txid, pinB.Inputs);
            Assert.True(ok, why);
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
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            await BtcWithdrawalSigner.TickAsync(Signers[1].Address, pinB.PinnedAtVfxHeight + 4 * BtcWithdrawalSigner.TurnBlocks);
            Assert.Equal(new[] { pinB.Txid }, led);
        }

        /// <summary>
        /// From Globals.BridgeExitFullReferenceHeight an exit's reference carries its whole burn id, so no two exits share
        /// one in any store keyed by it. An exit made before keeps its short reference, and a later burn made to share its
        /// prefix is another payment under another reference: each is signed, and neither's record stands against the other.
        /// </summary>
        [Fact]
        public async Task FromTheSwitchHeight_AnExitIsNamedByItsWholeBurn_AndAnEarlierExitKeepsItsReference()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 1_000_000);
            await Deposit(vault.Script, 1_000_000);
            var (burnA, burnB) = BurnsSharingAPrefix();
            var lockA = await Lock(vault.Uid, 0.004M);
            var lockB = await Lock(vault.Uid, 0.004M);

            await Mine(Exit(burnA, BtcDest, (lockA, vault.Uid, 0.004M)));
            Globals.BridgeExitFullReferenceHeight = Tip + 1;
            await Mine(Exit(burnB, BtcDest, (lockB, vault.Uid, 0.004M)));
            var pinA = Assert.Single(Part(burnA, vault.Uid).Pins);
            var pinB = Assert.Single(Part(burnB, vault.Uid).Pins);
            var txA = BtcTx.Parse(pinA.TxHex, Network.Main);
            var txB = BtcTx.Parse(pinB.TxHex, Network.Main);

            var referenceA = BtcWithdrawals.ExitSigningReference(Record(burnA), vault.Uid);
            var referenceB = BtcWithdrawals.ExitSigningReference(Record(burnB), vault.Uid);
            Assert.Equal($"btcexit_{burnA[..16]}_{vault.Uid[..8]}", referenceA);   // made before: as it has always been named
            Assert.Equal($"btcexit_{burnB}_{vault.Uid[..8]}", referenceB);         // made from the height: the whole burn

            // Each reference names its own exit with no transaction to tell them apart by.
            Assert.Equal(burnA, FrostSigningAuthorization.ResolveBtcExitForContract(referenceA, vault.Uid).Exit?.BaseBurnTxHash);
            Assert.Equal(burnB, FrostSigningAuthorization.ResolveBtcExitForContract(referenceB, vault.Uid).Exit?.BaseBurnTxHash);

            var (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, referenceA, txA, Signers[2].Address));
            Assert.True(signs, why);
            (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, referenceB, txB, Signers[2].Address));
            Assert.True(signs, why);
            // The later exit is not signed under the short reference, nor the earlier one under its whole burn.
            (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, referenceA, txB, Signers[2].Address));
            Assert.False(signs, "an exit made from the height was signed under the short reference");
            (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, $"btcexit_{burnB[..16]}_{vault.Uid[..8]}", txB, Signers[2].Address));
            Assert.False(signs);
            (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, $"btcexit_{burnA}_{vault.Uid[..8]}", txA, Signers[2].Address));
            Assert.False(signs);
            Assert.Equal(FrostSigningAuthorization.NonCanonicalReference, why);

            // The two references read as spellings of one burn's prefix, so each exit's record is found under the other's
            // reference; it is told apart by the transaction state holds for it.
            Assert.True(FrostSignedWithdrawalEvidence.SamePayment(referenceA, referenceB));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, referenceA, pinA.Txid, pinA.Inputs));
            var later = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, referenceB, pinB.Txid, pinB.Inputs);
            Assert.True(later.Ok, later.Reason);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, referenceB, pinB.Txid, pinB.Inputs));
            var earlier = await FrostStartup.CheckPriorSignedTransactionAsync(vault.Uid, referenceA, pinA.Txid, pinA.Inputs);
            Assert.True(earlier.Ok, earlier.Reason);

            var led = new List<string>();
            BtcWithdrawalSigner.SignAndBroadcast = (row, p) => { led.Add(p.Txid); return Task.FromResult((true, p.Txid)); };
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            await BtcWithdrawalSigner.TickAsync(Signers[1].Address, System.Math.Max(pinA.PinnedAtVfxHeight, pinB.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks);
            Assert.Equal(new[] { pinA.Txid, pinB.Txid }.OrderBy(t => t), led.OrderBy(t => t));
        }

        /// <summary>Every kind of payment a vault's signers are asked for, made from the height: no two share a reference.</summary>
        [Fact]
        public async Task FromTheSwitchHeight_NoTwoPaymentsOfAVaultShareAReference()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            foreach (var _ in Enumerable.Range(0, 4)) await Deposit(vault.Script, 1_000_000);
            Globals.BridgeExitFullReferenceHeight = Tip + 1;

            var (burnA, burnB) = BurnsSharingAPrefix();
            var baseTx = burnA[..16] + NewBurn()[16..];                                   // two burns of one Base transaction, same prefix again
            var burns = new[] { burnA, burnB, $"{baseTx}:0", $"{baseTx}:1" };
            foreach (var burn in burns)
                await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.002M), vault.Uid, 0.002M)));
            var withdrawal = await Mine(Request(vault.Uid, 0.0003M));

            var references = burns.Select(b => BtcWithdrawals.ExitSigningReference(Record(b), vault.Uid)).Append(withdrawal.Hash).ToList();
            Assert.Equal(references.Count, references.Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
            // And each names its own exit, whatever the others are.
            foreach (var burn in burns)
            {
                var (exit, _, reason) = FrostSigningAuthorization.ResolveBtcExitForContract(BtcWithdrawals.ExitSigningReference(Record(burn), vault.Uid), vault.Uid);
                Assert.True(exit != null, reason);
                Assert.Equal(burn, exit!.BaseBurnTxHash);
                var pin = Assert.Single(Part(burn, vault.Uid).Pins);
                var (signs, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, BtcWithdrawals.ExitSigningReference(Record(burn), vault.Uid), BtcTx.Parse(pin.TxHex, Network.Main), Signers[2].Address));
                Assert.True(signs, why);
            }
            // Two references of one transaction's burns are not read as one payment's (their positions differ).
            Assert.False(FrostSignedWithdrawalEvidence.SamePayment(references[2], references[3]));
        }
    }
}
