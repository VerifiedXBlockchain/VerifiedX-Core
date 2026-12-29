using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// NEW-28 (owner decision): legacy V1 vBTC (arbiter tokenization) is retired with this release and its balances are
    /// frozen. From Globals.VbtcV1RetirementHeight the chain refuses V1 withdrawals, the V1-only ledger functions, anything
    /// that names an existing V1 contract, and a new V1 contract; vBTC V2 and ordinary contracts are unaffected, and
    /// history below the height validates as before. The wallet refuses the V1 routes at once and arbiter mode is off.
    /// Found while tracing replay errors: V1 withdrawal records are never marked complete (TokenizedWithdrawals has no Id,
    /// so the update is refused) - left as is, since V1 is closed rather than repaired.
    /// </summary>
    [Collection("DbContextSequential")]
    public class NEW28_VbtcV1RetirementTests : IDisposable
    {
        private const string V1 = "1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a:1736000000";
        private const string V2 = "2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b:1790700000";
        private const string Nft = "3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c:1790700001";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _gate = Globals.VbtcV1RetirementHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _other = NewKey();

        public NEW28_VbtcV1RetirementTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"new28_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = _gate + 10 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 100M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _other.Address, Balance = 100M, Nonce = 0 });

            Save(V1, V1Body(V1));
            Save(V2, V2Body(V2));
            Save(Nft, VbtcTestContracts.BuildContractData(Nft, _owner.Address, null, name: "Plain"));
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private void Save(string uid, string body) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = uid, ContractData = body, MinterAddress = _owner.Address, OwnerAddress = _owner.Address,
        });

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static SmartContractFeatures V1Feature() => new SmartContractFeatures
        {
            FeatureName = FeatureName.Tokenization,
            // As the writer takes it (the V1 wallet passed the feature as JSON).
            FeatureFeatures = Newtonsoft.Json.Linq.JObject.FromObject(new TokenizationFeature
            {
                AssetName = "Bitcoin", AssetTicker = "BTC", DepositAddress = "bc1qarbitermultisigdepositaddress000000000000000",
                PublicKeyProofs = "[]", ImageBase = "default",
            }),
        };

        private static SmartContractFeatures V2Feature(string uid) => new SmartContractFeatures
        {
            FeatureName = FeatureName.TokenizationV2,
            FeatureFeatures = new TokenizationV2Feature
            {
                AssetName = "vBTC", AssetTicker = "vBTC", DepositAddress = "bc1pvaultaddress000000000000000000000000000000000000000000", Version = 2,
                ValidatorAddressesSnapshot = new List<string> { "xValidator1" }, FrostGroupPublicKey = "02" + new string('a', 64),
                RequiredThreshold = 51, DKGProof = "proof", ProofBlockHeight = 1, CeremonyId = uid, ImageBase = "default",
            },
        };

        private string V1Body(string uid) => VbtcTestContracts.BuildContractData(uid, _owner.Address, new List<SmartContractFeatures> { V1Feature() }, name: "vBTC Token");
        private string V2Body(string uid) => VbtcTestContracts.BuildContractData(uid, _owner.Address, new List<SmartContractFeatures> { V2Feature(uid) }, name: "vBTC");

        private Transaction Tx(object data, TransactionType type, string? to = null)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = to ?? _other.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = type, Data = JsonConvert.SerializeObject(data),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SameContractPayments_OneFullCheckSufficesForTheCurrentProposal(bool burn)
        {
            var (oldHeight, oldCheck) = (Globals.VaultBurnRuleHeight, TransactionData.FullCheckingForTests);
            try
            {
                Globals.VaultBurnRuleHeight = 1;
                var checks = 0;
                var facts = new List<CandidateFacts>();
                var uid = burn ? V2 : V1;
                var function = burn ? "Burn()" : "TokenTransfer()";
                foreach (var sender in new[] { _owner, _other })
                {
                    var tx = Tx(new { Function = function, ContractUID = uid }, TransactionType.TX);
                    tx.FromAddress = sender.Address;
                    tx.ToAddress = sender.Address == _owner.Address ? _other.Address : _owner.Address;
                    tx.Amount = 1.0M;
                    tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
                    tx.Build();
                    tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
                    var why = burn ? LedgerIntegrityRules.VaultNotBurned(tx, _gate + 11) : LedgerIntegrityRules.VbtcV1Frozen(tx, _gate + 11);
                    Assert.NotNull(why);
                    Assert.Equal((false, why), await VerifiedXCore.Services.TransactionValidatorService.VerifyTX(tx));
                    tx.TransactionRating = TransactionRating.A;
                    Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));
                    MempoolEvictionUtility.NoteInserted(tx);
                    facts.Add(CandidateFacts.Of(tx));
                }
                TransactionData.FullCheckingForTests = _ => checks++;
                Assert.Empty(await TransactionData.ProcessTxPool());
                Assert.Empty(TransactionData.GetPool().FindAll());
                Assert.Equal(1, checks);
                // Removal can be deferred. Even the original facts must not retain a shared refusal.
                Assert.All(facts, f => Assert.Null(f.DeadAtThisTip()));
            }
            finally
            {
                (Globals.VaultBurnRuleHeight, TransactionData.FullCheckingForTests) = (oldHeight, oldCheck);
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        [Fact]
        public async Task StoredV1_MintPaymentsNeedOneFullCheckEvenBeforeTypeDefinedFields()
        {
            var (priorHeight, priorCheck, priorRead) = (Globals.TypeDefinedFieldsHeight, TransactionData.FullCheckingForTests, SmartContractStateTrei.HeaderReadForTests);
            try
            {
                Globals.TypeDefinedFieldsHeight = long.MaxValue;
                var checks = 0;
                var headers = 0;
                foreach (var sender in new[] { _owner, _other })
                {
                    var tx = Tx(new { Function = "Mint()", ContractUID = V1 }, TransactionType.TX);
                    tx.FromAddress = sender.Address;
                    tx.ToAddress = sender.Address == _owner.Address ? _other.Address : _owner.Address;
                    tx.Amount = 1.0M;
                    tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
                    tx.Build();
                    tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
                    Assert.Equal((false, LedgerIntegrityRules.VbtcV1RetiredMessage), await TransactionValidatorService.VerifyTX(tx));
                    Assert.Equal((false, LedgerIntegrityRules.VbtcV1RetiredMessage), await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: _gate + 11));
                    tx.TransactionRating = TransactionRating.A;
                    Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));
                    MempoolEvictionUtility.NoteInserted(tx);
                }
                TransactionData.FullCheckingForTests = _ => checks++;
                SmartContractStateTrei.HeaderReadForTests = uid => { if (uid == V1) headers++; };
                Assert.Empty(await TransactionData.ProcessTxPool());
                Assert.Empty(TransactionData.GetPool().FindAll());
                Assert.Equal(1, checks);
                Assert.Equal(1, headers);
            }
            finally
            {
                (Globals.TypeDefinedFieldsHeight, TransactionData.FullCheckingForTests, SmartContractStateTrei.HeaderReadForTests) = (priorHeight, priorCheck, priorRead);
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        [Fact]
        public async Task StoredV1_OnlyTheMatchingHeaderAndFinalVerdictCanRetireAnotherPayment()
        {
            var prior = Globals.TypeDefinedFieldsHeight;
            try
            {
                Globals.TypeDefinedFieldsHeight = long.MaxValue;
                var height = Globals.LastBlock.Height + 1;
                var proposal = new ProposalPrecheck(height);
                const string fresh = "4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d:1790700002";
                var submitted = Tx(new { Function = "Mint()", ContractUID = fresh, Data = V1Body(fresh) }, TransactionType.TX);
                var mint = Tx(new { Function = "Mint()", ContractUID = V1 }, TransactionType.TX);
                foreach (var tx in new[] { submitted, mint })
                {
                    tx.Amount = 1.0M;
                    tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
                    tx.Build();
                    tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
                }
                var refusal = LedgerIntegrityRules.VbtcV1RetiredMessage;
                var receipts = new ProposalReceipts(100);
                Assert.Equal(refusal, LedgerIntegrityRules.VbtcV1Creation(submitted, height));
                Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(submitted, height, out var absent));
                Assert.Null(absent);
                proposal.CheckedPayment(submitted, refusal, absent);
                Assert.Null(proposal.PaymentRefusal(CandidateFacts.Of(Tx(new { ContractUID = fresh }, TransactionType.TX))));

                Assert.Equal((false, refusal), await TransactionValidatorService.VerifyTX(mint, proposalReceipts: receipts));
                Assert.Equal(V1, receipts.FrozenPaymentUid);
                proposal.CheckedPayment(mint, refusal, Nft);
                proposal.CheckedPayment(mint, "read allowance", receipts.FrozenPaymentUid);
                var other = CandidateFacts.Of(Tx(new { Function = "TokenTransfer()", ContractUID = V1 }, TransactionType.TX));
                Assert.Null(proposal.PaymentRefusal(other));
                var before = new ProposalPrecheck(_gate - 1);
                before.CheckedPayment(mint, refusal, receipts.FrozenPaymentUid);
                Assert.Null(before.PaymentRefusal(other));
                proposal.CheckedPayment(mint, refusal, receipts.FrozenPaymentUid);
                Assert.Equal(refusal, proposal.PaymentRefusal(other));
                Assert.Null(new ProposalPrecheck(height).PaymentRefusal(other));
                Globals.LastBlock = new Block { Height = height };
                Assert.Null(proposal.PaymentRefusal(other));
            }
            finally { Globals.TypeDefinedFieldsHeight = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SameContractPayments_ARefusalIsLimitedToItsRuleAndThisTip(bool burn)
        {
            var height = Globals.LastBlock.Height + 1;
            var proposal = new ProposalPrecheck(height);
            var uid = burn ? V2 : V1;
            Transaction Payment(string function, string id) => Tx(new { Function = function, ContractUID = id }, TransactionType.TX);
            var call = burn ? "Burn()" : "TokenTransfer()";
            var payment = Payment(call, uid);
            var facts = CandidateFacts.Of(payment);
            var why = burn ? LedgerIntegrityRules.VaultBurnRefusal : LedgerIntegrityRules.VbtcV1RetiredMessage;
            proposal.CheckedPayment(Payment("Mint()", uid), LedgerIntegrityRules.VbtcV1RetiredMessage);
            proposal.CheckedPayment(Payment("TransferCoin()", uid), LedgerIntegrityRules.VbtcV1RetiredMessage);
            proposal.CheckedPayment(payment, "unrelated refusal");
            Assert.Null(proposal.PaymentRefusal(facts));
            proposal.CheckedPayment(payment, why);
            Assert.Equal(why, proposal.PaymentRefusal(facts));
            Assert.Null(proposal.PaymentRefusal(CandidateFacts.Of(Payment(call, Nft))));
            if (burn) Assert.Null(proposal.PaymentRefusal(CandidateFacts.Of(Payment("TokenTransfer()", uid))));
            Assert.Null(new ProposalPrecheck(height).PaymentRefusal(facts));
            Globals.LastBlock = new Block { Height = height };
            Assert.Null(proposal.PaymentRefusal(facts));
        }

        // Every V1 action the wallet or an arbiter emitted, in the shapes they emit.
        public static IEnumerable<object[]> V1Actions()
        {
            yield return new object[] { "TransferCoin", TransactionType.TKNZ_TX };
            yield return new object[] { "TransferCoinMulti", TransactionType.TKNZ_TX };
            yield return new object[] { "WithdrawalRequest", TransactionType.TKNZ_WD_ARB };
            yield return new object[] { "WithdrawalComplete", TransactionType.TKNZ_WD_OWNER };
            yield return new object[] { "OwnershipTransfer", TransactionType.TKNZ_TX };
            yield return new object[] { "Sale", TransactionType.NFT_SALE };
            yield return new object[] { "Burn", TransactionType.TKNZ_BURN };
        }

        private Transaction V1Action(string kind, TransactionType type) => kind switch
        {
            "TransferCoin" => Tx(new[] { new { Function = "TransferCoin()", ContractUID = V1, Amount = 0.5M } }, type),
            "TransferCoinMulti" => Tx(new { Function = "TransferCoinMulti()", Inputs = new[] { new { SCUID = V1, FromAddress = _owner.Address, Amount = 0.5M, Signature = "sig" } }, Amount = 0.5M, SignatureInput = "x" }, type),
            "WithdrawalRequest" => Tx(new { Function = "TokenizedWithdrawalRequest()", ContractUID = V1, TokenizedWithdrawal = new TokenizedWithdrawals { RequestorAddress = _other.Address, OriginalUniqueId = "u1", SmartContractUID = V1, Amount = 0.1M } }, type),
            "WithdrawalComplete" => Tx(new { Function = "TokenizedWithdrawalComplete()", ContractUID = V1, UniqueId = "u1", TransactionHash = "btctx" }, type, "TW_Base"),
            "OwnershipTransfer" => Tx(new[] { new { Function = "Transfer()", ContractUID = V1, ToAddress = _other.Address, Data = V1Body(V1) } }, type),
            "Sale" => Tx(new { Function = "Sale_Start()", ContractUID = V1, NextOwner = _other.Address, SoldFor = 1.0M }, type),
            "Burn" => Tx(new[] { new { Function = "Burn()", ContractUID = V1, FromAddress = _owner.Address } }, type),
            _ => throw new ArgumentException(kind),
        };

        [Fact]
        public void TheDefinition_V1IsTheTokenizationFeatureWithoutTokenizationV2()
        {
            Assert.True(VBTCService.IsVbtcV1Contract(SmartContractStateTrei.GetSmartContractState(V1)));
            Assert.False(VBTCService.IsVbtcV1Contract(SmartContractStateTrei.GetSmartContractState(V2)));
            Assert.False(VBTCService.IsVbtcV1Contract(SmartContractStateTrei.GetSmartContractState(Nft)));
            Assert.False(VBTCService.IsVbtcV1Contract(null));
            Assert.False(VBTCService.DeclaresVbtcV1(new SmartContractMain { Features = new List<SmartContractFeatures> { V1Feature(), V2Feature(V2) } }));
            Assert.True(VBTCService.DeclaresVbtcV1(new SmartContractMain { Features = new List<SmartContractFeatures> { V1Feature() } }));
        }

        /// <summary>
        /// C-202 spin-off: a V1 contract whose decompile failed for a reason of this node (its disk) was answered "not a V1
        /// contract", so from the retirement height a transaction naming it passed the freeze on this node alone. The fault
        /// is passed on, as for V2 (the block is not taken now); code that fails on every node is still "not V1".
        /// </summary>
        [Fact]
        public void AV1ContractWhoseDecompileFailsOnThisNodesDisk_IsNotTakenForAnotherContract()
        {
            var body = SmartContractStateTrei.GetSmartContractState(V1)!.ContractData;
            var uid = Guid.NewGuid().ToString("N") + ":1736000001";                    // not in the decompile cache
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = _owner.Address, OwnerAddress = _owner.Address });
            var transfer = Tx(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = _other.Address, Data = V1Body(uid) } }, TransactionType.TKNZ_TX);
            try
            {
                SmartContractMain.DecompileForTests = text =>
                {
                    if (text == body) throw new System.Reflection.TargetInvocationException(new UnauthorizedAccessException("Access to the path 'Submissions' is denied."));
                };
                Assert.ThrowsAny<Exception>(() => LedgerIntegrityRules.VbtcV1Frozen(transfer, _gate));    // not "not V1"

                SmartContractMain.DecompileForTests = text => { if (text == body) throw new FormatException("not base64"); };
                Assert.False(VBTCService.IsVbtcV1Contract(new SmartContractStateTrei { SmartContractUID = uid + "x", ContractData = body }));
            }
            finally { SmartContractMain.DecompileForTests = null; }
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, LedgerIntegrityRules.VbtcV1Frozen(transfer, _gate));
        }

        [Theory]
        [MemberData(nameof(V1Actions))]
        public async Task AtTheRetirementHeight_EveryV1ActionIsRefused_InABlockAndAtAdmission(string kind, TransactionType type)
        {
            var tx = V1Action(kind, type);
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, LedgerIntegrityRules.VbtcV1Frozen(tx, _gate));

            var inBlock = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, _gate);
            Assert.False(inBlock.Item1);
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, inBlock.Item2);

            var admission = await TransactionValidatorService.VerifyTX(tx);   // tip + 1 is past the height
            Assert.False(admission.Item1);
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, admission.Item2);
        }

        [Theory]
        [MemberData(nameof(V1Actions))]
        public async Task BelowTheRetirementHeight_HistoryIsUntouched(string kind, TransactionType type)
        {
            var tx = V1Action(kind, type);
            Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(tx, _gate - 1));
            var inBlock = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, _gate - 1);
            Assert.NotEqual(LedgerIntegrityRules.VbtcV1RetiredMessage, inBlock.Item2);   // other rules may still apply
        }

        /// <summary>
        /// Below the retirement height a V1 coin transfer is judged from the chain's contract alone: the same verdict whether this
        /// node's wallet holds no copy of the contract, a whole copy, or one that keeps no texts.
        /// </summary>
        [Theory]
        [InlineData("TransferCoin")]
        [InlineData("TransferCoinMulti")]
        public async Task BelowTheRetirementHeight_ACoinTransfersVerdict_DoesNotDependOnTheWalletsCopy(string kind)
        {
            const string signatureInput = "an input signed by its holder";
            var tx = kind == "TransferCoin" ? V1Action(kind, TransactionType.TKNZ_TX)
                : Tx(new { Function = "TransferCoinMulti()", Inputs = new[] { new { SCUID = V1, FromAddress = _owner.Address, Amount = 0.5M,
                    Signature = VerifiedXCore.Services.SignatureService.CreateSignature(signatureInput + _other.Address + _owner.Address, _owner.Key, _owner.Pub) } },
                    Amount = 0.5M, SignatureInput = signatureInput }, TransactionType.TKNZ_TX);
            async Task<string> Verdict()
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, _gate - 1);
                return $"{ok} {why}";
            }

            var absent = await Verdict();
            var whole = SmartContractMain.GenerateSmartContractInMemory(V1Body(V1));
            SmartContractMain.SmartContractData.SaveSmartContract(whole, null);
            var withWholeCopy = await Verdict();
            SmartContractMain.SmartContractData.DeleteSmartContract(V1);
            var reduced = new SmartContractMain { SmartContractUID = V1, Name = "vBTC Token", MinterAddress = _owner.Address, IsPublished = true };
            typeof(SmartContractMain).GetProperty("TextsOnChain")?.SetValue(reduced, true);
            SmartContractMain.SmartContractData.SaveSmartContract(reduced, null); // a copy without texts or features
            var withReducedCopy = await Verdict();

            Assert.Equal("True Transaction has been verified.", absent); // the valid transfer is taken, and alike with every copy
            Assert.Equal(absent, withWholeCopy);
            Assert.Equal(absent, withReducedCopy);
        }

        [Fact]
        public async Task AtTheRetirementHeight_ANewV1ContractIsRefused()
        {
            const string fresh = "4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d:1790700002";
            var mint = Tx(new[] { new { Function = "Mint()", ContractUID = fresh, Data = V1Body(fresh) } }, TransactionType.TKNZ_MINT, _owner.Address);
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, LedgerIntegrityRules.VbtcV1Creation(mint, _gate));
            Assert.Null(LedgerIntegrityRules.VbtcV1Creation(mint, _gate - 1));

            var inBlock = await TransactionValidatorService.VerifyTX(mint, false, true, false, null, false, _gate);
            Assert.False(inBlock.Item1);
            Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, inBlock.Item2);
        }

        [Fact]
        public void VbtcV2AndOrdinaryContracts_AreUnaffected()
        {
            // V2 vault ownership transfers use TKNZ_TX and V2 mints may use TKNZ_MINT: the rule keys on the contract.
            var v2Transfer = Tx(new[] { new { Function = "Transfer()", ContractUID = V2, ToAddress = _other.Address, Data = V2Body(V2) } }, TransactionType.TKNZ_TX);
            var v2Send = Tx(new[] { new { Function = "TransferVBTCV2()", ContractUID = V2, Amount = 0.5M } }, TransactionType.VBTC_V2_TRANSFER);
            var nftTransfer = Tx(new[] { new { Function = "Transfer()", ContractUID = Nft, ToAddress = _other.Address, Data = "x" } }, TransactionType.NFT_TX);
            var nftSale = Tx(new { Function = "Sale_Start()", ContractUID = Nft, NextOwner = _other.Address, SoldFor = 1.0M }, TransactionType.NFT_SALE);
            var plainSend = Tx(new { Note = "hi" }, TransactionType.TX);
            foreach (var tx in new[] { v2Transfer, v2Send, nftTransfer, nftSale, plainSend })
                Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(tx, _gate + 1000));

            const string freshV2 = "5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e:1790700003";
            const string freshNft = "6f6f6f6f6f6f6f6f6f6f6f6f6f6f6f6f:1790700004";
            Assert.Null(LedgerIntegrityRules.VbtcV1Creation(Tx(new[] { new { Function = "Mint()", ContractUID = freshV2, Data = V2Body(freshV2) } }, TransactionType.TKNZ_MINT, _owner.Address), _gate));
            Assert.Null(LedgerIntegrityRules.VbtcV1Creation(Tx(new[] { new { Function = "Mint()", ContractUID = freshNft, Data = VbtcTestContracts.BuildContractData(freshNft, _owner.Address, null) } }, TransactionType.NFT_MINT, _owner.Address), _gate));
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheRetirementUsesTheReleaseActivationHeight()
        {
            Assert.Equal(Globals.VbtcV2DkgAttestationHeight, Globals.VbtcV1RetirementHeight);
            var root = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
            var heights = File.ReadAllText(Path.Combine(root, "VerifiedXCore", "GlobalsNetworkHeights.cs")); // the one place per-network heights are set
            Assert.Contains("Globals.VbtcV1RetirementHeight = Globals.IsTestNet ? 1 : Globals.VbtcV1RetirementHeight;", heights);
        }

        // ── wallet side: refused at once, no height ──

        [Fact]
        public async Task Wallet_V1RoutesRefuse()
        {
            Assert.True(TokenizationService.V1Retired);
            Assert.Contains(TokenizationService.V1RetiredMessage, await TokenizationService.TransferCoin(new BTCTokenizeTransaction()));
            Assert.Contains(TokenizationService.V1RetiredMessage, await TokenizationService.TransferCoinMulti(new BTCTokenizeTransactionMulti()));
            Assert.Contains(TokenizationService.V1RetiredMessage, await TokenizationService.TransferOwnership(V1, _other.Address));
            Assert.Contains(TokenizationService.V1RetiredMessage, await TokenizationService.WithdrawalCoin(_owner.Address, "bc1qx", V1, 0.1M));
            Assert.Contains(TokenizationService.V1RetiredMessage, await TokenizationService.WithdrawalCoin(_owner.Address, "bc1qx", V1, 0.1M, 1, "u", "s", false));
            Assert.Equal((false, TokenizationService.V1RetiredMessage), await TokenizationService.CreateTokenizationSmartContract(new SmartContractMain()));
            Assert.Equal((false, TokenizationService.V1RetiredMessage), await TokenizationService.MintSmartContract(V1));
            Assert.Null(await TokenizationService.CreateTokenizationScMain(_owner.Address, "default", "bc1q", "[]"));
            var request = await TokenizationService.CreateTokenizedWithdrawal(new TokenizedWithdrawals(), _owner.Address, _other.Address, new Account(), V1);
            Assert.Null(request.Item1);
            var complete = await TokenizationService.CompleteTokenizedWithdrawal(_owner.Address, new Account(), V1, "btctx", "u1");
            Assert.Null(complete.Item1);
            // No V1 deposit address is fetched from arbiters any more.
            Assert.Equal(("FAIL", TokenizationService.V1RetiredMessage), await ArbiterService.GetTokenizationDetails(_owner.Address, V1));
        }

        [Fact]
        public void ArbiterModeDoesNotStart()
        {
            var priorValidator = Globals.ValidatorAddress;
            var priorArbiters = Globals.Arbiters;
            var priorIsArbiter = Globals.IsArbiter;
            try
            {
                // A validator listed as an arbiter, with its account in this wallet: the old check turned arbiter mode on.
                var account = AccountData.CreateNewAccount(skipSave: true);
                AccountData.GetAccounts().Insert(account);
                Globals.ValidatorAddress = account.Address;
                Globals.Arbiters = new List<VerifiedXCore.Models.Arbiter> { new VerifiedXCore.Models.Arbiter { Address = account.Address } };
                Globals.IsArbiter = false;
                StartupService.ArbiterCheck();
                Assert.False(Globals.IsArbiter);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.Arbiters = priorArbiters;
                Globals.IsArbiter = priorIsArbiter;
            }
        }

        // ── the answer is kept with the height it was read at ──

        /// <summary>
        /// A contract that declares the V1 Tokenization feature and evolves with the chain's height, whose code fails when
        /// it is handed <paramref name="failsAt"/>: read at that height it is no V1 contract (its code does not run), read
        /// at any other it is one.
        /// </summary>
        private string HeightDependentV1(string uid, long failsAt)
        {
            var evolving = new SmartContractFeatures
            {
                FeatureName = FeatureName.Evolving,
                FeatureFeatures = Newtonsoft.Json.Linq.JArray.FromObject(new[]
                {
                    new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first", IsDynamic = true, EvolveBlockHeight = 1 },
                    new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second", IsDynamic = true, EvolveBlockHeight = 2 },
                }),
            };
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, _owner.Address, new List<SmartContractFeatures> { evolving, V1Feature() }, name: "Evolving"));
            const string head = "function DynamicEvolve(evoDate : int, evoBlock : int) : int";
            var at = source.IndexOf(head, StringComparison.Ordinal);
            Assert.True(at >= 0);
            at = source.IndexOf('{', at) + 1;
            source = source.Insert(at, Environment.NewLine + "   var fails = 1 / (evoBlock - " + failsAt + ")" + Environment.NewLine);
            // Written by hand, as anyone can: the conversions the writer's evolve functions use are not timeless built-ins.
            source = System.Text.RegularExpressions.Regex.Replace(source, @"\bstring\(\w+\)", "\"0\"");
            source = System.Text.RegularExpressions.Regex.Replace(source, @"\bint\(\w+\)", "0");
            var body = NEW29_ContractCodeTests.Body(source);
            Assert.Null(LedgerIntegrityRules.NotTimelessBecause(body));
            Save(uid, body);
            return body;
        }

        /// <summary>
        /// A node read a contract at its own tip while judging a transaction that was then refused, and kept the answer.
        /// Later, judging a block, it answered from what it had kept instead of reading the contract at the block's height
        /// as every other node did, so it alone refused the block. The answer is kept with the height it was read at, and
        /// a block is judged by the contract as it reads at the block's height, whatever this node judged before.
        /// </summary>
        [Fact]
        public async Task ARefusedTransaction_DoesNotChangeHowALaterBlockReadsTheContract()
        {
            var priorRule = Globals.PathAuditRulesHeight;
            Globals.PathAuditRulesHeight = _gate; // in a block the contract is handed the block before it
            try
            {
                var uid = Guid.NewGuid().ToString("N") + ":1790700005";
                var block = Globals.LastBlock.Height + 10;                                    // read at the block before it
                var body = HeightDependentV1(uid, failsAt: block - 1);
                var transfer = Tx(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = _other.Address, Data = body } }, TransactionType.TKNZ_TX);
                var blockTime = TimeUtil.GetTime();

                // Every node reading the block: at the block's height the contract is no V1 contract.
                var before = await TransactionValidatorService.VerifyTX(transfer, false, true, false, null, false, block, blockTime);
                Assert.True(before.Item1, before.Item2);

                // This node is sent the transaction now: at its tip the contract reads as V1, and the transaction is refused.
                var admission = await TransactionValidatorService.VerifyTX(transfer);
                Assert.False(admission.Item1);
                Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, admission.Item2);

                // The block reads as it did before, live and in a download.
                Assert.Equal(before, await TransactionValidatorService.VerifyTX(transfer, false, true, false, null, false, block, blockTime));
                Assert.Equal(before, await TransactionValidatorService.VerifyTX(transfer, true, true, false, null, false, block, blockTime));

                // A block at a height where the contract reads as V1 still refuses it.
                var atTip = await TransactionValidatorService.VerifyTX(transfer, false, true, false, null, false, Globals.LastBlock.Height + 1, blockTime);
                Assert.False(atTip.Item1);
                Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, atTip.Item2);
            }
            finally { Globals.PathAuditRulesHeight = priorRule; }
        }

        /// <summary>
        /// Code that failed three times in a row is not run again for a while, and is answered "not V1" meanwhile. Code that
        /// fails only at some heights was held at every height, so a node that had judged it at a height where it fails
        /// answered a block at another height differently from a node that had not. The failure is held for the height it
        /// was read at only: a block at another height is judged by the code as it reads there, on every node.
        /// </summary>
        [Fact]
        public async Task AFailureHeldAtOneHeight_DoesNotDecideABlockAtAnother()
        {
            var priorRule = Globals.PathAuditRulesHeight;
            var priorClock = VBTCService.DecompileClockMs;
            Globals.PathAuditRulesHeight = _gate; // in a block the contract is handed the block before it
            VBTCService.DecompileClockMs = () => 5_000_000; // the three failures fall within one hold
            try
            {
                var uid = Guid.NewGuid().ToString("N") + ":1790700006";
                var tip = Globals.LastBlock.Height;
                var body = HeightDependentV1(uid, failsAt: tip);                              // fails where admission reads it
                var transfer = Tx(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = _other.Address, Data = body } }, TransactionType.TKNZ_TX);
                var blockTime = TimeUtil.GetTime();
                var reads = 0;
                SmartContractMain.DecompileForTests = text => { if (text == body) reads++; };

                // Three transactions judged at this node's tip: the code fails each time, and the failure is now held.
                for (var i = 0; i < 3; i++)
                    Assert.NotEqual(LedgerIntegrityRules.VbtcV1RetiredMessage, (await TransactionValidatorService.VerifyTX(transfer)).Item2);
                reads = 0;
                using (VerifiedXCore.Trillium.ContractReadScope.Suspend())                                   // as admission reads below the read budget
                    Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(transfer, tip + 1));
                Assert.Equal(0, reads);                                                        // held at that height: not run again

                // A block read at the same height gets the answer the code gives there: not V1.
                var sameHeight = await TransactionValidatorService.VerifyTX(transfer, false, true, false, null, false, tip + 1, blockTime);
                Assert.True(sameHeight.Item1, sameHeight.Item2);

                // A block read at another height, where the code runs and declares V1, is refused, as a node that never
                // judged the transaction refuses it.
                var other = tip + 10;
                var otherHeight = await TransactionValidatorService.VerifyTX(transfer, false, true, false, null, false, other, blockTime);
                Assert.False(otherHeight.Item1);
                Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, otherHeight.Item2);
                Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, (await TransactionValidatorService.VerifyTX(transfer, true, true, false, null, false, other, blockTime)).Item2);
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                VBTCService.DecompileClockMs = priorClock;
                Globals.PathAuditRulesHeight = priorRule;
            }
        }

        /// <summary>Code that fails before it is handed any height fails alike at every height, so its failure is held at every height.</summary>
        [Fact]
        public void AFailureReadWithoutAHeight_IsHeldAtEveryHeight()
        {
            var priorClock = VBTCService.DecompileClockMs;
            var priorTip = Globals.LastBlock;
            var priorRunLimits = Globals.ContractRunLimitsHeight;
            VBTCService.DecompileClockMs = () => 5_000_000;
            Globals.ContractRunLimitsHeight = 0; // a block reads with the limits admission reads with
            var uid = Guid.NewGuid().ToString("N") + ":1736000003";
            var body = V1Body(uid);
            Save(uid, body);
            var transfer = Tx(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = _other.Address, Data = body } }, TransactionType.TKNZ_TX);
            var reads = 0;
            try
            {
                using var asAdmission = VerifiedXCore.Trillium.ContractReadScope.Suspend(); // below the read budget
                SmartContractMain.DecompileForTests = text => { if (text == body) { reads++; throw new FormatException("not base64"); } };
                for (var i = 0; i < 3; i++)
                    Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(transfer, Globals.LastBlock.Height + 1));
                Assert.Equal(3, reads);

                Globals.LastBlock = new Block { Height = priorTip.Height + 5 };
                Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(transfer, Globals.LastBlock.Height + 1));
                using (ContractClock.ForBlock(TimeUtil.GetTime(), priorTip.Height + 50))
                    Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(transfer, priorTip.Height + 50));
                Assert.Equal(3, reads);
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                VBTCService.DecompileClockMs = priorClock;
                Globals.LastBlock = priorTip;
                Globals.ContractRunLimitsHeight = priorRunLimits;
            }
        }

        /// <summary>
        /// A transaction its sender did not sign is refused before any rule runs the code of a contract it names, so no
        /// number of them counts toward holding a failure. A signed one still reads the contract and is refused as V1.
        /// </summary>
        [Fact]
        public async Task ATransactionNobodySigned_NeverRunsTheContractItNames()
        {
            var priorRule = Globals.PathAuditRulesHeight;
            var priorClock = VBTCService.DecompileClockMs;
            Globals.PathAuditRulesHeight = _gate;
            VBTCService.DecompileClockMs = () => 5_000_000;
            try
            {
                var uid = Guid.NewGuid().ToString("N") + ":1790700007";
                var tip = Globals.LastBlock.Height;
                var body = HeightDependentV1(uid, failsAt: tip);
                var signed = Tx(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = _other.Address, Data = body } }, TransactionType.TKNZ_TX);
                var forged = Tx(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = _other.Address, Data = body } }, TransactionType.TKNZ_TX);
                forged.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(forged.Hash, _other.Key, _other.Pub);
                var unsigned = Tx(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = _other.Address, Data = body } }, TransactionType.TKNZ_TX);
                unsigned.Signature = null;
                var reads = 0;
                SmartContractMain.DecompileForTests = text => { if (text == body) reads++; };

                for (var i = 0; i < 4; i++)
                {
                    var forgedVerdict = await TransactionValidatorService.VerifyTX(forged);
                    Assert.False(forgedVerdict.Item1);
                    Assert.Equal("Signature Failed to verify.", forgedVerdict.Item2);
                    var unsignedVerdict = await TransactionValidatorService.VerifyTX(unsigned);
                    Assert.False(unsignedVerdict.Item1);
                    Assert.Equal("Signature cannot be null.", unsignedVerdict.Item2);
                }
                Assert.Equal(0, reads);

                // Nothing is held: the rule still runs the code. In a block where the code declares V1 the transaction is refused.
                Assert.Null(LedgerIntegrityRules.VbtcV1Frozen(signed, tip + 1));
                Assert.Equal(1, reads);
                var refused = await TransactionValidatorService.VerifyTX(signed, false, true, false, null, false, tip + 10, TimeUtil.GetTime());
                Assert.False(refused.Item1);
                Assert.Equal(LedgerIntegrityRules.VbtcV1RetiredMessage, refused.Item2);
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                VBTCService.DecompileClockMs = priorClock;
                Globals.PathAuditRulesHeight = priorRule;
            }
        }

        /// <summary>A contract whose reading does not depend on the height is read once, at any height whose reads have the run limits, as before.</summary>
        [Fact]
        public void AContractThatDoesNotEvolve_IsReadOnce_AtAnyHeight()
        {
            var uid = Guid.NewGuid().ToString("N") + ":1736000002";
            var body = V1Body(uid);
            Save(uid, body);
            var reads = 0;
            var (priorTip, priorRunLimits) = (Globals.LastBlock, Globals.ContractRunLimitsHeight);
            try
            {
                Globals.ContractRunLimitsHeight = 0;
                SmartContractMain.DecompileForTests = text => { if (text == body) reads++; };
                Assert.True(VBTCService.IsVbtcV1Contract(SmartContractStateTrei.GetSmartContractState(uid)));
                Globals.LastBlock = new Block { Height = priorTip.Height + 5 };
                Assert.True(VBTCService.IsVbtcV1Contract(SmartContractStateTrei.GetSmartContractState(uid)));
                using (ContractClock.ForBlock(TimeUtil.GetTime(), priorTip.Height + 50))
                    Assert.True(VBTCService.IsVbtcV1Contract(SmartContractStateTrei.GetSmartContractState(uid)));
                Assert.Equal(1, reads);
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                (Globals.LastBlock, Globals.ContractRunLimitsHeight) = (priorTip, priorRunLimits);
            }
        }

        private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    }
}
