using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A transaction that is neither private nor an attestation names no more contracts than its kind does when a wallet
    /// makes it: a multi-vault transfer 25, a multi-vault withdrawal request 10, every other kind 4. Admission and the block
    /// builder judge it at every height, a block from Globals.TransparentContractsNamedHeight. The count is taken before the exactness rule looks up each contract, which comes before the
    /// sender's nonce and balance are checked, so a sender with an account cannot have hundreds of made-up contracts looked
    /// up for a transaction that is then refused without a fee. Each test drives VerifyTX as block validation, admission and
    /// the block builder call it, and counts the contract headers read.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TransparentContractsNamedTests : BtcAttestTestBase
    {
        private const long Checkpoint = 4032;
        private const string BtcDest = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        private const string InexactUid = "does not match the stored contract";
        private const string TooMany = "contracts.";
        private readonly Btc _btc = new(Checkpoint - 11);
        private readonly Network? _priorNetwork = Globals.BTCNetwork;
        private readonly long _priorMultiTransfer = Globals.V2TransferMultiHeight;
        private readonly long _priorRule = Globals.TransparentContractsNamedHeight;

        public TransparentContractsNamedTests() : base(realMainnetRules: false)
        {
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeightMainnet = Checkpoint;
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            Globals.BTCNetwork = Network.Main;
            Globals.V2TransferMultiHeight = 1;
        }

        public override void Dispose()
        {
            Globals.TransparentContractsNamedHeight = _priorRule;
            Globals.V2TransferMultiHeight = _priorMultiTransfer;
            Globals.BTCNetwork = _priorNetwork;
            base.Dispose();
        }

        private static long Tip => Globals.LastBlock.Height;

        /// <summary>The rule in force from the next block, or from the one after it (so not for the next block).</summary>
        private static void RuleFromNextBlock(bool inForce) => Globals.TransparentContractsNamedHeight = inForce ? Tip + 1 : Tip + 2;

        private static string CountReason(TransactionType type, int limit) =>
            $"{TransactionValidatorService.ContractsNamedPrefix}a {type} transaction names at most {limit} contracts.";

        private static VfxTx SignedBy(V signer, string to, TransactionType type, object data, long nonce = 0)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = signer.Address, ToAddress = to, Amount = 0.0M, Fee = 0, Nonce = nonce,
                TransactionType = type, Data = data as string ?? JsonConvert.SerializeObject(data),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        /// <summary>JSON naming <paramref name="first"/> (when given) and then <paramref name="others"/> distinct made-up contracts.</summary>
        private static object Naming(string? first, int others) => new
        {
            Function = "Transfer()",
            Entries = (first == null ? Array.Empty<object>() : new object[] { new { SCUID = first } })
                .Concat(Enumerable.Range(0, others).Select(i => (object)new { SCUID = $"{i:x}:1" })).ToArray(),
        };

        /// <summary>
        /// As <see cref="Naming(string?, int)"/>, in the form a wallet writes for a kind that calls a contract
        /// (TransactionData.TakesAContractCall): <paramref name="first"/> is the contract it calls.
        /// </summary>
        private static object Naming(TransactionType type, string first, int others) => !TransactionData.TakesAContractCall(type) ? Naming(first, others) : new
        {
            Function = "Transfer()",
            ContractUID = first,
            Entries = Enumerable.Range(0, others).Select(i => new { SCUID = $"{i:x}:1" }).ToArray(),
        };

        /// <summary>The contract headers <paramref name="work"/> reads.</summary>
        private static async Task<(T Result, int Reads)> CountingHeaderReads<T>(Func<Task<T>> work)
        {
            var reads = 0;
            var prior = SmartContractStateTrei.HeaderReadForTests;
            SmartContractStateTrei.HeaderReadForTests = _ => System.Threading.Interlocked.Increment(ref reads);
            try { return (await work(), reads); }
            finally { SmartContractStateTrei.HeaderReadForTests = prior; }
        }

        private static async Task<((bool Ok, string Why) Verdict, int Reads)> InABlock(VfxTx tx, long? height = null) =>
            await CountingHeaderReads(() => Verify(tx, height ?? Tip + 1));

        private static async Task<((bool Ok, string Why) Verdict, int Reads)> AtAdmission(VfxTx tx) =>
            await CountingHeaderReads(async () => { var (ok, why) = await TransactionValidatorService.VerifyTX(tx); return (ok, why); });

        private static void RefusedWithoutReads(((bool Ok, string Why) Verdict, int Reads) judged, string because, string where)
        {
            Assert.False(judged.Verdict.Ok, $"accepted {where}; expected: {because}");
            Assert.Contains(because, judged.Verdict.Why);
            Assert.Equal(0, judged.Reads);
        }

        private static void RefusedAfterReads(((bool Ok, string Why) Verdict, int Reads) judged, string because, string where, int atLeast = 1)
        {
            Assert.False(judged.Verdict.Ok, $"accepted {where}; expected: {because}");
            Assert.Contains(because, judged.Verdict.Why);
            Assert.True(judged.Reads >= atLeast, $"{judged.Reads} header reads {where}, expected at least {atLeast}");
        }

        /// <summary>Refused for <paramref name="because"/> in a block and at admission, without one contract header read.</summary>
        private static async Task RefusedWithoutHeaderReads(VfxTx tx, string because)
        {
            RefusedWithoutReads(await InABlock(tx), because, "in a block");
            RefusedWithoutReads(await AtAdmission(tx), because, "at admission");
        }

        /// <summary>Refused for <paramref name="because"/> in a block and at admission, after contract header reads.</summary>
        private static async Task RefusedAfterHeaderReads(VfxTx tx, string because)
        {
            RefusedAfterReads(await InABlock(tx), because, "in a block");
            RefusedAfterReads(await AtAdmission(tx), because, "at admission");
        }

        private static void AcceptedInABlockAndAtAdmission((bool Ok, string Why) inBlock, (bool Ok, string Why) admitted, string what)
        {
            Assert.True(inBlock.Ok, $"{what} in a block: {inBlock.Why}");
            Assert.True(admitted.Ok, $"{what} at admission: {admitted.Why}");
        }

        // ── Over the count ──────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ATransactionFromAnAccountNamingAThousandMadeUpContracts_IsRefusedForTheCount_BeforeAnyIsLookedUp()
        {
            await Start();
            await CreateVault(H1 + 1);
            const int named = 1_100;
            // Within the size cap, from a sender with an account, with a nonce the account does not have: refused without a fee.
            var tx = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_TRANSFER, Naming(null, named), nonce: 7);
            Assert.Equal(named, LedgerIntegrityRules.ReferencedContractUids(tx, anyValue: true).Count);
            Assert.True(TransactionValidatorService.VerifyTXSize(tx, LedgerIntegrityRules.DefaultMaxTxSizeBytes));
            Assert.NotNull(StateData.GetSpecificAccountStateTrei(Minter.Address));

            var count = CountReason(TransactionType.VBTC_V2_TRANSFER, VBTCService.MaxMultiTransferInputs);

            // Below the height a block's copy has every one looked up before it is refused for something else; admission, a
            // choice of this node, refuses it for the count at every height.
            RuleFromNextBlock(false);
            var ((belowOk, belowWhy), belowReads) = await InABlock(tx);
            Assert.False(belowOk);
            Assert.DoesNotContain(TooMany, belowWhy);
            Assert.True(belowReads >= named, $"{belowReads} header reads below the height: {belowWhy}");
            RefusedWithoutReads(await AtAdmission(tx), count, "at admission below the height");

            // From the height: refused for the count in a block too, not one read.
            RuleFromNextBlock(true);
            await RefusedWithoutHeaderReads(tx, count);
        }

        [Fact]
        public async Task EachKindIsRefusedOneContractOverItsCount_AndJudgedAsBeforeAtIt()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            // The vault under another spelling: looked up, the stored record is found and the spelling refused.
            var misspelt = vault.Uid.ToUpperInvariant();
            var kinds = new (TransactionType Type, int Limit)[]
            {
                (TransactionType.VBTC_V2_TRANSFER, VBTCService.MaxMultiTransferInputs),
                (TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, VBTCService.MaxMultiWithdrawalInputs),
                (TransactionType.NFT_TX, PrivateTransactionValidatorService.MaxContractsNamed),
                (TransactionType.FTKN_TX, PrivateTransactionValidatorService.MaxContractsNamed),
                (TransactionType.NFT_SALE, PrivateTransactionValidatorService.MaxContractsNamed),
                (TransactionType.VBTC_V2_BRIDGE_LOCK, PrivateTransactionValidatorService.MaxContractsNamed),
                (TransactionType.TX, PrivateTransactionValidatorService.MaxContractsNamed),
            };
            foreach (var (type, limit) in kinds)
            {
                var atTheCount = SignedBy(Minter, Minter.Address, type, Naming(type, misspelt, limit - 1));
                var overTheCount = SignedBy(Minter, Minter.Address, type, Naming(type, misspelt, limit));
                Assert.Equal(limit, LedgerIntegrityRules.ReferencedContractUids(atTheCount, anyValue: true).Count);

                RuleFromNextBlock(true);
                await RefusedWithoutHeaderReads(overTheCount, CountReason(type, limit));
                await RefusedAfterHeaderReads(atTheCount, InexactUid);

                // Below the height a block does not judge the count; admission does.
                RuleFromNextBlock(false);
                RefusedAfterReads(await InABlock(overTheCount), InexactUid, "in a block below the height");
                RefusedWithoutReads(await AtAdmission(overTheCount), CountReason(type, limit), "at admission below the height");
            }
        }

        [Fact]
        public async Task FromTheHeight_ContractFieldsThatAreNotText_AreCountedToo()
        {
            await Start();
            RuleFromNextBlock(true);
            var limit = PrivateTransactionValidatorService.MaxContractsNamed;
            // The contract it calls, as a wallet writes it, then numbers, objects and differently cased names: each a contract
            // field, though the lookups by name pass over all but text.
            var data = new
            {
                Function = "Transfer()",
                ContractUID = "0:1",
                Entries = Enumerable.Range(1, limit - 1).Select(i => (object)new { scuid = i })
                    .Append(new { ContractUid = new { Id = "x" } }).ToArray(),
            };
            var tx = SignedBy(Minter, Minter.Address, TransactionType.NFT_TX, data);
            Assert.Equal(new[] { "0:1" }, LedgerIntegrityRules.ReferencedContractUids(tx));
            await RefusedWithoutHeaderReads(tx, CountReason(TransactionType.NFT_TX, limit));
        }

        [Fact]
        public async Task TheBlockBuilderLeavesOutATransactionOverTheCount_WithoutLookingUpItsContracts_OnBothSidesOfTheHeight()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            const int named = 1_100;
            // Made-up contracts, then the vault under another spelling: the builder judges it (its nonce and fee are right),
            // and a block below the height looks up every one before the last is refused for its spelling.
            var data = new
            {
                Function = "Transfer()",
                Entries = Enumerable.Range(0, named - 1).Select(i => new { SCUID = $"{i:x}:1" }).Append(new { SCUID = vault.Uid.ToUpperInvariant() }).ToArray(),
            };
            var count = CountReason(TransactionType.VBTC_V2_TRANSFER, VBTCService.MaxMultiTransferInputs);

            foreach (var inForce in new[] { false, true })
            {
                RuleFromNextBlock(inForce);
                var tx = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_TRANSFER, data);
                Assert.True(TransactionValidatorService.VerifyTXSize(tx, LedgerIntegrityRules.DefaultMaxTxSizeBytes));
                if (inForce) RefusedWithoutReads(await InABlock(tx), count, "in a block");
                else RefusedAfterReads(await InABlock(tx), InexactUid, "in a block below the height", named);
                // In the pool as a node without the rule would keep it; the builder is this node's choice, so it judges the
                // count at every height and proposes nothing that names too many.
                tx.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(tx);
                var (proposed, reads) = await CountingHeaderReads(TransactionData.ProcessTxPool);
                Assert.DoesNotContain(proposed, t => t.Hash == tx.Hash);
                Assert.Equal(0, reads);
                TransactionData.GetPool().DeleteMany(t => t.Hash == tx.Hash);
            }
        }

        [Fact]
        public async Task BelowTheHeight_ATransactionOverTheCountIsRefusedAtAdmission_AndAcceptedInABlock()
        {
            await Start();
            RuleFromNextBlock(false);
            var limit = PrivateTransactionValidatorService.MaxContractsNamed;
            // A payment whose Data names five contracts nobody made: nothing else refuses it.
            var payment = SignedBy(Minter, NewKey().Address, TransactionType.TX, Naming(null, limit + 1));
            var ((inBlock, inBlockWhy), _) = await InABlock(payment);
            Assert.True(inBlock, inBlockWhy);
            RefusedWithoutReads(await AtAdmission(payment), CountReason(TransactionType.TX, limit), "at admission");
            // Read from the transaction alone: in a block it says nothing of this node's state.
            Assert.False(BlockValidatorService.IsStateCorruptionSignal(CountReason(TransactionType.TX, limit)));

            // Raw submission is admission too: refused and not kept, while the same payment at the count is taken.
            async Task<string?> Raw(VfxTx tx)
            {
                var body = Newtonsoft.Json.Linq.JObject.Parse(JsonConvert.SerializeObject(tx));
                body["Data"] = Newtonsoft.Json.Linq.JToken.Parse(tx.Data!);
                return Newtonsoft.Json.Linq.JObject.Parse(await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(body))["Result"]?.ToString();
            }
            Assert.Equal("Fail", await Raw(payment));
            Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == payment.Hash));
            var atTheCount = SignedBy(Minter, NewKey().Address, TransactionType.TX, Naming(null, limit));
            Assert.Equal("Success", await Raw(atTheCount));
            TransactionData.GetPool().DeleteMany(t => t.Hash == atTheCount.Hash);

            // From the height a block refuses it too.
            RuleFromNextBlock(true);
            RefusedWithoutReads(await InABlock(payment), CountReason(TransactionType.TX, limit), "in a block");
        }

        [Fact]
        public async Task ABlockIsJudgedByItsOwnHeight_NotByThisNodesTip()
        {
            await Start();
            var limit = PrivateTransactionValidatorService.MaxContractsNamed;
            var payment = SignedBy(Minter, NewKey().Address, TransactionType.TX, Naming(null, limit + 1));
            var count = CountReason(TransactionType.TX, limit);

            // The rule starts five blocks above the tip: a block at that height refuses it, though this node's next block is below.
            Globals.TransparentContractsNamedHeight = Tip + 5;
            RefusedWithoutReads(await InABlock(payment, Tip + 5), count, "in a block at the height");
            var ((before, beforeWhy), _) = await InABlock(payment, Tip + 4);
            Assert.True(before, beforeWhy);

            // The rule started at this node's next block: a block below it (a block from before, judged again) takes it.
            Globals.TransparentContractsNamedHeight = Tip + 1;
            var ((older, olderWhy), _) = await InABlock(payment, Tip);
            Assert.True(older, olderWhy);
            RefusedWithoutReads(await InABlock(payment, Tip + 1), count, "in the next block");
        }

        // ── At the count, as a wallet makes them ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TransfersAndWithdrawalRequestsOnAsManyVaultsAsTheyTake_AreAccepted_OnBothSidesOfTheHeight(bool inForce)
        {
            await Start();
            var vaults = new List<(string Uid, string Address, NBitcoin.Script Script)>();
            for (var i = 0; i < VBTCService.MaxMultiTransferInputs; i++)
                vaults.Add(await CreateVault(H1 + 1 + i));
            // One Bitcoin block pays every vault, and the validators report it.
            var bitcoinHeight = _btc.Mine(Pay(null, vaults.Select(v => (v.Script, 500_000L)).ToArray()));
            _btc.MineEmpty(BtcAttestRules.Depth);
            var meta = BtcAttestStore.GetMeta()!;
            var headers = _btc.HeaderHexes(meta.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            var report = Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1))));
            var (reported, reportWhy) = await Verify(report, Tip + 1);
            Assert.True(reported, reportWhy);
            await Apply(Tip + 1, report);
            RuleFromNextBlock(inForce);

            // A multi-vault transfer drawing on 25 vaults, as the wallet builds it (VBTCService.BuildMultiTransferTxData).
            var stranger = NewKey().Address;
            const decimal each = 0.0005M;
            var transfer = SignedBy(Minter, stranger, TransactionType.VBTC_V2_TRANSFER,
                VBTCService.BuildMultiTransferTxData(Minter.Address, stranger, each * vaults.Count,
                    vaults.Select(v => new VerifiedXCore.Bitcoin.Models.VBTCV2MultiTransferInput { SCUID = v.Uid, Amount = each }).ToList()));
            Assert.Equal(VBTCService.MaxMultiTransferInputs, LedgerIntegrityRules.ReferencedContractUids(transfer, anyValue: true).Count);
            AcceptedInABlockAndAtAdmission(await Verify(transfer, Tip + 1), await TransactionValidatorService.VerifyTX(transfer), "the transfer");

            // A multi-vault withdrawal request drawing on 10, as the wallet builds it (VBTCService.BuildMultiWithdrawalTxData).
            var shares = vaults.Take(VBTCService.MaxMultiWithdrawalInputs).ToList();
            const decimal share = 0.001M;
            var request = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                VBTCService.BuildMultiWithdrawalTxData(Minter.Address, BtcDest, share * shares.Count, 10,
                    shares.Select(v => new VerifiedXCore.Bitcoin.Models.VBTCV2MultiWithdrawalInput { SCUID = v.Uid, Amount = share }).ToList(),
                    Guid.NewGuid().ToString("N")));
            Assert.Equal(VBTCService.MaxMultiWithdrawalInputs, LedgerIntegrityRules.ReferencedContractUids(request, anyValue: true).Count);
            AcceptedInABlockAndAtAdmission(await Verify(request, Tip + 1), await TransactionValidatorService.VerifyTX(request), "the withdrawal request");

            // And a single-vault transfer.
            var single = SignedBy(Minter, stranger, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vaults[0].Uid, FromAddress = Minter.Address, ToAddress = stranger, Amount = each });
            AcceptedInABlockAndAtAdmission(await Verify(single, Tip + 1), await TransactionValidatorService.VerifyTX(single), "the single transfer");
        }
    }
}
