using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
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
    /// From Globals.RewriteRuleTypesHeight the vault rules on a rewrite (LedgerIntegrityRules.VaultCodeUnchanged and
    /// VaultNotCreatedByRewrite) judge only the transaction types whose contract call VerifyTX's function dispatch checks,
    /// as the royalty and evolving rules do. Another type naming a rewrite is never applied as one, so no body is read for
    /// it. Below the height both rules judge every type, as before. A rewrite in a dispatched type is judged on both sides.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VaultRewriteRuleTypesTests : IDisposable
    {
        private const long Gate = 8_000_000;
        private const string CodeRefusal = "A vBTC V2 vault's contract code cannot be changed after creation.";
        private const string CreatedRefusal = "A contract that is not a vBTC V2 vault cannot be given a TokenizationV2 feature";
        private const string Deposit = "bc1pvaultvaultvaultvaultvaultvaultvaultvaultvaultvaultvault00";
        private const string OtherDeposit = "bc1potherotherotherotherotherotherotherotherotherotherother00";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorVaultRewrite = Globals.VaultRewriteRulesHeight;
        private readonly long _priorTypes = Globals.RewriteRuleTypesHeight;
        private readonly Action<string>? _priorDecompileHook = SmartContractMain.DecompileForTests;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly Dictionary<string, int> _decompiles = new(StringComparer.Ordinal);

        public VaultRewriteRuleTypesTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vault_rewrite_types_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.VaultRewriteRulesHeight = 1000;
            Globals.RewriteRuleTypesHeight = Gate;
            Globals.LastBlock = new Block { Height = Gate - 2 };
            SmartContractMain.DecompileForTests = text => { lock (_decompiles) _decompiles[text] = _decompiles.GetValueOrDefault(text) + 1; };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 1000M, Nonce = 0 });
        }

        public void Dispose()
        {
            SmartContractMain.DecompileForTests = _priorDecompileHook;
            Globals.VaultRewriteRulesHeight = _priorVaultRewrite;
            Globals.RewriteRuleTypesHeight = _priorTypes;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
        private static void TipBelowGate() => Globals.LastBlock = new Block { Height = Gate - 2 };
        private static void TipAtGate() => Globals.LastBlock = new Block { Height = Gate - 1 };
        private int Reads(string body) { lock (_decompiles) return _decompiles.GetValueOrDefault(body); }

        private void Save(string uid, string body) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = uid, ContractData = body, MinterAddress = _owner.Address, OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0,
        });

        /// <summary>A stored vault owned by the test's owner, and a body that swaps its deposit address.</summary>
        private (string Uid, string Stored, string Swapped) Vault()
        {
            var uid = NewUid();
            var stored = VbtcTestContracts.VaultContractData(uid, _owner.Address, Deposit);
            Save(uid, stored);
            return (uid, stored, VbtcTestContracts.VaultContractData(uid, _owner.Address, OtherDeposit));
        }

        /// <summary>A stored plain NFT owned by the test's owner, and a body that would make it a vault.</summary>
        private (string Uid, string Forged) PlainNft()
        {
            var uid = NewUid();
            Save(uid, VbtcTestContracts.PlainNftContractData);
            return (uid, VbtcTestContracts.VaultContractData(uid, _owner.Address, Deposit));
        }

        private Transaction Rewrite(string function, string uid, string body, TransactionType type, decimal amount = 0M)
        {
            var tx = new Transaction
            {
                FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = amount, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = type,
                Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = "NA", ToAddress = _owner.Address } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        private static Task<(bool, string)> Admit(Transaction tx) => TransactionValidatorService.VerifyTX(tx);
        private static Task<(bool, string)> InBlock(Transaction tx, long height) =>
            TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: TimeUtil.GetTime());

        // ── The rules themselves ────────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(TransactionType.TX)]
        [InlineData(TransactionType.VBTC_V2_CONTRACT_CREATE)]
        [InlineData(TransactionType.VBTC_V2_TRANSFER)]
        public void ATypeTheDispatchDoesNotCheck_IsJudgedByTheVaultRulesBelowTheGate_AndNotFromIt(TransactionType type)
        {
            var vault = Vault();
            var nft = PlainNft();
            var swap = Rewrite("Transfer()", vault.Uid, vault.Swapped, type);
            var forge = Rewrite("Update()", nft.Uid, nft.Forged, type);

            Assert.Equal(CodeRefusal, LedgerIntegrityRules.VaultCodeUnchanged(swap, Gate - 1));
            Assert.Equal(CodeRefusal, LedgerIntegrityRules.VaultCodeUnchanged(swap)); // no height: every type
            Assert.StartsWith(CreatedRefusal, LedgerIntegrityRules.VaultNotCreatedByRewrite(forge, Gate - 1));
            var readBelow = Reads(nft.Forged);
            Assert.True(readBelow > 0);

            foreach (var height in new[] { Gate, Gate + 10 })
            {
                Assert.Null(LedgerIntegrityRules.VaultCodeUnchanged(swap, height));
                Assert.Null(LedgerIntegrityRules.VaultNotCreatedByRewrite(forge, height));
            }
            Assert.Equal(readBelow, Reads(nft.Forged)); // the carried body is not read for it
        }

        [Theory]
        [InlineData(TransactionType.NFT_TX)]
        [InlineData(TransactionType.SC_TX)]
        [InlineData(TransactionType.TKNZ_TX)]
        public void ADispatchedType_IsJudgedByTheVaultRules_OnBothSidesOfTheGate(TransactionType type)
        {
            var vault = Vault();
            var nft = PlainNft();
            foreach (var height in new[] { Gate - 1, Gate, Gate + 10 })
            {
                Assert.Equal(CodeRefusal, LedgerIntegrityRules.VaultCodeUnchanged(Rewrite("Transfer()", vault.Uid, vault.Swapped, type), height));
                Assert.Equal(CodeRefusal, LedgerIntegrityRules.VaultCodeUnchanged(Rewrite("Update()", vault.Uid, "", type), height));
                Assert.StartsWith(CreatedRefusal, LedgerIntegrityRules.VaultNotCreatedByRewrite(Rewrite("Update()", nft.Uid, nft.Forged, type), height));
                // An honest transfer resends the vault's code unchanged.
                Assert.Null(LedgerIntegrityRules.VaultCodeUnchanged(Rewrite("Transfer()", vault.Uid, vault.Stored, type), height));
            }
        }

        // ── Through VerifyTX ────────────────────────────────────────────────────────────────────────────────────

        /// <summary>A plain payment whose Data names a vault rewrite is applied as a payment only: from the gate the vault rules no longer refuse it.</summary>
        [Fact]
        public async Task APlainPaymentNamingAVaultRewrite_IsRefusedBelowTheGate_AndNoLongerByTheVaultRulesFromIt()
        {
            var vault = Vault();
            var nft = PlainNft();
            var swap = Rewrite("Transfer()", vault.Uid, vault.Swapped, TransactionType.TX, amount: 0.5M);
            var forge = Rewrite("Update()", nft.Uid, nft.Forged, TransactionType.TX, amount: 0.5M);

            TipBelowGate();
            foreach (var (tx, refusal) in new[] { (swap, CodeRefusal), (forge, CreatedRefusal) })
            {
                var (ok, why) = await Admit(tx);
                Assert.False(ok);
                Assert.StartsWith(refusal, why);
                var (okBlock, whyBlock) = await InBlock(tx, Gate - 1);
                Assert.False(okBlock);
                Assert.StartsWith(refusal, whyBlock);
            }

            TipAtGate();
            foreach (var tx in new[] { swap, forge })
            {
                var (ok, why) = await Admit(tx);
                Assert.True(ok, why);
                var (okBlock, whyBlock) = await InBlock(tx, Gate);
                Assert.True(okBlock, whyBlock);
            }
        }

        /// <summary>The owner's own vault rewrite in a dispatched type is still refused, below the gate and from it, at admission and in a block.</summary>
        [Fact]
        public async Task TheOwnersVaultRewrite_InADispatchedType_IsStillRefused_OnBothSidesOfTheGate()
        {
            var vault = Vault();
            var nft = PlainNft();
            var swap = Rewrite("Transfer()", vault.Uid, vault.Swapped, TransactionType.NFT_TX);
            var forge = Rewrite("Update()", nft.Uid, nft.Forged, TransactionType.NFT_TX);

            foreach (var (tip, height) in new[] { ((Action)TipBelowGate, Gate - 1), ((Action)TipAtGate, Gate) })
            {
                tip();
                foreach (var (tx, refusal) in new[] { (swap, CodeRefusal), (forge, CreatedRefusal) })
                {
                    var (ok, why) = await Admit(tx);
                    Assert.False(ok);
                    Assert.StartsWith(refusal, why);
                    var (okBlock, whyBlock) = await InBlock(tx, height);
                    Assert.False(okBlock);
                    Assert.StartsWith(refusal, whyBlock);
                }
            }
        }

        /// <summary>
        /// A vault creation goes through the same apply dispatcher as the dispatched types, but takes Mint() only: one
        /// naming a rewrite of a stored vault is refused in a block below the gate by the vault rule and from it by its own
        /// rules. Outside a block the state refuses it on both sides, since the vault exists, and the code it carries is not read.
        /// </summary>
        [Theory]
        [InlineData("Transfer()")]
        [InlineData("Update()")]
        public async Task AVaultCreationNamingAVaultRewrite_IsStillRefused_FromTheGate(string function)
        {
            var vault = Vault();
            var creation = Rewrite(function, vault.Uid, vault.Swapped, TransactionType.VBTC_V2_CONTRACT_CREATE);

            foreach (var tip in new Action[] { TipBelowGate, TipAtGate })
            {
                tip();
                var (ok, why) = await Admit(creation);
                Assert.False(ok);
                Assert.Equal(LedgerIntegrityRules.VaultAlreadyMinted, why);
            }
            Assert.Equal(0, Reads(vault.Swapped));

            TipBelowGate();
            var (okBelow, whyBelow) = await InBlock(creation, Gate - 1);
            Assert.False(okBelow);
            Assert.Equal(CodeRefusal, whyBelow);

            TipAtGate();
            var (okBlock, whyBlock) = await InBlock(creation, Gate);
            Assert.False(okBlock);
            Assert.NotEqual(CodeRefusal, whyBlock);
        }
    }
}
