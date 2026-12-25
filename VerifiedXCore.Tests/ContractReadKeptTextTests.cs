using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the node keeps of a contract's own text after reading it: the reason a body's code is not timeless names the
    /// function it calls cut to a short length; the Royalty feature kept for a stored body holds a digest of its pay-to
    /// address and a short cut of it, not the address itself, and a rewrite is judged the same whether that answer was kept
    /// or is read afresh. A refusal shows the addresses cut. A received Transfer() keeps a vault record only for a contract
    /// the chain reads as a vault.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ContractReadKeptTextTests : IDisposable
    {
        private const long Gate = 1000;
        private const string Refused = "A contract's Royalty feature cannot be changed after creation";
        private const int LongPayToChars = 200_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorRoyaltyGate = Globals.RoyaltyRewriteRulesHeight;
        private readonly long _priorPathAudit = Globals.PathAuditRulesHeight;
        private readonly int _priorTimeout = Globals.NFTTimeout;
        private readonly bool _priorIgnoreNfts = Globals.IgnoreIncomingNFTs;
        private readonly (PrivateKey Key, string Pub, string Address) _minter;
        private readonly (PrivateKey Key, string Pub, string Address) _owner;

        public ContractReadKeptTextTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"keptText_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.RoyaltyRewriteRulesHeight = Gate;
            Globals.NFTTimeout = 15;
            Globals.IgnoreIncomingNFTs = false;
            DbContext.Initialize();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            _minter = NewKey();
            _owner = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _minter.Address, Balance = 1000M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 1000M, Nonce = 0 });
            Globals.LastBlock = new Block { Height = Gate - 1 };
        }

        public void Dispose()
        {
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.RoyaltyRewriteRulesHeight = _priorRoyaltyGate;
            Globals.PathAuditRulesHeight = _priorPathAudit;
            Globals.NFTTimeout = _priorTimeout;
            Globals.IgnoreIncomingNFTs = _priorIgnoreNfts;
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

        private string RoyaltyBody(string uid, string payTo, string description = "fixture") =>
            VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures>
            {
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Royalty,
                    FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = payTo }),
                },
            }, description: description);

        private string StoredNft(string payTo)
        {
            var uid = NewUid();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = RoyaltyBody(uid, payTo), MinterAddress = _minter.Address, OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0,
            });
            return uid;
        }

        private Transaction Update(string uid, string body)
        {
            var tx = new Transaction
            {
                FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Update()", ContractUID = uid, Data = body, MD5List = "NA", ToAddress = _owner.Address } }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        /// <summary>The characters every stored body's kept features hold, as written out.</summary>
        private static long KeptFeatureChars()
        {
            var cache = typeof(LedgerIntegrityRules).GetField("_storedFeatureReads", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            long chars = 0;
            foreach (var generation in new[] { "_current", "_old" })
            {
                var entries = (IDictionary)cache.GetType().GetField(generation, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;
                foreach (var value in entries.Values) chars += StringChars(value, 0);
            }
            return chars;
        }

        /// <summary>The characters of every string an object holds, through its fields (value types and strings only, as the kept entries are).</summary>
        private static long StringChars(object? value, int depth)
        {
            if (value == null || depth > 6) return 0;
            if (value is string text) return text.Length;
            var type = value.GetType();
            if (!type.IsValueType || type.IsPrimitive || value is decimal) return 0;
            long chars = 0;
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                chars += StringChars(field.GetValue(value), depth + 1);
            return chars;
        }

        private static string LongAddress(char last = 'x') => "x" + new string('a', LongPayToChars - 2) + last;

        [Fact]
        public void TheReasonCodeIsNotTimeless_NamesTheFunctionItCalls_CutShort()
        {
            var longName = "Outside" + new string('q', 100_000);
            var body = NEW29_ContractCodeTests.WithCode(VbtcTestContracts.BuildContractData(NewUid(), _minter.Address, null), $"var x = {longName}()");
            var why = LedgerIntegrityRules.NotTimelessBecause(body);
            Assert.NotNull(why);
            Assert.StartsWith("it calls Outside", why);
            Assert.True(why!.Length <= 100, $"the reason holds {why.Length} characters");

            var shortName = NEW29_ContractCodeTests.WithCode(VbtcTestContracts.BuildContractData(NewUid(), _minter.Address, null), "var x = Elsewhere()");
            Assert.Equal("it calls Elsewhere()", LedgerIntegrityRules.NotTimelessBecause(shortName));
        }

        [Fact]
        public async Task AStoredBodysKeptRoyalty_HoldsNoLongPayToAddress_AndAKeepingRewriteStillPasses()
        {
            var payTo = LongAddress();
            var uid = StoredNft(payTo);
            var keeping = Update(uid, RoyaltyBody(uid, payTo, description: "changed"));

            var (ok, msg) = await TransactionValidatorService.VerifyTX(keeping);
            Assert.True(ok, msg);
            var kept = KeptFeatureChars();
            Assert.True(kept > 0, "the stored body's features were kept");
            Assert.True(kept < 1_000, $"the kept features hold {kept} characters");

            var stored = SmartContractStateTrei.GetSmartContractState(uid)!.ContractData;
            var storedReads = 0;
            SmartContractMain.DecompileForTests = text => { if (text == stored) storedReads++; };
            try
            {
                var (okAgain, msgAgain) = await TransactionValidatorService.VerifyTX(keeping); // from what was kept
                Assert.True(okAgain, msgAgain);
            }
            finally { SmartContractMain.DecompileForTests = null; }
            Assert.Equal(0, storedReads);
            Assert.Null(LedgerIntegrityRules.RoyaltyUnchangedByRewrite(keeping, Gate));
        }

        [Fact]
        public async Task ARewriteChangingTheLastCharacterOfALongPayToAddress_IsRefused_KeptOrReadAfresh()
        {
            var payTo = LongAddress('x');
            var uid = StoredNft(payTo);
            var changed = Update(uid, RoyaltyBody(uid, LongAddress('y')));

            var (okFresh, msgFresh) = await TransactionValidatorService.VerifyTX(changed);
            Assert.False(okFresh);
            Assert.StartsWith(Refused, msgFresh);
            Assert.True(msgFresh.Length < 400, $"the refusal holds {msgFresh.Length} characters");

            var (okKept, msgKept) = await TransactionValidatorService.VerifyTX(changed);       // from what was kept
            Assert.False(okKept);
            Assert.Equal(msgFresh, msgKept);

            LedgerIntegrityRules.ForgetStoredFeatureReads();
            var readAfresh = LedgerIntegrityRules.RoyaltyUnchangedByRewrite(changed, Gate);
            var fromKept = LedgerIntegrityRules.RoyaltyUnchangedByRewrite(changed, Gate);
            Assert.StartsWith(Refused, readAfresh);
            Assert.Equal(readAfresh, fromKept);
        }

        [Fact]
        public async Task ARewriteWhosePayToIsTheShownCutOfTheStoredOne_IsRefused()
        {
            var payTo = LongAddress();
            var uid = StoredNft(payTo);
            await TransactionValidatorService.VerifyTX(Update(uid, RoyaltyBody(uid, payTo, description: "warm"))); // keep the stored features
            var shown = payTo[..64] + "...";

            var (ok, msg) = await TransactionValidatorService.VerifyTX(Update(uid, RoyaltyBody(uid, shown)));
            Assert.False(ok);
            Assert.StartsWith(Refused, msg);
        }

        [Fact]
        public async Task AnOrdinaryPayToAddress_IsShownWhole_InARefusal()
        {
            var uid = StoredNft(_minter.Address);
            var (ok, msg) = await TransactionValidatorService.VerifyTX(Update(uid, RoyaltyBody(uid, _owner.Address)));
            Assert.False(ok);
            Assert.Equal($"{Refused} (stored: 0.05 to {_minter.Address}; carried: 0.05 to {_owner.Address}).", msg);
        }

        // ── A received Transfer() and the wallet's vault records ─────────────────────────────────────────────────

        private static Transaction Transfer(string to, string uid, string body) => new Transaction
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = "xSender", ToAddress = to, Amount = 0, Fee = 0, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, Locators = "NA", MD5List = "", Data = body } }),
        };

        /// <summary>A contract this wallet already has, received in a block.</summary>
        private static async Task ReceiveHeld(string uid, string body, string to)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = to, IsLocked = false, Nonce = 0,
            });
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null);
            await BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(to, uid, body), new Account { Address = to }, 500);
        }

        [Fact]
        public async Task AReceivedContractWhoseFeatureNamesAVault_ButWhoseCodeReadsTheClock_KeepsNoVaultRecord()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = ClockReadingVault(uid);
            Assert.True(SmartContractMain.GenerateSmartContractInMemory(body)?.Features?.Exists(f => f.FeatureName == FeatureName.TokenizationV2));

            await ReceiveHeld(uid, body, "xReceiver" + Guid.NewGuid().ToString("N")[..8]);

            Assert.Null(VBTCContractV2.GetContract(uid));
        }

        /// <summary>A contract owned by a local account here, with no wallet copy or record yet.</summary>
        private string OwnedHere(string body, string uid)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner.Address, PublicKey = _owner.Pub, PrivateKey = "0" + _owner.Key.secret.ToString("x") });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0,
            });
            return uid;
        }

        private static string ClockReadingVault(string uid) =>
            NEW29_ContractCodeTests.WithCode(VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture"), "var passed = dateProc(\"5\")");

        [Fact]
        public async Task TheStartupBackfillAndARestore_KeepNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault()
        {
            Globals.PathAuditRulesHeight = 0;
            var clockUid = NewUid();
            OwnedHere(ClockReadingVault(clockUid), clockUid);
            var vaultUid = NewUid();
            OwnedHere(VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture"), vaultUid);

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
            Assert.Null(VBTCContractV2.GetContract(clockUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));

            await AccountData.RestoreSmartContractsForAddress(_owner.Address);
            Assert.Null(VBTCContractV2.GetContract(clockUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        [Fact]
        public async Task ARestoreFromTheWalletsOwnCopies_KeepsNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault_AndStillKeepsAVaults()
        {
            Globals.PathAuditRulesHeight = 0;
            var clockUid = NewUid();
            var clockBody = ClockReadingVault(clockUid);
            OwnedHere(clockBody, clockUid);
            var vaultUid = NewUid();
            var vaultBody = VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture");
            OwnedHere(vaultBody, vaultUid);
            // The wallet already holds its copies (a contract received before), as when it brings its records in line.
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(clockBody)!, null);
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(vaultBody)!, null);

            await AccountData.RestoreSmartContractsForAddress(_owner.Address, onlyMissing: true);

            Assert.Null(VBTCContractV2.GetContract(clockUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        /// <summary>
        /// A vault's body that also converts a value (string(5)): deterministic code every reader reads the same, but not a
        /// vault to the chain, whose vault code calls nothing outside itself (type conversions are not taken as pure there).
        /// </summary>
        private static string VaultBodyWithAConversion(string uid) =>
            NEW29_ContractCodeTests.WithCode(VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture"), "var converted = string(5)");

        private static void HoldCopy(string body) =>
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null);

        [Fact]
        public void TheNonVaultFixture_ReadsEverywhere_ButIsNoVaultToTheChain()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VaultBodyWithAConversion(uid);
            Assert.True(AccountData.ReadForRestore(uid, body).Features!.Exists(f => f.FeatureName == FeatureName.TokenizationV2));
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(body));
            Assert.False(VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV2Contract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body }));
        }

        [Fact]
        public async Task AFreshRestore_KeepsNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            OwnedHere(VaultBodyWithAConversion(uid), uid);

            await AccountData.RestoreSmartContractsForAddress(_owner.Address);

            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid));  // restored as an ordinary contract
            Assert.Null(VBTCContractV2.GetContract(uid));
        }

        [Fact]
        public async Task ARestoresBalancePass_KeepsNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault_AndStillKeepsAVaults()
        {
            Globals.PathAuditRulesHeight = 0;
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner.Address, PublicKey = _owner.Pub, PrivateKey = "0" + _owner.Key.secret.ToString("x") });
            string Held(string body, string uid)
            {
                var state = new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = "xSomeoneElse", IsLocked = false, Nonce = 0 };
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state,
                    new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = _owner.Address, Amount = 1.5M });
                SmartContractStateTrei.SaveSmartContract(state);
                return uid;
            }
            var otherUid = NewUid();
            Held(VaultBodyWithAConversion(otherUid), otherUid);
            var vaultUid = NewUid();
            Held(VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture"), vaultUid);

            await AccountData.RestoreSmartContractsForAddress(_owner.Address);

            Assert.Null(VBTCContractV2.GetContract(otherUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        [Fact]
        public async Task AReserveAccountsReceivedTransfer_KeepsNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault()
        {
            Globals.PathAuditRulesHeight = 0;
            var reserve = new ReserveAccount { Address = "xRBX" + Guid.NewGuid().ToString("N")[..30] };
            var uid = NewUid();
            var body = VaultBodyWithAConversion(uid);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = reserve.Address, IsLocked = false, Nonce = 0 });
            HoldCopy(body);
            var vaultUid = NewUid();
            var vaultBody = VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = vaultUid, ContractData = vaultBody, MinterAddress = "xSender", OwnerAddress = reserve.Address, IsLocked = false, Nonce = 0 });
            HoldCopy(vaultBody);

            await BlockTransactionValidatorService.ProcessIncomingReserveTransactions(Transfer(reserve.Address, uid, body), reserve, 500);
            await BlockTransactionValidatorService.ProcessIncomingReserveTransactions(Transfer(reserve.Address, vaultUid, vaultBody), reserve, 500);

            Assert.Null(VBTCContractV2.GetContract(uid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        [Fact]
        public async Task AReserveAccountsCalledBackTransfer_KeepsNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault()
        {
            Globals.PathAuditRulesHeight = 0;
            var reserve = new ReserveAccount { Address = "xRBX" + Guid.NewGuid().ToString("N")[..30] };
            async Task<string> CallBack(string uid, string body)
            {
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = reserve.Address, IsLocked = false, Nonce = 0 });
                HoldCopy(body);
                var sent = Transfer("xReceiver", uid, body);
                sent.FromAddress = reserve.Address;
                TransactionData.GetAll().InsertSafe(sent);
                var callBack = new Transaction
                {
                    Hash = Guid.NewGuid().ToString("N"), FromAddress = reserve.Address, ToAddress = "Reserve_Base", Amount = 0, Fee = 0, Nonce = 0,
                    Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.RESERVE,
                    Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = sent.Hash }),
                };
                await BlockTransactionValidatorService.ProcessOutgoingReserveTransaction(callBack, reserve, 500);
                return uid;
            }
            var nonVaultUid = NewUid();
            await CallBack(nonVaultUid, VaultBodyWithAConversion(nonVaultUid));
            var vaultUid = NewUid();
            await CallBack(vaultUid, VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture"));

            Assert.Null(VBTCContractV2.GetContract(nonVaultUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        /// <summary>
        /// Transfers whose wallet work found no place in the queue: the wallet brings the contracts they name in line later
        /// (WalletContractWork), and keeps a vault record only for the vault.
        /// </summary>
        [Fact]
        public async Task BringingAWalletsClaimsInLine_KeepsNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault_AndStillKeepsAVaults()
        {
            Globals.PathAuditRulesHeight = 0;
            var nonVaultUid = NewUid();
            var nonVaultBody = VaultBodyWithAConversion(nonVaultUid);
            OwnedHere(nonVaultBody, nonVaultUid);
            var vaultUid = NewUid();
            var vaultBody = VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture");
            OwnedHere(vaultBody, vaultUid);

            // Not disposed while the held piece may still wait on it (a wait on a disposed semaphore never ends), and released
            // however the test goes, so the wallet's work drains before the stores close.
            var hold = new System.Threading.SemaphoreSlim(0);
            var priorMost = WalletContractWork.MostWaiting;
            Task drained;
            try
            {
                using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                WalletContractWork.MostWaiting = 0; // that one runs, and nothing may wait behind it
                await BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(_owner.Address, nonVaultUid, nonVaultBody), new Account { Address = _owner.Address }, 500);
                await BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(_owner.Address, vaultUid, vaultBody), new Account { Address = _owner.Address }, 500);
                Assert.Null(VBTCContractV2.GetContract(vaultUid)); // left out for now
            }
            finally
            {
                WalletContractWork.MostWaiting = priorMost;
                hold.Release();
                drained = WalletContractWork.RunAsync("", () => Task.CompletedTask);
                await Task.WhenAny(drained, Task.Delay(TimeSpan.FromMinutes(2)));
            }
            Assert.True(drained.IsCompleted, "the wallet's contract work drained");
            for (var i = 0; i < 300 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);

            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(nonVaultUid));
            Assert.Null(VBTCContractV2.GetContract(nonVaultUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        /// <summary>A contract this wallet owns whose stored chain is past the vault rule, with the tip not yet loaded (startup).</summary>
        [Fact]
        public async Task TheStartupBackfill_ReadsContractsAtTheStoredTipsHeight_BeforeTheTipIsLoaded()
        {
            Globals.PathAuditRulesHeight = 400;
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 500, Hash = "stored-tip-" + Guid.NewGuid().ToString("N"), Transactions = new List<Transaction>() });
            Globals.LastBlock = new Block { Height = -1 };
            var nonVaultUid = NewUid();
            OwnedHere(VaultBodyWithAConversion(nonVaultUid), nonVaultUid);
            var vaultUid = NewUid();
            OwnedHere(VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture"), vaultUid);

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();

            Assert.Null(VBTCContractV2.GetContract(nonVaultUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
            Assert.Equal(0, VerifiedXCore.Bitcoin.Services.VBTCService.RuleHeight); // the stored tip's height is the backfill's alone
        }

        [Fact]
        public async Task TheStartupBackfill_RemovesARecordKeptForAContractTheChainDoesNotReadAsAVault_AndKeepsTheContract()
        {
            Globals.PathAuditRulesHeight = 0;
            var nonVaultUid = NewUid();
            var nonVaultBody = VaultBodyWithAConversion(nonVaultUid);
            OwnedHere(nonVaultBody, nonVaultUid);
            HoldCopy(nonVaultBody);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(nonVaultBody)!, null, _owner.Address); // kept before the upgrade
            var vaultUid = NewUid();
            var vaultBody = VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture");
            OwnedHere(vaultBody, vaultUid);
            HoldCopy(vaultBody);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(vaultBody)!, null, _owner.Address);
            Assert.NotNull(VBTCContractV2.GetContract(nonVaultUid));

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();

            Assert.Null(VBTCContractV2.GetContract(nonVaultUid));
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(nonVaultUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        private static void ForgetVaultAnswers()
        {
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            var cache = typeof(VerifiedXCore.Bitcoin.Services.VBTCService).GetField("_vbtcV2ContractCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            cache.GetType().GetMethod("Clear")!.Invoke(cache, null);
        }

        /// <summary>
        /// The check whether a contract is a vault judges its text once, before the code runs: when the text can no longer be read by the time
        /// it has run (what was kept of it is gone, the node is out of memory), no "not a vault" is kept of that.
        /// </summary>
        [Fact]
        public void AVaultsText_IsNotJudgedAgainAfterItsCodeRan()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = "xSomeone", IsLocked = false, Nonce = 0 });
            ForgetVaultAnswers();
            var ran = 0;
            SmartContractMain.DecompileForTests = text =>
            {
                if (text != body || ran++ > 0) return;
                LedgerIntegrityRules.ForgetStoredFeatureReads();
                LedgerIntegrityRules.ParseFactsForTests = again => { if (again == body) throw new InsufficientMemoryException(); };
            };
            try { Record.Exception(() => VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(uid)); }
            finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; }
            Assert.True(ran > 0, "the code ran");
            Assert.NotNull(VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(uid));
        }

        /// <summary>
        /// Reading a vault's text fails on this node (it runs out of memory, say): the check then keeps "not a vault" for it,
        /// and the backfill must not take that as what the code is.
        /// </summary>
        [Fact]
        public async Task TheStartupBackfill_KeepsAVaultsRecord_WhenReadingItsTextFailedOnThisNode()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");
            OwnedHere(body, uid);
            HoldCopy(body);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null, _owner.Address);
            ForgetVaultAnswers();
            var faults = 0;
            LedgerIntegrityRules.ParseFactsForTests = text => { if (text == body) { faults++; throw new InsufficientMemoryException(); } };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { LedgerIntegrityRules.ParseFactsForTests = null; ForgetVaultAnswers(); }

            Assert.True(faults > 0, "the text's read failed");
            Assert.NotNull(VBTCContractV2.GetContract(uid));
        }

        /// <summary>
        /// The same when the fault passes: the text reads again while the backfill still asks, or by the next backfill. What the check
        /// answered while it failed is not kept, so the vault is one again without a restart.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(int.MaxValue)]
        public async Task TheStartupBackfill_KeepsAVaultsRecord_WhenReadingItsTextFailedOnThisNodeForAWhile(int times)
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");
            OwnedHere(body, uid);
            HoldCopy(body);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null, _owner.Address);
            ForgetVaultAnswers();
            var faults = 0;
            LedgerIntegrityRules.ParseFactsForTests = text => { if (text == body && faults < times) { faults++; throw new OutOfMemoryException(); } };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { LedgerIntegrityRules.ParseFactsForTests = null; }
            Assert.True(faults > 0, "the text's read failed");
            Assert.NotNull(VBTCContractV2.GetContract(uid));

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
            Assert.NotNull(VBTCContractV2.GetContract(uid));
            Assert.True(VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV2Contract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body }));
        }

        /// <summary>
        /// Two state rows under one contract id, the older a vault's, the newer an ordinary contract's: the chain reads the
        /// first, so the backfill keeps the vault's record whichever row it meets.
        /// </summary>
        [Fact]
        public async Task TheStartupBackfill_KeepsAVaultsRecord_WhenALaterStateRowUnderItsIdIsNoVault()
        {
            Globals.PathAuditRulesHeight = 0;
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner.Address, PublicKey = _owner.Pub, PrivateKey = "0" + _owner.Key.secret.ToString("x") });
            var uid = NewUid();
            var vaultBody = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");
            var states = SmartContractStateTrei.GetSCST();
            states.Insert(new SmartContractStateTrei { SmartContractUID = uid, ContractData = vaultBody, MinterAddress = "xSender", OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0 });
            states.Insert(new SmartContractStateTrei { SmartContractUID = uid, ContractData = VaultBodyWithAConversion(uid), MinterAddress = "xSender", OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0 });
            HoldCopy(vaultBody);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(vaultBody)!, null, _owner.Address);

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();

            Assert.NotNull(VBTCContractV2.GetContract(uid));
        }

        private static Transaction VbtcTransfer(string to, string uid) => new Transaction
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = "xSender", ToAddress = to, Amount = 0, Fee = 0, Nonce = 0,
            Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_TRANSFER,
            Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = "xSender", ToAddress = to, Amount = 0.1M }),
        };

        /// <summary>A received vBTC amount on a contract the chain does not read as a vault keeps no vault record; one on a vault does.</summary>
        [Fact]
        public async Task AReceivedVbtcAmount_KeepsNoVaultRecord_ForAContractTheChainDoesNotReadAsAVault_AndStillKeepsAVaults()
        {
            Globals.PathAuditRulesHeight = 0;
            var to = _owner.Address;
            AccountData.GetAccounts().InsertSafe(new Account { Address = to, PublicKey = _owner.Pub, PrivateKey = "0" + _owner.Key.secret.ToString("x") });
            string Credited(string uid, string body)
            {
                var state = new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = "xSender", IsLocked = false, Nonce = 0 };
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xSender", Amount = 1M });
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "xSender", ToAddress = to, Amount = 0.1M });
                SmartContractStateTrei.SaveSmartContract(state);
                return uid;
            }
            var nonVaultUid = NewUid();
            Credited(nonVaultUid, VaultBodyWithAConversion(nonVaultUid));
            var vaultUid = NewUid();
            Credited(vaultUid, VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qfixture"));

            await BlockTransactionValidatorService.ProcessIncomingTransactions(VbtcTransfer(to, nonVaultUid), new Account { Address = to }, 500);
            await BlockTransactionValidatorService.ProcessIncomingTransactions(VbtcTransfer(to, vaultUid), new Account { Address = to }, 500);

            Assert.Null(VBTCContractV2.GetContract(nonVaultUid));
            Assert.NotNull(VBTCContractV2.GetContract(vaultUid));
        }

        /// <summary>The older state row under an id is no vault and a newer one is vault-shaped: the chain reads the older, so the backfill keeps no record.</summary>
        [Fact]
        public async Task TheStartupBackfill_KeepsNoVaultRecord_WhenOnlyALaterStateRowUnderTheIdIsVaultShaped()
        {
            Globals.PathAuditRulesHeight = 0;
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner.Address, PublicKey = _owner.Pub, PrivateKey = "0" + _owner.Key.secret.ToString("x") });
            var uid = NewUid();
            var states = SmartContractStateTrei.GetSCST();
            states.Insert(new SmartContractStateTrei { SmartContractUID = uid, ContractData = VaultBodyWithAConversion(uid), MinterAddress = "xSender", OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0 });
            states.Insert(new SmartContractStateTrei { SmartContractUID = uid, ContractData = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture"), MinterAddress = "xSender", OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0 });

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();

            Assert.Null(VBTCContractV2.GetContract(uid));
        }

        /// <summary>The wallet's vault check reads the code within a read budget of its own.</summary>
        [Fact]
        public void TheWalletsVaultCheck_ReadsWithinABudget()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = "xSomeone", IsLocked = false, Nonce = 0 });
            ForgetVaultAnswers();
            bool? budgeted = null;
            SmartContractMain.DecompileForTests = text => { if (text == body) budgeted = VerifiedXCore.Trillium.ContractReadScope.IsOpen; };
            try { Assert.True(VerifiedXCore.Bitcoin.Services.VBTCService.WalletKeepsVaultRecord(uid)); }
            finally { SmartContractMain.DecompileForTests = null; ForgetVaultAnswers(); }

            Assert.True(budgeted);
            Assert.False(VerifiedXCore.Trillium.ContractReadScope.IsOpen); // closed again after
        }

        /// <summary>A record of a contract that is no vault, but that holds what only this node has: kept.</summary>
        [Theory]
        [InlineData("history")]
        [InlineData("open withdrawal")]
        [InlineData("frost package")]
        [InlineData("create tx")]
        public async Task TheStartupBackfill_KeepsARecordOfANonVault_ThatHoldsThisNodesOwnData(string held)
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VaultBodyWithAConversion(uid);
            OwnedHere(body, uid);
            HoldCopy(body);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null, _owner.Address);
            var record = VBTCContractV2.GetContract(uid)!;
            switch (held)
            {
                case "history": record.WithdrawalHistory = new List<VBTCWithdrawalHistory> { new VBTCWithdrawalHistory { RequestHash = "r", Amount = 0.1M, BTCDestination = "tb1qdest" } }; break;
                case "open withdrawal": record.WithdrawalStatus = VBTCWithdrawalStatus.Requested; record.ActiveWithdrawalRequestHash = "r"; break;
                case "frost package": record.FrostPubkeyPackage = "package"; break;
                case "create tx": record.CreateTxHash = "create"; break;
            }
            VBTCContractV2.GetDb().Update(record);

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();

            Assert.NotNull(VBTCContractV2.GetContract(uid));
        }

        [Fact]
        public async Task TheStartupBackfill_KeepsAVaultsRecord_WhenItsCodeCannotBeReadNow()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");
            OwnedHere(body, uid);
            HoldCopy(body);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null, _owner.Address);
            SmartContractMain.DecompileForTests = text => { if (text == body) throw new InvalidOperationException("out of memory"); };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { SmartContractMain.DecompileForTests = null; }

            Assert.NotNull(VBTCContractV2.GetContract(uid));
        }

        // ── A failed read creates no record, on any route ───────────────────────────────────────────────────────

        /// <summary>Runs <paramref name="route"/> while reading <paramref name="body"/>'s text fails on this node (it runs out of memory).</summary>
        private static async Task WhileItsTextFailsToRead(string body, Func<Task> route)
        {
            ForgetVaultAnswers();
            var faults = 0;
            LedgerIntegrityRules.ParseFactsForTests = text => { if (text == body) { faults++; throw new InsufficientMemoryException(); } };
            try { await route(); }
            finally { LedgerIntegrityRules.ParseFactsForTests = null; ForgetVaultAnswers(); }
            Assert.True(faults > 0, "the text's read failed");
        }

        private string Vault(string uid) => VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");

        private void LocalOwner() =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = _owner.Address, PublicKey = _owner.Pub, PrivateKey = "0" + _owner.Key.secret.ToString("x") });

        private void State(string uid, string body, string owner, decimal? creditTo = null)
        {
            var state = new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = "xSender", OwnerAddress = owner, IsLocked = false, Nonce = 0 };
            if (creditTo != null)
            {
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xSender", Amount = 1M });
                VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = "xSender", ToAddress = _owner.Address, Amount = creditTo.Value });
            }
            SmartContractStateTrei.SaveSmartContract(state);
        }

        /// <summary>
        /// A real vault whose code's text fails to read on this node gets no vault record, on each route that makes one: the
        /// record is made only on the answer that it is a vault, and a later backfill adds it once the code reads.
        /// </summary>
        [Theory]
        [InlineData("received transfer")]
        [InlineData("reserve received transfer")]
        [InlineData("reserve call-back")]
        [InlineData("received vbtc amount")]
        [InlineData("restore")]
        [InlineData("restore balance pass")]
        [InlineData("backfill")]
        [InlineData("claims brought in line")]
        public async Task AVaultWhoseTextFailsToRead_GetsNoNewVaultRecord_OnAnyRoute(string route)
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = Vault(uid);
            var reserve = new ReserveAccount { Address = "xRBX" + Guid.NewGuid().ToString("N")[..30] };
            Func<Task> run;
            switch (route)
            {
                case "received transfer":
                    State(uid, body, _owner.Address); HoldCopy(body);
                    run = () => BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(_owner.Address, uid, body), new Account { Address = _owner.Address }, 500);
                    break;
                case "reserve received transfer":
                    State(uid, body, reserve.Address); HoldCopy(body);
                    run = () => BlockTransactionValidatorService.ProcessIncomingReserveTransactions(Transfer(reserve.Address, uid, body), reserve, 500);
                    break;
                case "reserve call-back":
                {
                    State(uid, body, reserve.Address); HoldCopy(body);
                    var sent = Transfer("xReceiver", uid, body);
                    sent.FromAddress = reserve.Address;
                    TransactionData.GetAll().InsertSafe(sent);
                    var callBack = new Transaction
                    {
                        Hash = Guid.NewGuid().ToString("N"), FromAddress = reserve.Address, ToAddress = "Reserve_Base", Amount = 0, Fee = 0, Nonce = 0,
                        Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.RESERVE,
                        Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = sent.Hash }),
                    };
                    run = () => BlockTransactionValidatorService.ProcessOutgoingReserveTransaction(callBack, reserve, 500);
                    break;
                }
                case "received vbtc amount":
                    LocalOwner(); State(uid, body, "xSender", creditTo: 0.1M);
                    run = () => BlockTransactionValidatorService.ProcessIncomingTransactions(VbtcTransfer(_owner.Address, uid), new Account { Address = _owner.Address }, 500);
                    break;
                case "restore":
                    LocalOwner(); State(uid, body, _owner.Address);
                    run = () => AccountData.RestoreSmartContractsForAddress(_owner.Address);
                    break;
                case "restore balance pass":
                    LocalOwner(); State(uid, body, "xSomeoneElse", creditTo: 1.5M);
                    run = () => AccountData.RestoreSmartContractsForAddress(_owner.Address);
                    break;
                case "backfill":
                    LocalOwner(); State(uid, body, _owner.Address); HoldCopy(body);
                    run = async () => { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); };
                    break;
                case "claims brought in line":
                    LocalOwner(); State(uid, body, _owner.Address);
                    run = async () =>
                    {
                        var hold = new System.Threading.SemaphoreSlim(0);
                        var priorMost = WalletContractWork.MostWaiting;
                        try
                        {
                            using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                            WalletContractWork.MostWaiting = 0;
                            await BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(_owner.Address, uid, body), new Account { Address = _owner.Address }, 500);
                        }
                        finally
                        {
                            WalletContractWork.MostWaiting = priorMost;
                            hold.Release();
                            var drained = WalletContractWork.RunAsync("", () => Task.CompletedTask);
                            await Task.WhenAny(drained, Task.Delay(TimeSpan.FromMinutes(2)));
                        }
                        // The left-out work is brought in line by the runner afterwards: wait for it to finish.
                        for (var i = 0; i < 300 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);
                    };
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(route));
            }

            await WhileItsTextFailsToRead(body, run);
            Assert.Null(VBTCContractV2.GetContract(uid));

            if (route == "backfill") // once the code reads, the backfill after the wait for it adds the record
            {
                var clock = VerifiedXCore.Bitcoin.Services.LocalVaultCheck.Now;
                try
                {
                    VerifiedXCore.Bitcoin.Services.LocalVaultCheck.Now = () => clock() + VerifiedXCore.Bitcoin.Services.LocalVaultCheck.FirstWaitSeconds;
                    await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
                }
                finally { VerifiedXCore.Bitcoin.Services.LocalVaultCheck.Now = clock; }
                Assert.NotNull(VBTCContractV2.GetContract(uid));
            }
        }

        /// <summary>A received vault whose read fails for a reason of this node (its disk) gets no record now either; an existing record is kept (the backfill tests).</summary>
        [Fact]
        public async Task AReceivedVault_GetsNoNewVaultRecord_WhileItsCodeFailsToRead()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = Vault(uid);
            State(uid, body, _owner.Address);
            HoldCopy(body);
            ForgetVaultAnswers();
            var faults = 0;
            SmartContractMain.DecompileForTests = text => { if (text == body) { faults++; throw new IOException("the disk is busy"); } };
            try
            {
                Assert.False(VerifiedXCore.Bitcoin.Services.VBTCService.WalletMayCreateVaultRecord(uid));
                Assert.True(VerifiedXCore.Bitcoin.Services.VBTCService.WalletKeepsVaultRecord(uid));
                await BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(_owner.Address, uid, body), new Account { Address = _owner.Address }, 500);
            }
            finally { SmartContractMain.DecompileForTests = null; ForgetVaultAnswers(); }

            Assert.True(faults > 0);
            Assert.Null(VBTCContractV2.GetContract(uid));
        }

        // ── A vault's record is filled from the chain's vault, never from the wallet's copy ───────────────────────

        /// <summary>
        /// Another contract whose code gives the vault's id (it reads the clock and names an address of its own): the wallet's
        /// copy under that id, as a catch-up that read it after the chosen second would leave it.
        /// </summary>
        private static string ContractGivingTheVaultsId(string vaultUid) =>
            NEW29_ContractCodeTests.WithCode(VbtcTestContracts.VaultContractData(vaultUid, "xSender", "tb1qattacker"), "var passed = dateProc(\"5\")");

        /// <summary>
        /// The chain holds a real vault; the wallet's copy under its id is another contract's. On each route that makes the vault's
        /// record, the record says what the chain's vault says (its deposit address), not what the copy does.
        /// </summary>
        [Theory]
        [InlineData("received transfer")]
        [InlineData("reserve received transfer")]
        [InlineData("restore")]
        [InlineData("restore balance pass")]
        [InlineData("backfill")]
        [InlineData("claims brought in line")]
        [InlineData("backfill refills a record made from the copy")]
        public async Task AVaultsRecord_IsFilledFromTheChainsVault_NotFromAWalletCopyOfAnotherContract(string route)
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = Vault(uid);
            var copy = ContractGivingTheVaultsId(uid);
            Assert.Equal(uid, SmartContractMain.GenerateSmartContractInMemory(copy)!.SmartContractUID);
            var reserve = new ReserveAccount { Address = "xRBX" + Guid.NewGuid().ToString("N")[..30] };
            switch (route)
            {
                case "received transfer":
                    State(uid, body, _owner.Address); HoldCopy(copy);
                    await BlockTransactionValidatorService.ProcessIncomingTransactions(Transfer(_owner.Address, uid, body), new Account { Address = _owner.Address }, 500);
                    break;
                case "reserve received transfer":
                    State(uid, body, reserve.Address); HoldCopy(copy);
                    await BlockTransactionValidatorService.ProcessIncomingReserveTransactions(Transfer(reserve.Address, uid, body), reserve, 500);
                    break;
                case "restore":
                    LocalOwner(); State(uid, body, _owner.Address); HoldCopy(copy);
                    await AccountData.RestoreSmartContractsForAddress(_owner.Address, onlyMissing: true);
                    break;
                case "restore balance pass":
                    LocalOwner(); State(uid, body, "xSomeoneElse", creditTo: 1.5M); HoldCopy(copy);
                    await AccountData.RestoreSmartContractsForAddress(_owner.Address, onlyMissing: true);
                    break;
                case "backfill":
                    LocalOwner(); State(uid, body, _owner.Address); HoldCopy(copy);
                    await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
                    break;
                case "claims brought in line":
                {
                    LocalOwner(); State(uid, body, _owner.Address); HoldCopy(copy);
                    var keep = typeof(BlockTransactionValidatorService).Assembly.GetType("VerifiedXCore.Services.WalletContractWork")!
                        .GetMethod("KeepVaultRecordAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
                    await (Task)keep.Invoke(null, new object[] { _owner.Address, uid })!;
                    break;
                }
                case "backfill refills a record made from the copy":
                    LocalOwner(); State(uid, body, _owner.Address); HoldCopy(copy);
                    await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(copy)!, null, _owner.Address); // as before the fix
                    Assert.Equal("tb1qattacker", VBTCContractV2.GetContract(uid)!.DepositAddress);
                    await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(route));
            }

            Assert.Equal("tb1qfixture", VBTCContractV2.GetContract(uid)?.DepositAddress);
        }

        /// <summary>
        /// A vault read from its code holds what it says of itself as its own class, whether the code names one feature or
        /// several (each is read by code of its own), so nothing has to read it back from text.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AVaultReadFromItsCode_HoldsItsFeatureAsItsOwnClass(bool namesSeveral)
        {
            var body = Vault(NewUid());
            if (namesSeveral)
            {
                // The generator writes a vault with its one feature only; code written by hand can name more.
                var code = Encoding.Unicode.GetString(SmartContractUtility.Decompress(body.FromBase64ToByteArray()));
                var one = $"let Features = \"{(int)FeatureName.TokenizationV2}\"";
                Assert.Contains(one, code);
                body = Encoding.Unicode.GetBytes(code.Replace(one, $"let Features = \"{(int)FeatureName.TokenizationV2}:{(int)FeatureName.TokenizationV2}\"")).ToCompress().ToBase64();
            }

            var vault = SmartContractMain.GenerateSmartContractInMemory(body)!;

            Assert.Equal(namesSeveral ? 2 : 1, vault.Features!.Count);
            var said = VerifiedXCore.Bitcoin.Services.VBTCService.VaultFeature(vault);
            Assert.NotNull(said);
            Assert.Same(vault.Features[0].FeatureFeatures, said);
            Assert.Equal("tb1qfixture", said!.DepositAddress);
        }

        /// <summary>A record that matches the chain's vault in all but the contract it links to is filled again from the vault.</summary>
        [Fact]
        public async Task TheStartupBackfill_RefillsARecordWhoseLinkedContractDiffersFromTheChainsVault()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = Vault(uid);
            LocalOwner(); State(uid, body, _owner.Address); HoldCopy(body);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null, _owner.Address);
            var record = VBTCContractV2.GetContract(uid)!;
            Assert.True(string.IsNullOrEmpty(record.LinkedContractUID));
            record.LinkedContractUID = "stale-link:1";
            VBTCContractV2.GetDb().Update(record);

            await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts();

            var after = VBTCContractV2.GetContract(uid)!;
            Assert.True(string.IsNullOrEmpty(after.LinkedContractUID), $"the record still links to {after.LinkedContractUID}");
            Assert.Equal("tb1qfixture", after.DepositAddress);
        }

        /// <summary>Saves a withdrawal into a contract's record, as another request does while the backfill runs.</summary>
        private static void AWithdrawalIsSaved(string uid)
        {
            var record = VBTCContractV2.GetContract(uid)!;
            record.WithdrawalHistory = new List<VBTCWithdrawalHistory> { new VBTCWithdrawalHistory { RequestHash = "saved-meanwhile", Amount = 0.1M, BTCDestination = "tb1qdest" } };
            VBTCContractV2.GetDb().Update(record);
        }

        /// <summary>
        /// The backfill finds the record of a contract that is no vault and holds nothing of this node's own; before it removes it,
        /// another request saves a withdrawal into it. The record stays, with the withdrawal.
        /// </summary>
        [Fact]
        public async Task TheStartupBackfill_DoesNotRemoveARecord_IntoWhichAWithdrawalIsSavedBeforeItsRemoval()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VaultBodyWithAConversion(uid);
            LocalOwner(); State(uid, body, _owner.Address); HoldCopy(body);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null, _owner.Address);
            var interleaved = 0;
            VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = id => { if (id == uid) { interleaved++; AWithdrawalIsSaved(uid); } };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }

            Assert.Equal(1, interleaved);
            Assert.Equal("saved-meanwhile", Assert.Single(VBTCContractV2.GetContract(uid)!.WithdrawalHistory).RequestHash);
        }

        /// <summary>
        /// The backfill fills a vault's record again from the chain's vault; before it writes, another request saves a withdrawal
        /// into the record. The record says what the chain's vault says, and keeps the withdrawal.
        /// </summary>
        [Fact]
        public async Task TheStartupBackfill_RefillsAVaultsRecordInPlace_KeepingAWithdrawalSavedMeanwhile()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = Vault(uid);
            var copy = ContractGivingTheVaultsId(uid);
            LocalOwner(); State(uid, body, _owner.Address); HoldCopy(copy);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(copy)!, null, _owner.Address); // filled from the copy
            var interleaved = 0;
            VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = id => { if (id == uid) { interleaved++; AWithdrawalIsSaved(uid); } };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }

            var record = VBTCContractV2.GetContract(uid)!;
            Assert.Equal(1, interleaved);
            Assert.Equal("tb1qfixture", record.DepositAddress);
            Assert.Equal("saved-meanwhile", Assert.Single(record.WithdrawalHistory).RequestHash);
            Assert.Single(VBTCContractV2.GetDb().Find(x => x.SmartContractUID == uid));
        }

        /// <summary>
        /// A record of a vault this node made or expects (its creating transaction or its FROST package is there) holds the key
        /// this node expects. A vault with another key under that id on the chain does not overwrite it: the record stays as it
        /// was, so what compares the chain's key with the expected one still finds them different. Also when the creating
        /// transaction is saved between the backfill's look and its write.
        /// </summary>
        [Theory]
        [InlineData("create tx")]
        [InlineData("frost package")]
        [InlineData("create tx saved meanwhile")]
        public async Task TheStartupBackfill_NeverOverwritesTheKeyOfAVaultThisNodeMadeOrExpects(string held)
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = Vault(uid); // the chain's vault: key 02aa…
            var expectedKey = "02" + new string('b', 64);
            LocalOwner(); State(uid, body, _owner.Address); HoldCopy(body);
            await VBTCContractV2.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body)!, null, _owner.Address);
            var record = VBTCContractV2.GetContract(uid)!;
            record.FrostGroupPublicKey = expectedKey; // the pending companion's key this node expects
            if (held == "create tx") record.CreateTxHash = "create";
            if (held == "frost package") record.FrostPubkeyPackage = "package";
            VBTCContractV2.GetDb().Update(record);
            if (held == "create tx saved meanwhile")
                VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = id =>
                {
                    if (id != uid) return;
                    var now = VBTCContractV2.GetContract(uid)!;
                    now.CreateTxHash = "create";
                    VBTCContractV2.GetDb().Update(now);
                };
            try { await VerifiedXCore.Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); }
            finally { VerifiedXCore.Bitcoin.Services.VBTCService.BeforeRecordWriteForTests = null; }

            var after = VBTCContractV2.GetContract(uid)!;
            Assert.Equal(expectedKey, after.FrostGroupPublicKey);
            Assert.NotEqual(SmartContractStateTrei.GetSmartContractHeader(uid)!.ContractData, ""); // the chain's vault is still there
        }

        [Fact]
        public async Task AReceivedVault_StillKeepsItsVaultRecord()
        {
            Globals.PathAuditRulesHeight = 0;
            var uid = NewUid();
            var body = VbtcTestContracts.VaultContractData(uid, "xSender", "tb1qfixture");

            await ReceiveHeld(uid, body, "xReceiver" + Guid.NewGuid().ToString("N")[..8]);

            Assert.NotNull(VBTCContractV2.GetContract(uid));
        }
    }
}
