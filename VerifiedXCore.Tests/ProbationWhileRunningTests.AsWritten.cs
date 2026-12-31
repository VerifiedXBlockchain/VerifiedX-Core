using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;
using TransactionType = VerifiedXCore.Models.TransactionType;

namespace VerifiedXCore.Tests
{
    public partial class ProbationWhileRunningTests
    {
        /// <summary>The same value with as many places as a decimal has room for.</summary>
        private static decimal WithMorePlaces(decimal value) => value == 0M ? new decimal(0, 0, 0, false, 28) : value * 1.0000000000000000000000000000M;

        /// <summary>A transaction of a kind whose sender signs its amount as <paramref name="amount"/> writes it, its data <paramref name="width"/> characters longer than it has to be.</summary>
        private VfxTx Made(string kind, string amount, string fee, long nonce, int width = 0, char filler = 'n')
        {
            var height = Globals.LastBlock.Height + 1;
            var value = decimal.Parse(amount, CultureInfo.InvariantCulture);
            var note = kind == "a payment" || width == 0 ? new string(filler, width) : new string('\u2028', width / 6 - 1) + new string(filler, 6 + width % 6); // six characters each in JSON: a private transaction's data has a limit of its own
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Signers[0].Address, Amount = value, Fee = decimal.Parse(fee, CultureInfo.InvariantCulture), Nonce = nonce,
                TransactionType = TransactionType.TX, Data = width == 0 ? null : note,
            };
            if (kind == "a payment")
            {
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
                return tx;
            }
            var payload = kind == "an unshield" ? AsUnshieldData(Signers[0].Address, value) : PrivateTxPayloadCodec.SerializeToJson(new PrivateTxPayload
            {
                Version = 1, Kind = "shield", Asset = "VFX", TransparentInput = Minter.Address, TransparentAmount = value,
                Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Commitment.Value.Commitment, NoteHashB64 = Commitment.Value.Note } },
            });
            tx.Data = width == 0 ? payload : payload[..^1] + ",\"note\":\"" + note + "\"}";
            (tx.TransactionType, tx.FromAddress, tx.ToAddress) = kind == "an unshield" ? (TransactionType.VFX_UNSHIELD, PrivacyConstants.ShieldedPoolAddress, Signers[0].Address)
                : (TransactionType.VFX_SHIELD, Minter.Address, PrivacyConstants.ShieldedPoolAddress);
            tx.BuildPrivate(height);
            tx.Signature = kind == "an unshield" ? PrivacyConstants.PlonkSignatureSentinel : SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        private static readonly Lazy<(string Commitment, string Note)> Commitment = new(() =>
        {
            var blinding = PrivacyField.RandomCanonical();
            var commitment = new byte[PlonkNative.G1CompressedSize];
            PlonkNative.pedersen_commit(150_000_000, blinding, commitment);
            return (Convert.ToBase64String(commitment), Convert.ToBase64String(PoseidonV1.NoteHash(150_000_000, blinding)));
        });

        private static long NonceOf(V account) => StateData.GetSpecificAccountStateTrei(account.Address)!.Nonce;

        private static void IsKept(VfxBlock block, params (decimal Amount, decimal Fee)[] payments)
        {
            Assert.Equal((block.Height, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            foreach (var at in new[] { Globals.LastBlock, BlockchainData.GetBlockByHeight(block.Height)! })
            {
                Assert.True(at.HasItsRoot());
                Assert.Equal(payments.SelectMany(p => new[] { p.Amount, p.Fee }).SelectMany(decimal.GetBits), at.Transactions.Skip(1).SelectMany(t => new[] { t.Amount, t.Fee }).SelectMany(decimal.GetBits));
            }
        }

        /// <summary>
        /// A block's root has one spelling for each amount, so a copy whose amount or fee is only spelled differently has the block's
        /// root. It is the block: its amounts are set to that spelling before it is judged, it is taken, and stored as the block itself
        /// would be. Nothing is counted towards a restore and nothing is noted against the block.
        /// </summary>
        [Theory]
        [InlineData("a payment", "1.25", "amount")]
        [InlineData("a payment", "1.0", "amount")]
        [InlineData("a payment", "1.0", "fee")]
        [InlineData("a payment", "1.0", "every one")]
        [InlineData("a shield", "1.5", "amount")]
        [InlineData("a shield", "1.5", "fee")]
        [InlineData("a shield", "1.5", "every one")]
        [InlineData("an unshield", "1.5", "amount")]
        [InlineData("an unshield", "1.5", "fee")]
        [InlineData("an unshield", "1.5", "every one")]
        public Task ACopyWithAnAmountSpelledDifferently_IsTheBlock(string kind, string amount, string which) => WithRules(async () =>
        {
            using var clock = new RecoveryClock();
            var original = BlockOf(Signers[0], Made(kind, amount, kind == "an unshield" ? "0.0" : "0.011", 0));
            var copy = Relayed(original);
            foreach (var tx in which == "every one" ? copy.Transactions : copy.Transactions.Skip(1))
            {
                if (which != "fee") tx.Amount = WithMorePlaces(tx.Amount);
                if (which != "amount") tx.Fee = WithMorePlaces(tx.Fee);
            }
            Assert.True(copy.HasItsRoot());
            Assert.Equal(original.Hash, copy.GetBlockHash());

            Assert.Equal((true, ""), await Judge(Relayed(copy)));
            IsKept(original, (decimal.Parse(amount, CultureInfo.InvariantCulture), original.Transactions[1].Fee));
            Assert.Equal(new[] { 0.0M, 0.0M }.SelectMany(decimal.GetBits), new[] { Globals.LastBlock.Transactions[0].Amount, Globals.LastBlock.Transactions[0].Fee }.SelectMany(decimal.GetBits));
            Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
            Assert.Empty(clock.Scheduled);
            Assert.False(BlockValidatorService.WasRefusedForItsContents(original.Height, original.Hash));
        });

        /// <summary>
        /// A transaction is measured as the root has it, whatever the copy spells: exactly as large as one may be, it is taken from every copy, and
        /// one character larger it is refused in every copy, its producer's own with them.
        /// </summary>
        [Theory]
        [InlineData("a payment", 0)]
        [InlineData("a payment", 1)]
        [InlineData("a shield", 0)]
        [InlineData("a shield", 1)]
        [InlineData("an unshield", 0)]
        [InlineData("an unshield", 1)]
        public Task ATransactionAtTheSizeLimit_IsMeasuredAsTheRootHasIt(string kind, int over) => WithRules(async () =>
        {
            using var clock = new RecoveryClock();
            foreach (var (which, filler) in new[] { ("amount", 'a'), ("fee", 'f'), ("every one", 'e') }) // an unshield's hash covers its data and time alone
            {
                var fee = kind == "an unshield" ? "0.0" : "0.011";
                VfxTx Sized(int width)
                {
                    var tx = Made(kind, "1.5", fee, NonceOf(Minter), width, filler);
                    tx.Height = Globals.LastBlock.Height + 1; // as a block's transaction is measured
                    return tx;
                }
                int Size(VfxTx tx) => JsonConvert.SerializeObject(tx).Length;
                var width = LedgerIntegrityRules.DefaultMaxTxSizeBytes + over - Size(Sized(6)) + 6;
                var made = Sized(width);
                for (var tries = 0; Size(made) != LedgerIntegrityRules.DefaultMaxTxSizeBytes + over; tries++) // a signature is some characters longer or shorter
                {
                    Assert.True(tries < 1_000);
                    made = Sized(width += LedgerIntegrityRules.DefaultMaxTxSizeBytes + over - Size(made));
                }
                var original = BlockOf(Signers[0], made);
                var copy = Relayed(original);
                var paid = copy.Transactions[1];
                if (which != "fee") paid.Amount = WithMorePlaces(paid.Amount);
                if (which != "amount") paid.Fee = WithMorePlaces(paid.Fee);
                Assert.Equal((original.Hash, true), (copy.GetBlockHash(), copy.HasItsRoot()));

                if (over == 0)
                {
                    var (taken, steps) = await Judge(Relayed(copy));
                    Assert.True(taken, $"{which}: {steps} {BlockDiagnostics.RollbackSnapshot().OrderBy(r => r.TimeUtc).LastOrDefault()?.Message}");
                    IsKept(original, (1.5M, decimal.Parse(fee, CultureInfo.InvariantCulture)));
                    Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
                }
                else
                {
                    foreach (var block in new[] { original, copy })
                    {
                        Assert.Equal((false, "-13"), await Judge(Relayed(block)));
                        Assert.Contains("too large", BlockDiagnostics.RollbackSnapshot().OrderBy(r => r.TimeUtc).Last().Message);
                    }
                }
                Assert.Empty(clock.Scheduled);
                clock.Now += 10_000;
            }
        });

        /// <summary>
        /// Whether a transaction may be in a block depends on how its sender signed its amount, as before: the hash of a payment, and a shield's
        /// for its amount, takes one spelling, so "1.50" and "2" are refused in the producer's own block and in every copy, and "1.5" and "2.0"
        /// are taken in every copy. The hash of an unshield covers neither. So it is at the height and above it. A refusal for the spelling says
        /// nothing about this node's state.
        /// </summary>
        [Theory]
        [InlineData("a payment", "1.5", true)]
        [InlineData("a payment", "1.50", false)]
        [InlineData("a payment", "2.0", true)]
        [InlineData("a payment", "2", false)]
        [InlineData("a shield", "1.5", true)]
        [InlineData("a shield", "1.50", false)]
        [InlineData("an unshield", "1.5", true)]
        [InlineData("an unshield", "1.50", true)]
        [InlineData("an unshield", "2.00", true)]
        [InlineData("an unshield", "2", true)]
        public Task WhatIsTakenDependsOnTheSpellingThatWasSigned_NotOnTheCopys(string kind, string signed, bool taken) => WithRules(async () =>
        {
            using var clock = new RecoveryClock();
            var value = decimal.Parse(signed, CultureInfo.InvariantCulture);
            var kept = LedgerIntegrityRules.CanonicalDecimal(value);
            var fee = kind == "an unshield" ? "0.0" : "0.011";
            var width = 0;
            foreach (var amount in new[] { value, value * 1.0M, value * 1.00M, WithMorePlaces(value), kept })
            {
                var original = BlockOf(Signers[0], Made(kind, signed, fee, NonceOf(Minter), 6 + ++width)); // an unshield's hash covers its data and time alone
                var copy = Relayed(original);
                copy.Transactions[1].Amount = amount;
                Assert.True(copy.HasItsRoot());
                var (was, steps) = await Judge(copy);
                Assert.Equal((taken, taken ? "" : "-13"), (was, steps));
                if (taken) IsKept(original, (kept, decimal.Parse(fee, CultureInfo.InvariantCulture)));
                Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
                clock.Now += 10_000;
            }
            Assert.Empty(clock.Scheduled);
        });

        /// <summary>
        /// Below the height nothing is set: a copy of a payment spelled differently is refused at the payment's own hash, and an unshield, whose
        /// hash covers no amount, is stored as the copy spelled it.
        /// </summary>
        [Fact]
        public Task BelowTheHeight_AnAmountStaysAsTheCopySpellsIt() => WithRules(async () =>
        {
            Globals.TransactionsAsWrittenHeight = Globals.LastBlock.Height + 2;
            Globals.CanonicalInputHeight = Globals.LastBlock.Height + 1;
            var payment = BlockOf(Signers[0], Made("a payment", "1.5", "0.011", 0));
            var copy = Relayed(payment);
            (copy.Transactions[1].Amount, copy.Transactions[1].ToAddress, copy.Transactions[0].Data) = (1.50M, payment.Transactions[1].ToAddress, "");
            var read = Relayed(copy);
            Assert.Equal(("1.50", "", 0L), (read.Transactions[1].Amount.ToString(CultureInfo.InvariantCulture), read.Transactions[0].Data, read.Transactions[1].Height));
            Assert.Equal((false, "-13"), await Judge(read));

            var unshield = BlockOf(Signers[0], Made("an unshield", "1.5", "0.0", 0));
            copy = Relayed(unshield);
            copy.Transactions[1].Amount = 1.50M;
            Assert.Equal((true, ""), await Judge(Relayed(copy)));
            Assert.Equal(decimal.GetBits(1.50M), decimal.GetBits(BlockchainData.GetBlockByHeight(unshield.Height)!.Transactions[1].Amount));
        });
    }
}
