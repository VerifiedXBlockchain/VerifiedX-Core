using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CanonicalReadsHeight two reads of vBTC Data take one spelling of what they read. A payment booking's Request is
    /// the one text of the request it reads as: anyone could copy a pending booking with its request re-ordered, re-spaced
    /// or padded under another hash, the copy booked the payment, and the original was refused. And a vBTC amount or fee
    /// rate is a JSON number (a whole one for sats and fee rates): written as text it was converted with thousands
    /// separators, a sign and spaces ("5,5" read as 55). Through VerifyTX at the block's height and at admission, with a
    /// real vault, request and booking; below the height everything is taken as before.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private static JObject WithSignature(JObject request, string signature)
        {
            var copy = (JObject)request.DeepClone();
            copy["Signature"] = signature;
            return copy;
        }

        /// <summary>The other form of a signature: (r, n - s), in its one spelling, with the same key half.</summary>
        private static string Twin(string signature)
        {
            var halves = signature.Split('.');
            var sig = VerifiedXCore.EllipticCurve.Signature.fromBase64(halves[0]);
            return new VerifiedXCore.EllipticCurve.Signature(sig.r, VerifiedXCore.EllipticCurve.Curves.secp256k1.N - sig.s).toBase64() + "." + halves[1];
        }

        [Fact]
        public async Task FromTheHeight_ABookingsRequestIsTheOneTextOfWhatItReads_AndBelowItEveryTextThatReadsIsTaken()
        {
            var priors = (Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight);
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(Transfer(vault, 0.0002M));
                await Mine(Transfer(vault, 0.0002M));                                   // the requester holds what it asks for again
                var vouched = Vouch(vault, txid, request.Hash, Signers.Take(3));

                // As the node holds the request to book it: read back from its own JSON, with this node's records of it.
                request.Id = LiteDB.ObjectId.NewObjectId();
                request.Height = 77;
                request.TransactionStatus = TransactionStatus.Success;
                request.TransactionRating = TransactionRating.A;
                var held = JsonConvert.DeserializeObject<VfxTx>(JsonConvert.SerializeObject(request))!;
                var honest = BtcPaymentBooking.Create(held, vault, txid, vouched);
                Assert.Equal(BtcPaymentBooking.RequestText(request), BtcPaymentBooking.TryParse(honest.Data, out var parsed, out _) ? parsed!.Request : null);

                VfxTx Carrying(string requestText) => BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED,
                    new BtcPaymentBooking { ContractUID = vault, Txid = txid, Request = requestText, Attestations = vouched }.ToCanonicalJson());
                var text = JObject.Parse(BtcPaymentBooking.RequestText(request));
                var copies = new[]
                {
                    ("indented and padded", text.ToString(Formatting.Indented) + new string(' ', 50_000)),
                    ("re-ordered", new JObject(text.Properties().Reverse()).ToString(Formatting.None)),
                    ("with the node's own records of it", JsonConvert.SerializeObject(request)),
                    ("with its signature in the other form of s", JsonConvert.SerializeObject(WithSignature(text, Twin(request.Signature)))),
                };
                foreach (var (name, requestText) in copies)
                {
                    var copy = Carrying(requestText);
                    Assert.NotEqual(honest.Hash, copy.Hash);

                    Globals.CanonicalReadsHeight = Tip + 2;                               // below the height: taken, as before
                    var (below, whyBelow) = await Verify(copy, Tip + 1);
                    Assert.True(below, $"{name}: {whyBelow}");

                    Globals.CanonicalReadsHeight = Tip + 1;                               // from it: refused, in a block and at admission
                    var (from, whyFrom) = await Verify(copy, Tip + 1);
                    Assert.False(from, name);
                    Assert.Contains("the booked request is not in its canonical form", whyFrom);
                    Assert.Contains("the booked request is not in its canonical form", (await TransactionValidatorService.VerifyTX(copy)).Item2);
                }

                // The booking the node makes is taken from the height, and books the payment against its requester.
                Globals.CanonicalReadsHeight = Tip + 1;
                await Mine(honest);
                var row = Row(request, vault);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(txid, row.SettledTxid);
            }
            finally { (Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight) = priors; }
        }

        [Fact]
        public async Task FromTheHeight_AWithdrawalsAmountAndFeeRateAreJsonNumbers_AndBelowItTextIsReadAsBefore()
        {
            var prior = Globals.CanonicalReadsHeight;
            try
            {
                var vault = await StoredChainWithAFundedVault();
                VfxTx Request(object amount, object feeRate) => SignedBy(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, new Dictionary<string, object>
                {
                    ["Function"] = "VBTCWithdrawalRequest()", ["ContractUID"] = vault.Uid, ["BTCAddress"] = BtcDest,
                    ["Amount"] = amount, ["FeeRate"] = feeRate, ["UniqueId"] = Guid.NewGuid().ToString("N"),
                });

                foreach (var (amount, feeRate) in new (object, object)[] { ("0.0003", 10), (" 0.0003", 10), ("+0.0003", 10), (0.0003M, "10"), (0.0003M, 10.0M), (0.0003M, 1e1) })
                {
                    var tx = Request(amount, feeRate);
                    var name = JObject.Parse(tx.Data!).ToString(Formatting.None);

                    Globals.CanonicalReadsHeight = Tip + 2;                               // below the height: read as 0.0003 at 10, as before
                    var (below, whyBelow) = await Verify(tx, Tip + 1);
                    Assert.True(below, $"{name}: {whyBelow}");

                    Globals.CanonicalReadsHeight = Tip + 1;                               // from it: refused, in a block and at admission
                    var (from, whyFrom) = await Verify(tx, Tip + 1);
                    Assert.False(from, name);
                    Assert.Equal(LedgerIntegrityRules.AmountNotANumberReason, whyFrom);
                    Assert.Equal(LedgerIntegrityRules.AmountNotANumberReason, (await TransactionValidatorService.VerifyTX(tx)).Item2);
                }

                // A decimal comma, read as a thousands separator below the height ("0,0003" is 3), is refused from it too.
                Globals.CanonicalReadsHeight = Tip + 1;
                Assert.Equal(LedgerIntegrityRules.AmountNotANumberReason, (await Verify(Request("0,0003", 10), Tip + 1)).Why);

                // Numbers are taken from the height, an amount with or without a fraction.
                var (ok, why) = await Verify(Request(0.0003M, 10), Tip + 1);
                Assert.True(ok, why);
                await Mine(Request(0.0002M, 10));
            }
            finally { Globals.CanonicalReadsHeight = prior; }
        }

        [Fact]
        public async Task FromTheHeight_ABridgeLocksAndExitsSatsAreWholeJsonNumbers_AndBelowItTheyAreReadAsBefore()
        {
            var prior = Globals.CanonicalReadsHeight;
            try
            {
                var vault = await StoredChainWithAFundedVault(1_000_000);
                VfxTx LockTx(object amountSats) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK, new Dictionary<string, object>
                {
                    ["Function"] = "VBTCBridgeLock()", ["ContractUID"] = vault.Uid, ["LockId"] = Guid.NewGuid().ToString("N"),
                    ["Amount"] = 0.004M, ["AmountSats"] = amountSats, ["EvmDestination"] = "0x" + new string('a', 40),
                });
                foreach (var sats in new object[] { 400_000.0M, "400000", " 400000" })
                {
                    var tx = LockTx(sats);
                    Globals.CanonicalReadsHeight = Tip + 2;
                    var (below, whyBelow) = await Verify(tx, Tip + 1);
                    Assert.True(below, $"{sats}: {whyBelow}");
                    Globals.CanonicalReadsHeight = Tip + 1;
                    Assert.Equal(LedgerIntegrityRules.AmountNotANumberReason, (await Verify(tx, Tip + 1)).Why);
                }

                // A whole number is taken from the height; the exit the casters write for it too, and one with its sats as text is not.
                Globals.CanonicalReadsHeight = Tip + 1;
                var lockId = Guid.NewGuid().ToString("N");
                await MineStored(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = 0.004M, AmountSats = 400_000L, EvmDestination = "0x" + new string('a', 40) }));
                var burn = NewBurn();
                var exitData = JObject.Parse(Exit(burn, lockId, vault.Uid, 0.004M).Data!);
                exitData["AmountSats"] = "400000";
                var textExit = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, exitData, free: true);
                Assert.Equal(LedgerIntegrityRules.AmountNotANumberReason, (await Verify(textExit, Tip + 1)).Why);
                var allocationData = JObject.Parse(Exit(burn, lockId, vault.Uid, 0.004M).Data!);
                allocationData["Allocations"]![0]!["UnlockAmount"] = "0.004";
                var textAllocation = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, allocationData, free: true);
                Assert.Equal(LedgerIntegrityRules.AmountNotANumberReason, (await Verify(textAllocation, Tip + 1)).Why);
                Globals.CanonicalReadsHeight = Tip + 2;
                var (textBelow, whyTextBelow) = await Verify(textExit, Tip + 1);
                Assert.True(textBelow, whyTextBelow);
                Globals.CanonicalReadsHeight = Tip + 1;
                await MineStored(Exit(burn, lockId, vault.Uid, 0.004M));
                Assert.Equal(VaultWithdrawalState.Pinned, Part(burn, vault.Uid).State);
            }
            finally { Globals.CanonicalReadsHeight = prior; }
        }
    }
}
