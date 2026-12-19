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
    /// From Globals.TransparentContractsNamedHeight a transaction that is neither private nor an attestation names no more
    /// contracts than its kind does when a wallet makes it: a multi-vault transfer 25, a multi-vault withdrawal request 10,
    /// every other kind 4. The count is taken before the exactness rule looks up each contract, which comes before the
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

        private static string CountReason(TransactionType type, int limit) => $"A {type} transaction names at most {limit} contracts.";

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

        /// <summary>The contract headers <paramref name="work"/> reads.</summary>
        private static async Task<(T Result, int Reads)> CountingHeaderReads<T>(Func<Task<T>> work)
        {
            var reads = 0;
            var prior = SmartContractStateTrei.HeaderReadForTests;
            SmartContractStateTrei.HeaderReadForTests = _ => System.Threading.Interlocked.Increment(ref reads);
            try { return (await work(), reads); }
            finally { SmartContractStateTrei.HeaderReadForTests = prior; }
        }

        /// <summary>Block validation's and admission's verdicts on <paramref name="tx"/>, each with the contract headers it read.</summary>
        private static async Task<((bool Ok, string Why) Verdict, int Reads)[]> Judged(VfxTx tx) => new[]
        {
            await CountingHeaderReads(() => Verify(tx, Tip + 1)),
            await CountingHeaderReads(async () => { var (ok, why) = await TransactionValidatorService.VerifyTX(tx); return (ok, why); }),
        };

        /// <summary>Refused for <paramref name="because"/> in a block and at admission, without one contract header read.</summary>
        private static async Task RefusedWithoutHeaderReads(VfxTx tx, string because)
        {
            foreach (var ((ok, why), reads) in await Judged(tx))
            {
                Assert.False(ok, $"accepted; expected: {because}");
                Assert.Contains(because, why);
                Assert.Equal(0, reads);
            }
        }

        /// <summary>Refused for <paramref name="because"/> in a block and at admission, after at least <paramref name="atLeast"/> header reads.</summary>
        private static async Task RefusedAfterHeaderReads(VfxTx tx, string because, int atLeast = 1)
        {
            foreach (var ((ok, why), reads) in await Judged(tx))
            {
                Assert.False(ok, $"accepted; expected: {because}");
                Assert.Contains(because, why);
                Assert.True(reads >= atLeast, $"{reads} header reads, expected at least {atLeast}");
            }
        }

        private static void AcceptedInABlockAndAtAdmission((bool Ok, string Why) inBlock, (bool Ok, string Why) admitted, string what)
        {
            Assert.True(inBlock.Ok, $"{what} in a block: {inBlock.Why}");
            Assert.True(admitted.Ok, $"{what} at admission: {admitted.Why}");
        }

        // ── Over the count ──────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task FromTheHeight_ATransactionFromAnAccountNamingAThousandMadeUpContracts_IsRefusedForTheCount_BeforeAnyIsLookedUp()
        {
            await Start();
            await CreateVault(H1 + 1);
            const int named = 1_100;
            // Within the size cap, from a sender with an account, with a nonce the account does not have: refused without a fee.
            var tx = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_TRANSFER, Naming(null, named), nonce: 7);
            Assert.Equal(named, LedgerIntegrityRules.ReferencedContractUids(tx, anyValue: true).Count);
            Assert.True(TransactionValidatorService.VerifyTXSize(tx, LedgerIntegrityRules.DefaultMaxTxSizeBytes));
            Assert.NotNull(StateData.GetSpecificAccountStateTrei(Minter.Address));

            // Below the height every one of them is looked up before the transaction is refused for something else.
            RuleFromNextBlock(false);
            foreach (var ((ok, why), reads) in await Judged(tx))
            {
                Assert.False(ok);
                Assert.DoesNotContain(TooMany, why);
                Assert.True(reads >= named, $"{reads} header reads below the height: {why}");
            }

            // From the height: refused for the count, not one read.
            RuleFromNextBlock(true);
            await RefusedWithoutHeaderReads(tx, CountReason(TransactionType.VBTC_V2_TRANSFER, VBTCService.MaxMultiTransferInputs));
        }

        [Fact]
        public async Task FromTheHeight_EachKindIsRefusedOneContractOverItsCount_AndJudgedAsBeforeAtIt()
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
                var atTheCount = SignedBy(Minter, Minter.Address, type, Naming(misspelt, limit - 1));
                var overTheCount = SignedBy(Minter, Minter.Address, type, Naming(misspelt, limit));
                Assert.Equal(limit, LedgerIntegrityRules.ReferencedContractUids(atTheCount, anyValue: true).Count);

                RuleFromNextBlock(true);
                await RefusedWithoutHeaderReads(overTheCount, CountReason(type, limit));
                await RefusedAfterHeaderReads(atTheCount, InexactUid);

                // Below the height the count is not judged.
                RuleFromNextBlock(false);
                await RefusedAfterHeaderReads(overTheCount, InexactUid);
            }
        }

        [Fact]
        public async Task FromTheHeight_ContractFieldsThatAreNotText_AreCountedToo()
        {
            await Start();
            RuleFromNextBlock(true);
            var limit = PrivateTransactionValidatorService.MaxContractsNamed;
            // Numbers, objects and differently cased names: each a contract field, though the lookups by name pass over all but text.
            var data = new
            {
                Function = "Transfer()",
                Entries = Enumerable.Range(1, limit).Select(i => (object)new { scuid = i })
                    .Append(new { ContractUid = new { Id = "x" } }).ToArray(),
            };
            var tx = SignedBy(Minter, Minter.Address, TransactionType.NFT_TX, data);
            Assert.Empty(LedgerIntegrityRules.ReferencedContractUids(tx));
            await RefusedWithoutHeaderReads(tx, CountReason(TransactionType.NFT_TX, limit));
        }

        [Fact]
        public async Task FromTheHeight_TheBlockBuilderLeavesOutATransactionOverTheCount_WithoutLookingUpItsContracts()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            const int named = 1_100;
            // Made-up contracts, then the vault under another spelling: the builder judges it (its nonce and fee are right),
            // and below the height looks up every one before the last is refused for its spelling.
            var data = new
            {
                Function = "Transfer()",
                Entries = Enumerable.Range(0, named - 1).Select(i => new { SCUID = $"{i:x}:1" }).Append(new { SCUID = vault.Uid.ToUpperInvariant() }).ToArray(),
            };

            foreach (var inForce in new[] { false, true })
            {
                RuleFromNextBlock(inForce);
                var tx = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_TRANSFER, data);
                var (inBlock, why) = await Verify(tx, Tip + 1);
                Assert.Contains(inForce ? CountReason(TransactionType.VBTC_V2_TRANSFER, VBTCService.MaxMultiTransferInputs) : InexactUid, why);
                Assert.True(TransactionValidatorService.VerifyTXSize(tx, LedgerIntegrityRules.DefaultMaxTxSizeBytes));
                // In the pool as admission rates it (taken in before the height, or by a node without the rule).
                tx.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(tx);
                var (proposed, reads) = await CountingHeaderReads(TransactionData.ProcessTxPool);
                Assert.DoesNotContain(proposed, t => t.Hash == tx.Hash);
                TransactionData.GetPool().DeleteMany(t => t.Hash == tx.Hash);
                if (inForce) Assert.Equal(0, reads);
                else Assert.True(reads >= named, $"{reads} header reads below the height");
            }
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
