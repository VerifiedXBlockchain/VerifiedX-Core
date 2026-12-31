using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    public partial class ProbationWhileRunningTests
    {
        private VfxTx Payment(V from, decimal amount, decimal fee, long nonce, TransactionType type = TransactionType.TX, string? data = null, long? unlock = null, string? to = null)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = to ?? Signers[0].Address,
                TransactionType = type, Amount = amount, Fee = fee, Nonce = nonce, Data = data!, UnlockTime = unlock,
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        private static void ChangeAccount(string address, Action<AccountStateTrei> change)
        {
            var row = StateData.GetSpecificAccountStateTrei(address)!;
            change(row);
            StateData.GetAccountStateTrei().UpdateSafe(row);
        }

        private static VfxBlock Relayed(VfxBlock block) => Newtonsoft.Json.JsonConvert.DeserializeObject<VfxBlock>(Newtonsoft.Json.JsonConvert.SerializeObject(block))!;

        private static async Task<(bool Taken, string Steps)> Judge(VfxBlock block)
        {
            Globals.CasterApprovedBlockHashDict[block.Height] = block.Hash;
            var since = DateTime.UtcNow;
            var taken = await BlockValidatorService.ValidateBlock(block, false);
            return (taken, string.Join(" ", BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => r.Location.Replace("BlockValidatorService.ValidateBlock()", ""))));
        }

        /// <summary>
        /// Offers a block with <paramref name="original"/> as <paramref name="change"/> writes them, twelve times over two minutes, then the
        /// block itself. The first is refused at its hash, which covers the root, before any transaction is judged, and nothing is counted
        /// towards a restore. The block itself is taken, or, where this node's state does not carry it, reaches its transactions.
        /// </summary>
        private Task CountsNothing(VfxTx[] original, Action<VfxTx[]> change, bool sameHashes = true, string refusedAt = "") =>
            BlockCountsNothing(original, block => change(block.Transactions.Skip(1).ToArray()), sameHashes, refusedAt);

        private async Task BlockCountsNothing(VfxTx[] original, Action<VfxBlock> change, bool sameHashes = true, string refusedAt = "")
        {
            using var clock = new RecoveryClock();
            var good = BlockOf(Signers[0], original);
            VfxBlock Changed()
            {
                var block = Relayed(good);
                change(block);
                return block;
            }
            bool Hashes(VfxTx tx) => PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType) ? PrivateTransactionValidatorService.VerifyPrivateHash(tx, good.Height) : tx.GetHash() == tx.Hash;
            Assert.Equal(sameHashes, Changed().Transactions.Skip(1).All(Hashes));
            Assert.Equal((good.Hash, good.MerkleRoot, good.ValidatorSignature), (Changed().GetBlockHash(), Changed().MerkleRoot, Changed().ValidatorSignature));
            for (var i = 0; i < 12; i++)
            {
                Assert.Equal((false, "-10"), await Judge(Changed()));
                clock.Now += 10_000;
            }
            Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
            Assert.Null(BlockValidatorService.FirstTxFailureAt);
            Assert.Empty(clock.Scheduled);
            Assert.Equal((refusedAt == "", refusedAt), await Judge(good));
        }

        private static readonly string[] RulesOfTheseTests =
        {
            nameof(Globals.TransactionsAsWrittenHeight), nameof(Globals.CanonicalInputHeight), nameof(Globals.TXHeightRule2), nameof(Globals.TXHeightRule4), nameof(Globals.CanonicalReadsHeight), nameof(Globals.FeeBelowOneVfxHeight),
            nameof(Globals.DataEdgeWhitespaceHeight), nameof(Globals.StrictDataReaderHeight), nameof(Globals.RecipientNetworkByteHeight), nameof(Globals.VbtcVaultTxSizeHeight),
        };

        /// <summary>Runs a test on a chain with one block after its start, from which the rules named are in force, and puts their heights back.</summary>
        private async Task WithRules(Func<Task> test, params string[] rules)
        {
            var fields = RulesOfTheseTests.Select(name => typeof(Globals).GetField(name)!).ToList();
            var prior = fields.Select(f => f.GetValue(null)).ToList();
            try
            {
                await Start();
                await TakeBlocks(1);
                Globals.TransactionsAsWrittenHeight = Globals.CanonicalInputHeight = Globals.LastBlock.Height + 1; // the first is never below the second
                foreach (var rule in rules) typeof(Globals).GetField(rule)!.SetValue(null, 0L);
                await test();
            }
            finally
            {
                foreach (var (field, value) in fields.Zip(prior)) field.SetValue(null, value);
            }
        }

        /// <summary>
        /// A block whose payments are written differently from the ones its producer signed for, in any of these fields, is not the
        /// producer's: refused as often as it comes, it counts nothing towards a restore, and the producer's block is taken after it.
        /// </summary>
        [Theory]
        [InlineData("recipient and amount", 0)]
        [InlineData("amount and fee", 0)]
        [InlineData("fee and nonce", 0)]
        [InlineData("nonce and fee", 57)]
        [InlineData("nonce and type", 1255)]
        [InlineData("signature in its other form", 0)]
        [InlineData("the first payment's fee and nonce", 0)]
        [InlineData("the first payment's nonce", 0)]
        [InlineData("the first payment's sender", 0)]
        [InlineData("the first payment's sender and recipient", 0)]
        [InlineData("the first payment's time and sender", 0)]
        [InlineData("the second payment's amount", 0)]
        [InlineData("one fee and nonce of eleven payments", 2)]
        [InlineData("the first and the last nonce of eleven payments", 1)]
        [InlineData("spaces in a signature", 0)]
        [InlineData("a number in a memo, as the unlock time", 0)]
        public Task ABlockWithPaymentsWrittenDifferently_CountsNothing_AndItsProducersIsTaken(string written, long nonce) => WithRules(async () =>
        {
            ChangeAccount(Minter.Address, row => row.Nonce = nonce);
            var original = written switch
            {
                "one fee and nonce of eleven payments" => Enumerable.Range(0, 11).Select(i => Payment(Minter, 1.0M, 0.011M, i == 0 ? 12 : i + 1)).ToArray(),
                "the first and the last nonce of eleven payments" => Enumerable.Range(1, 11).Select(n => Payment(Minter, 0.1M, n == 1 ? 0.0000031M : 0.00004M, n)).ToArray(),
                "a number in a memo, as the unlock time" => new[] { Payment(Minter, 1.0M, 0.011M, nonce, data: "order 1790390189"), Payment(Minter, 1.0M, 0.011M, nonce + 1) },
                _ => new[] { Payment(Minter, 12.25M, 0.011M, nonce), Payment(Minter, 1.0M, 0.011M, nonce + 1) },
            };
            await CountsNothing(original, copy =>
            {
                var (first, second) = (copy[0], copy[1]);
                switch (written)
                {
                    case "recipient and amount": (first.ToAddress, first.Amount) = (first.ToAddress + "1", 2.25M); break;
                    case "amount and fee": (first.Amount, first.Fee) = (12.2M, 50.011M); break;
                    case "fee and nonce": (first.Fee, first.Nonce, second.Fee, second.Nonce) = (0.01M, 10, 0.01M, 11); break;
                    case "nonce and fee": (first.Fee, first.Nonce) = (0.0115M, 7); break;
                    case "nonce and type": (first.Nonce, first.TransactionType, first.Data) = (12, (TransactionType)55, "TX"); break;
                    case "signature in its other form":
                        var halves = first.Signature.Split('.');
                        var signature = Signature.fromBase64(halves[0]);
                        first.Signature = new Signature(signature.r, Curves.secp256k1.N - signature.s).toBase64() + "." + halves[1];
                        break;
                    case "the first payment's fee and nonce": (first.Fee, first.Nonce) = (0.01M, 10); break;
                    case "the first payment's nonce": first.Nonce = 5; break;
                    case "the first payment's sender": first.FromAddress = Signers[1].Address; break;
                    case "the first payment's sender and recipient": (first.FromAddress, first.ToAddress) = (first.FromAddress[..^1], first.FromAddress[^1] + first.ToAddress); break;
                    case "the first payment's time and sender": (first.Timestamp, first.FromAddress) = (first.Timestamp / 10, first.Timestamp % 10 + first.FromAddress); break;
                    case "one fee and nonce of eleven payments":
                        var moved = copy.Single(tx => tx.Nonce == 5);
                        (moved.Fee, moved.Nonce) = (0.01M, 15); break;
                    case "the first and the last nonce of eleven payments": (first.Fee, first.Nonce, copy[10].Fee, copy[10].Nonce) = (0.000003M, 11, 0.000041M, 1); break;
                    case "spaces in a signature": first.Signature = first.Signature.Insert(8, new string(' ', 40_000)); break;
                    case "a number in a memo, as the unlock time": (first.Data, first.UnlockTime) = ("order ", 1790390189); break;
                    case "the second payment's amount": second.Amount = 1_000_000_000.0M; break;
                    default: throw new ArgumentException(written);
                }
            }, sameHashes: written is not ("the first payment's nonce" or "the first payment's sender" or "the second payment's amount"));
        }, nameof(Globals.TXHeightRule2), nameof(Globals.TXHeightRule4), nameof(Globals.CanonicalReadsHeight), nameof(Globals.FeeBelowOneVfxHeight), nameof(Globals.DataEdgeWhitespaceHeight));

        /// <summary>A block states how many transactions it has: with its last payment twice it is another block, which counts nothing either.</summary>
        [Fact]
        public Task ABlockWithItsLastPaymentTwice_CountsNothing_AndItsProducersIsTaken() => WithRules(() =>
            BlockCountsNothing(new[] { Payment(Minter, 1.0M, 0.011M, 0), Payment(Minter, 2.0M, 0.011M, 1) }, block =>
            {
                block.Transactions.Add(Relayed(block).Transactions[^1]);
                Assert.Equal(block.MerkleRoot, block.MerkleRootOf());   // the root alone does not tell the two apart
            }), nameof(Globals.TXHeightRule2), nameof(Globals.TXHeightRule4));

        /// <summary>
        /// The same where the payments take a whole balance, where the data is read strictly, and where a recipient's network is asked for.
        /// </summary>
        [Theory]
        [InlineData("a whole balance", false)]
        [InlineData("a whole balance in eleven payments", false)]
        [InlineData("a whole balance in eleven payments", true)]
        [InlineData("a memo", false)]
        [InlineData("one character of the data", false)]
        [InlineData("the recipient", false)]
        [InlineData("the recipient", true)]
        public Task WhereAnotherRuleWouldRefuseThePayment_ItCountsNothingEither(string written, bool nonceRule) => WithRules(async () =>
        {
            const string to = "RREnMijQjMMQSrpn2XCmsDqybwZjQD6934";
            var original = written switch
            {
                "a whole balance" => new[] { Payment(Minter, 99.989M, 0.011M, 45) },
                "a whole balance in eleven payments" =>
                    Enumerable.Range(1, 11).Select(n => Payment(Minter, n == 11 ? 50.0M : 0.0M, n == 1 ? 0.0000041M : n == 11 ? 0.01M : 0.000004M, n)).ToArray(),
                "a memo" => new[] { Payment(Minter, 1.0M, 0.011M, 3, data: "[\"a\"5") },
                "one character of the data" => new[] { Payment(Minter, 1.0M, 0.011M, 3, data: "{\"note\":\"\uFFFD\"}") },
                "the recipient" => new[] { Payment(Minter, 0.0M, 0.011M, 3, to: to) },
                _ => throw new ArgumentException(written),
            };
            ChangeAccount(Minter.Address, row => (row.Nonce, row.Balance) = (original.Length == 11 ? 1 : 3, written.StartsWith("a whole balance") ? original.Sum(tx => tx.Amount + tx.Fee) : 100.0M));
            await CountsNothing(original, copy =>
            {
                var tx = copy[0];
                switch (written)
                {
                    case "a whole balance": (tx.Fee, tx.Nonce) = (0.0114M, 5); break;
                    case "a whole balance in eleven payments": (tx.Fee, tx.Nonce, copy[10].Fee, copy[10].Nonce) = (0.000004M, 11, 0.011M, 1); break;
                    case "a memo": (tx.Data, tx.UnlockTime) = ("[\"a\"", 5); break;
                    case "one character of the data": tx.Data = "{\"note\":\"\ud800\"}"; break;
                    case "the recipient": (tx.ToAddress, tx.Amount) = (to[..^1], 40.0M); break;
                }
            });
        }, new[] { nameof(Globals.StrictDataReaderHeight), nameof(Globals.RecipientNetworkByteHeight) }.Concat(nonceRule ? new[] { nameof(Globals.TXHeightRule4) } : Array.Empty<string>()).ToArray());

        /// <summary>
        /// The producer's own block, refused because this node's state is wrong: every refusal counts, and after a minute the restore is
        /// asked for. The contents the payments beside it have, and how far the state is off, make no difference.
        /// </summary>
        [Theory]
        [InlineData("a nonce behind", 1, 2, 1)]
        [InlineData("a nonce behind", 1, 2, 15)]
        [InlineData("a nonce behind", 9, 10, 1)]
        [InlineData("a nonce behind", 9, 10, 12)]
        [InlineData("ten nonces behind", 5, 15, 1)]
        [InlineData("a nonce ahead", 11, 10, 3)]
        [InlineData("a balance too small", 10, 10, 2)]
        [InlineData("a balance too small, beside a memo", 5, 5, 1)]
        [InlineData("no account", 0, 10, 1)]
        [InlineData("a vault's contract lost", 5, 5, 1)]
        [InlineData("a vault's contract differs", 5, 5, 1)]
        public Task AProducersBlockRefusedForThisNodesOwnState_Counts_AndTheRestoreIsAskedFor(string damage, long held, long carried, int payments) => WithRules(async () =>
        {
            using var clock = new RecoveryClock();
            var sender = damage == "no account" ? NewKey() : Minter;
            if (damage != "no account")
                ChangeAccount(sender.Address, row => (row.Nonce, row.Balance) = (held, damage.StartsWith("a balance too small") ? 0.5M : row.Balance));
            var sent = Enumerable.Range(0, payments).Select(i => Payment(sender, 1.0M, 0.011M, carried + i)).ToList();
            if (damage.EndsWith("beside a memo"))
                sent.Insert(0, Payment(Signers[1], 1.0M, 0.011M, 0, data: "[inv] 42"));
            if (damage.StartsWith("a vault's contract"))
            {
                const string uid = "5c5c5c5c5c5c5c5c5c5c5c5c5c5c5c5c:1790800000";
                var body = Convert.ToBase64String(Enumerable.Range(0, 30_000).Select(i => (byte)(i * 7)).ToArray());
                if (damage.EndsWith("differs"))
                    SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body + "AA", MinterAddress = Minter.Address, OwnerAddress = Minter.Address });
                sent = new List<VfxTx>
                {
                    Payment(Minter, 0.0M, 0.011M, carried, TransactionType.TKNZ_TX, Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = Signers[0].Address, Data = body } })),
                };
            }
            var block = BlockOf(Signers[0], sent.ToArray());
            for (var i = 1; i <= 9; i++)
            {
                Assert.Equal((false, "-13"), await Judge(Relayed(block)));
                Assert.Equal(i, BlockValidatorService.ConsecutiveTxFailures);
            }
            Assert.Empty(clock.Scheduled);
            clock.Now += 60_000;
            Assert.False((await Judge(Relayed(block))).Taken);
            Assert.Single(clock.Scheduled);
        }, nameof(Globals.TXHeightRule4), nameof(Globals.VbtcVaultTxSizeHeight));

        private static string AsUnshieldData(string to, decimal amount) => PrivateTxPayloadCodec.SerializeToJson(new PrivateTxPayload
        {
            Version = 1, Kind = "unshield", SubType = "Unshield", Asset = "VFX", TransparentOutput = to, TransparentAmount = amount, Fee = Globals.PrivateTxFixedFee,
        });

        /// <summary>
        /// Every kind of transaction, private and attestation ones too: a block with it written differently is refused at its hash and counts
        /// nothing. The producer's own is taken where this node's state carries it, and elsewhere judged by its transactions (a private
        /// one needs no proof yet at this height).
        /// </summary>
        [Theory]
        [InlineData("a reserve's payment, its unlock time in the data", "")]
        [InlineData("a reserve's payment, part of its unlock time in the data", "")]
        [InlineData("a call with an unlock time, the time in its data", "-contractCall")]
        [InlineData("a topic, as a vote", "-13")]
        [InlineData("a shield, its amount and nonce", "-13")]
        [InlineData("a shield with a longer nonce, its nonce and amount", "-13")]
        [InlineData("a payment with a longer nonce, its nonce and type", "")]
        [InlineData("a shield, its recipient", "-13")]
        [InlineData("a shield, its signature", "-13")]
        [InlineData("an unshield, its recipient", "")]
        [InlineData("an unshield, its amount", "")]
        [InlineData("an unshield, its fee", "")]
        [InlineData("an unshield, its signature", "")]
        [InlineData("an attestation, its sender and recipient", "-13")]
        public Task ABlockWithATransactionOfAnyKindWrittenDifferently_CountsNothing(string written, string refusedAt) => WithRules(async () =>
        {
            var nonce = written.Contains("a longer nonce") ? 1255 : 3;
            ChangeAccount(Minter.Address, row => row.Nonce = nonce);
            var reserve = Minter;
            for (var tries = 0; written.StartsWith("a reserve") && !reserve.Address.StartsWith("xRBX", StringComparison.Ordinal); tries++)
            {
                var key = TestKeys.New();
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                reserve = new V(key, pub, ReserveAccount.GetHumanAddress(pub));
                Assert.True(tries < 1_000);
            }
            if (reserve != Minter) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve.Address, Balance = 50M, Nonce = 0 });
            var height = Globals.LastBlock.Height + 1;
            var unlock = TimeUtil.GetTime() + 100 * 3600;
            var digits = unlock.ToString();
            VfxTx Private(TransactionType type, string from, string to, decimal amount, decimal fee, long at, string data)
            {
                var tx = new VfxTx { Timestamp = TimeUtil.GetTime(), FromAddress = from, ToAddress = to, Amount = amount, Fee = fee, Nonce = at, TransactionType = type, Data = data };
                tx.BuildPrivate(height);
                tx.Signature = type == TransactionType.VFX_SHIELD ? SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub) : PrivacyConstants.PlonkSignatureSentinel;
                return tx;
            }
            var made = written.Split(',')[0] switch
            {
                "a reserve's payment" => Payment(reserve, 1.0M, 0.011M, 0, unlock: unlock),
                "a call with an unlock time" => Payment(Minter, 0.0M, 0.011M, 3, TransactionType.SC_TX, "[{}]", unlock: unlock),
                "a topic" => Payment(Minter, 0.0M, 0.011M, 3, TransactionType.VOTE_TOPIC, "{}", to: "Topic_Base"),
                "a shield" or "a shield with a longer nonce" => Private(TransactionType.VFX_SHIELD, Minter.Address, PrivacyConstants.ShieldedPoolAddress, 1.25M, 0.011M, nonce, "{}"),
                "a payment with a longer nonce" => Payment(Minter, 1.0M, 0.011M, 1255),
                "an unshield" => Private(TransactionType.VFX_UNSHIELD, PrivacyConstants.ShieldedPoolAddress, Signers[0].Address, 1.5M, 0.0M, 0, AsUnshieldData(Signers[0].Address, 1.5M)),
                "an attestation" => BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_REPORT, "{}"),
                _ => throw new ArgumentException(written),
            };
            await CountsNothing(new[] { made }, copies =>
            {
                var copy = copies[0];
                switch (written)
                {
                    case "a reserve's payment, its unlock time in the data": (copy.Data, copy.UnlockTime) = (digits, null); break;
                    case "a reserve's payment, part of its unlock time in the data": (copy.Data, copy.UnlockTime) = (digits[..1], long.Parse(digits[1..])); break;
                    case "a call with an unlock time, the time in its data": (copy.Data, copy.UnlockTime) = ("[{}]" + digits, null); break;
                    case "a topic, as a vote": (copy.TransactionType, copy.Data) = (TransactionType.VOTE, "_TOPIC{}"); break;
                    case "a shield, its amount and nonce": (copy.Amount, copy.Nonce) = (1.2M, 53); break;
                    case "a shield with a longer nonce, its nonce and amount": (copy.Amount, copy.Nonce) = (1.2512M, 55); break;
                    case "a payment with a longer nonce, its nonce and type": (copy.Nonce, copy.TransactionType, copy.Data) = (12, (TransactionType)55, "TX"); break;
                    case "a shield, its recipient": copy.ToAddress = Signers[0].Address; break;
                    case "a shield, its signature": copy.Signature = SignatureService.CreateSignature(copy.Hash, Signers[0].Key, Signers[0].Pub); break;
                    case "an unshield, its recipient": copy.ToAddress = Signers[1].Address; break;
                    case "an unshield, its amount": copy.Amount = 2.5M; break;
                    case "an unshield, its fee": copy.Fee = 1.0M; break;
                    case "an unshield, its signature": copy.Signature = "none"; break;
                    case "an attestation, its sender and recipient": (copy.FromAddress, copy.ToAddress) = (copy.FromAddress[..^1], copy.FromAddress[^1] + copy.ToAddress); break;
                }
            }, refusedAt: refusedAt);
        });
    }
}
