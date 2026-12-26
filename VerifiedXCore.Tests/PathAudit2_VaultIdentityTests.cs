using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's contract reads the same on every node, at every time (second path audit, 14 October 2026).
    ///
    /// Whether a contract is a vault, where its Bitcoin is, and whether it is an S3C vault were all answered by running
    /// the contract's code. That code can read the node's clock (dateProc, which evolving NFTs use), and a contract with
    /// an evolving feature is handed the node's tip height. So stored code could answer differently on two nodes, or
    /// later than at its creation, when the key-ceremony rule looked at it.
    ///
    /// Transactions are judged as block validation judges them (VerifyTX at a block height) and applied with UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class PathAudit2_VaultIdentityTests : IDisposable
    {
        private const long DkgRule = 50;
        private const long Rule = 200;
        /// <summary>The timestamp of the block a test judges a transaction in, where contract code reads the block's clock.</summary>
        private const long BlockTime = 1_795_000_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorDkgRule = Globals.VbtcV2DkgAttestationHeight;
        private readonly long _priorRule = Globals.PathAuditRulesHeight;
        private readonly long _priorRecord = Globals.BitcoinAttestationRecordHeight;
        private readonly long _priorBurnRule = Globals.VaultBurnRuleHeight;
        private readonly long _priorUidBound = Globals.VaultUidBoundHeight;
        private readonly long _priorRowText = Globals.ContractTextBoundHeight;
        private readonly (long Height, long Prior, long At) _priorRuleTimes = (Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime, Globals.PathAuditRulesBlockTime);
        private (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private List<(PrivateKey Key, string Pub, string Address)> _validators = Enumerable.Range(0, 10).Select(_ => NewKey()).ToList();
        private readonly string _groupKey;
        private string _address;

        public PathAudit2_VaultIdentityTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"pa2identity_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 109 };
            Globals.VbtcV2DkgAttestationHeight = DkgRule;
            Globals.PathAuditRulesHeight = Rule;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 100M, Nonce = 0 });
            long h = 10;
            foreach (var v in _validators)
            {
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = h, Hash = $"h{h}-{Guid.NewGuid():N}",
                    Transactions = new List<Transaction>
                    {
                        new Transaction
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + h,
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = false }),
                        },
                    },
                });
                h++;
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            }
            var xOnly = new NBitcoin.Key().PubKey.ToBytes()[1..];
            _groupKey = Convert.ToHexString(xOnly).ToLowerInvariant();
            _address = FrostDkgAttestation.DeriveTaprootAddress(_groupKey, NBitcoin.Network.Main)!;
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.VbtcV2DkgAttestationHeight = _priorDkgRule;
            Globals.PathAuditRulesHeight = _priorRule;
            Globals.BitcoinAttestationRecordHeight = _priorRecord;
            Globals.VaultBurnRuleHeight = _priorBurnRule;
            Globals.VaultUidBoundHeight = _priorUidBound;
            Globals.ContractTextBoundHeight = _priorRowText;
            (Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime, Globals.PathAuditRulesBlockTime) = _priorRuleTimes;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private SmartContractFeatures VaultFeature(string uid, long proofBlockHeight = 1, int thresholdPercent = 51, bool namesKeyPackage = true)
        {
            var participants = _validators.Select(v => v.Address).ToList();
            var threshold = FrostDkgAttestation.ThresholdFor(participants.Count, thresholdPercent);
            var keyPackageHash = namesKeyPackage ? FrostDkgAttestation.KeyPackageHash("pkp|" + uid) : null; // the package every participant finished with
            var proof = FrostDkgAttestation.BuildProof(uid, _groupKey, _address, _owner.Address, threshold, participants, _validators.Select(v => new FrostDkgAttestation.Attestation
            {
                ValidatorAddress = v.Address,
                Signature = SignatureService.CreateSignature(FrostDkgAttestation.Message(uid, _groupKey, _address, _owner.Address, threshold, participants, keyPackageHash: keyPackageHash), v.Key, v.Pub),
            }), keyPackageHash);
            return new SmartContractFeatures
            {
                FeatureName = FeatureName.TokenizationV2,
                FeatureFeatures = new TokenizationV2Feature
                {
                    AssetName = "vBTC", AssetTicker = "vBTC", DepositAddress = _address, Version = 2, ValidatorAddressesSnapshot = participants,
                    FrostGroupPublicKey = _groupKey, RequiredThreshold = 51, DKGProof = proof, ProofBlockHeight = proofBlockHeight, CeremonyId = uid, ImageBase = "default",
                },
            };
        }

        private string Body(string uid, params SmartContractFeatures[] features) =>
            VbtcTestContracts.BuildContractData(uid, _owner.Address, features.ToList(), name: "vBTC");

        private static string SourceOf(string body) => Encoding.Unicode.GetString(SmartContractUtility.Decompress(Convert.FromBase64String(body)));
        private static string BodyOf(string source) => Encoding.Unicode.GetBytes(source).ToCompress().ToBase64();

        /// <summary>The same vault code with one more line: a read of the node's clock.</summary>
        private static string ReadingTheClock(string body)
        {
            const string anchor = "function GetIsStC() : string";
            var source = SourceOf(body);
            var at = source.IndexOf(anchor, StringComparison.Ordinal);
            Assert.True(at >= 0, "the vault source has no GetIsStC function");
            var brace = source.IndexOf('{', at);
            return BodyOf(source.Insert(brace + 1, "\r\n   var later = dateProc(\"638000000000000000\")"));
        }

        private Transaction Create(string uid, string body, TransactionType type = TransactionType.VBTC_V2_CONTRACT_CREATE, string function = "Mint()", long? time = null)
        {
            var tx = new Transaction
            {
                Timestamp = time ?? TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = type,
                Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Fee = LedgerIntegrityRules.CanonicalDecimal(FeeCalcService.CalculateTXFee(tx)); // the one spelling taken at every height (the tip here is below where a wallet writes it itself)
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        private static async Task<(bool Ok, string Why)> Verify(Transaction tx, long height, long? blockTime = null)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height, blockTime);
            return (ok, why);
        }

        /// <summary>A vault UID made at a given time.</summary>
        private static string UidMadeAt(long time) => $"{Guid.NewGuid():N}:{time}";

        /// <summary>Admission: judged for the block after the tip, by the node's clock.</summary>
        private static async Task<(bool Ok, string Why)> Admit(Transaction tx, long nextHeight)
        {
            Globals.LastBlock = new Block { Height = nextHeight - 1 };
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            return (ok, why);
        }

        private bool IsVaultAtTip(string uid, string body, long tip)
        {
            if (SmartContractStateTrei.GetSmartContractState(uid) == null)
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = _owner.Address, OwnerAddress = _owner.Address, Nonce = 0 });
            Globals.LastBlock = new Block { Height = tip };
            return VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid));
        }

        [Fact]
        public async Task AnHonestVault_IsCreated_AndIsAVault_BeforeAndAfterTheRule()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = Body(uid, VaultFeature(uid));
            Assert.True(LedgerIntegrityRules.ContractCodeIsTimeless(body));
            var (ok, why) = await Verify(Create(uid, body), Rule - 1);
            Assert.True(ok, why);
            (ok, why) = await Verify(Create(uid, body), Rule);
            Assert.True(ok, why);
            Assert.True(IsVaultAtTip(uid, body, Rule - 10));
            Assert.True(IsVaultAtTip(uid, body, Rule + 10));
        }

        [Fact]
        public async Task CodeThatReadsTheClock_IsRefusedInAVault_AndSuchAContractIsNotAVault()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = ReadingTheClock(Body(uid, VaultFeature(uid)));
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(body));

            // Before the rule it was created like any vault: its code could then answer differently later.
            var (ok, why) = await Verify(Create(uid, body), Rule - 1);
            Assert.True(ok, "before the rule this is the hole: " + why);
            (ok, why) = await Verify(Create(uid, body), Rule);
            Assert.False(ok);
            Assert.Contains("must read the same on every node at every time: it calls dateProc()", why);

            // And a contract already in state with such code (made before the rule, or as a plain NFT whose code only
            // later shows the feature) was a vault to every reader; from the rule it is not one.
            Assert.True(IsVaultAtTip(uid, body, Rule - 10));
            Assert.False(IsVaultAtTip(uid, body, Rule + 10));
        }

        /// <summary>
        /// A creator could choose a key that every holder must sign (the proof only had to name a majority or more):
        /// any one holder could then freeze the vault's Bitcoin, and the sweep to a new key needs that same key. From the
        /// rules' height a public vault's key needs at most a re-key's share: 67%, never all (fourth review, round 2).
        /// </summary>
        [Fact]
        public async Task APublicVaultsKey_NeverNeedsAllItsHolders()
        {
            foreach (var (percent, allowed) in new[] { (51, true), (67, true), (80, false), (100, false) })
            {
                var uid = FrostDkgAttestation.NewContractUid();
                var body = Body(uid, VaultFeature(uid, thresholdPercent: percent));
                var (ok, why) = await Verify(Create(uid, body), Rule);
                if (allowed) Assert.True(ok, $"{percent}%: {why}");
                else Assert.Contains("signs with at most 7 of its 10 holders", why);
                // Before the rule, as before.
                (ok, why) = await Verify(Create(uid, body), Rule - 1);
                Assert.True(ok, $"{percent}% before the rule: {why}");
            }
        }

        /// <summary>
        /// From the rules' height a vault's creation proof names the public key package every participant finished with
        /// (each attestation signs it): a creator's coordinator could otherwise give participants different commitments
        /// and create a vault whose key no group of holders can sign with (fourth review, round 3). Before, as before.
        /// </summary>
        [Fact]
        public async Task AVaultsCreation_NamesTheKeyPackageEveryParticipantFinishedWith()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = Body(uid, VaultFeature(uid, namesKeyPackage: false));
            var (ok, why) = await Verify(Create(uid, body), Rule);
            Assert.False(ok);
            Assert.Contains("does not name the public key package", why);
            (ok, why) = await Verify(Create(uid, body), Rule - 1);
            Assert.True(ok, why);
            var named = Body(uid, VaultFeature(uid));
            (ok, why) = await Verify(Create(uid, named), Rule);
            Assert.True(ok, why);
        }

        /// <summary>
        /// Which reading applies is the block's, not the node's tip. A state rebuild at startup replays blocks before the
        /// tip is loaded (the tip read -1, so every block after the rule was read under the old one, and a clock-reading
        /// contract became a "vault" on that node only); a rebuild while running read blocks before the rule under the
        /// new one; and a block is applied after the tip has moved to it (fourth review).
        /// </summary>
        [Fact]
        public void WhichReadingApplies_IsTheBlocksBeingJudged_NotTheNodesTip()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = ReadingTheClock(Body(uid, VaultFeature(uid)));
            bool AsOfBlock(long blockHeight, long tip)
            {
                using (ContractClock.ForBlock(TimeUtil.GetTime(), blockHeight))
                    return IsVaultAtTip(uid, body, tip);
            }
            Assert.False(AsOfBlock(Rule + 10, tip: -1));        // a rebuild at startup, after the rule
            Assert.True(AsOfBlock(Rule - 10, tip: Rule + 500)); // a rebuild while running, before the rule
            Assert.False(AsOfBlock(Rule, tip: Rule));           // the rule's own block, applied after the tip moved to it
            Assert.True(AsOfBlock(Rule - 1, tip: Rule - 1));
            Assert.Null(ContractClock.BlockHeight);             // nothing is left behind outside the block
            Assert.False(IsVaultAtTip(uid, body, Rule));        // outside a block: the next block's reading
            Assert.True(IsVaultAtTip(uid, body, Rule - 2));
        }

        /// <summary>
        /// The clock is not the only thing outside the code. `send` writes to a table that lives as long as the process
        /// and throws on a second call with the same key, so a body using it is read once per process and never again;
        /// `createSig` draws a random number. A vault's code may call what it declares itself and the built-ins known to
        /// be pure, nothing else; and a body is never run as one of the runner's console commands.
        /// </summary>
        [Fact]
        public async Task AVaultsCode_CallsOnlyWhatItDeclares_AndTheBuiltInsKnownToBePure()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var honest = Body(uid, VaultFeature(uid));
            Assert.Null(LedgerIntegrityRules.NotTimelessBecause(honest));

            string With(string line)
            {
                const string anchor = "function GetIsStC() : string";
                var source = SourceOf(honest);
                var brace = source.IndexOf('{', source.IndexOf(anchor, StringComparison.Ordinal));
                return BodyOf(source.Insert(brace + 1, "\r\n   " + line));
            }
            foreach (var (line, named) in new[]
            {
                ("send(\"k|->v\")", "send"), ("var s = createSig(\"m\", \"k\")", "createSig"), ("var r = rand(5)", "rand"),
                ("var later = dateProc(\"638000000000000000\")", "dateProc"), ("var u = somethingNobodyDeclared()", "somethingNobodyDeclared"),
            })
            {
                var body = With(line);
                Assert.Equal($"it calls {named}()", LedgerIntegrityRules.NotTimelessBecause(body));
                var (ok, why) = await Verify(Create(uid, body), Rule);
                Assert.False(ok, $"a vault calling {named}() was created");
                // From the rule a stored contract with such code is not run to ask whether it is a vault: it is not one.
                var stored = Guid.NewGuid().ToString("N") + ":1755000001";
                Assert.False(IsVaultAtTip(stored, body, Rule + 10));
                Assert.Null(VBTCChainView.GetVault(stored));
            }

            // A console command is not a body, whatever the runner would do with it.
            var command = BodyOf("#load C:/somewhere/a-file");
            Assert.Equal("it is a console command, not code", LedgerIntegrityRules.NotTimelessBecause(command));
            Assert.Throws<InvalidOperationException>(() => SmartContractMain.GenerateSmartContractInMemory(command));

            // As a plain NFT's creation (not the vault type) code that is not timeless is not asked whether it makes a
            // vault: it never does, on any node, at any time.
            var nft = Create(uid, With("var later = dateProc(\"638000000000000000\")"));
            nft.TransactionType = TransactionType.NFT_MINT;
            Assert.Null(LedgerIntegrityRules.VbtcV2DkgAttestation(nft, Rule));
        }

        /// <summary>The same vault code with a Token feature beside the vault's.</summary>
        private static string WithATokenFeature(string body)
        {
            string Swap(string source, string line, string with)
            {
                Assert.Contains(line, source);
                return source.Replace(line, with);
            }
            var source = Swap(SourceOf(body), $"let Features = \"{(int)FeatureName.TokenizationV2}\"", $"let Features = \"{(int)FeatureName.Token}:{(int)FeatureName.TokenizationV2}\"");
            return BodyOf(Swap(source, "let AssetName =", string.Join("\r\n", "function GetTokenDetails() : any", "{", "   return getTokenDetails(\"Coin\", \"CN\", 2, 5, false, false, \"\", \"\")", "}", "let AssetName =")));
        }

        /// <summary>
        /// A vault is created with Mint() and not deployed as a token, with every rule of a vault's creation in force: from
        /// ContractTextBoundHeight whatever its code calls, whatever feature stands beside the vault's, and however short its
        /// name. Below the height a body that reads the clock is judged as before; one that does not was refused already.
        /// </summary>
        [Theory]
        [InlineData(false, false, "vBTC")]
        [InlineData(true, false, "vBTC")]
        [InlineData(true, true, "vBTC")]
        [InlineData(true, false, "a name of more than the sixty-four characters a token deploy may declare")]
        public async Task AVaultsBody_IsNotDeployedAsAToken_AndIsCreatedWithMint(bool readsTheClock, bool besideAToken, string name)
        {
            const string refusal = "A vBTC V2 vault is created with Mint(), not deployed as a token.";
            const long height = Rule + 20;
            Globals.BitcoinAttestationRecordHeight = Rule;
            Globals.VaultBurnRuleHeight = Rule;
            Globals.ContractTextBoundHeight = height;

            (string Vault, string Deploy) Bodies(string uid)
            {
                var feature = VaultFeature(uid);
                ((TokenizationV2Feature)feature.FeatureFeatures).AssetName = name;
                var vault = Body(uid, feature);
                var deploy = readsTheClock ? ReadingTheClock(vault) : vault;
                return (vault, besideAToken ? WithATokenFeature(deploy) : deploy);
            }

            // In a block: judged at the block's height and by its clock.
            var mined = UidMadeAt(BlockTime);
            var (minedVault, minedDeploy) = Bodies(mined);
            foreach (var at in new[] { height - 1, height })
            {
                var (created, whyNot) = await Verify(Create(mined, minedVault, time: BlockTime), at, BlockTime);
                Assert.True(created, whyNot);
            }
            Assert.Equal(besideAToken ? new[] { FeatureName.Token, FeatureName.TokenizationV2 } : new[] { FeatureName.TokenizationV2 },
                SmartContractMain.GenerateSmartContractInMemory(minedDeploy).Features!.Select(f => f.FeatureName));
            var sent = FrostDkgAttestation.NewContractUid();
            var (_, sentDeploy) = Bodies(sent);
            foreach (var type in new[] { TransactionType.FTKN_MINT, TransactionType.TKNZ_MINT, TransactionType.NFT_MINT, TransactionType.SC_MINT })
            {
                var deploy = Create(mined, minedDeploy, type, "TokenDeploy()", BlockTime);
                Assert.Equal((false, refusal), await Verify(deploy, height, BlockTime));
                var (ok, why) = await Verify(deploy, height - 1, BlockTime);
                Assert.Equal((readsTheClock, readsTheClock ? "" : refusal), (ok, ok ? "" : why));

                deploy = Create(sent, sentDeploy, type, "TokenDeploy()");
                Assert.Equal((false, refusal), await Admit(deploy, height));
                (ok, _) = await Admit(deploy, height - 1);
                Assert.Equal(readsTheClock, ok);
            }
        }

        private static string Reproof(string proof, Action<FrostDkgAttestation.Proof> change)
        {
            var parsed = FrostDkgAttestation.ParseProof(proof)!;
            change(parsed);
            return FrostDkgAttestation.Encode(parsed);
        }

        /// <summary>A possession entry for each participant, of the lengths a ceremony writes (a public vault's are not checked further).</summary>
        private static Dictionary<string, FrostDkgAttestation.Round1Proof> Possession(FrostDkgAttestation.Proof proof, int termLength = 66) =>
            proof.Participants.ToDictionary(p => p, _ => new FrostDkgAttestation.Round1Proof { ConstantTerm = new string('0', termLength), PossessionSignature = new string('0', 128) });

        private const string ProofRefusal = "A vBTC V2 vault's DKG proof is exactly the text its key ceremony writes.";
        private const string ListRefusal = "A vBTC V2 vault's validator list names each participant of its key ceremony once.";
        private const string LinkRefusal = "A vBTC V2 vault's linked contract is named by its id, at most 100 characters.";

        public static IEnumerable<object?[]> VaultTexts()
        {
            static object?[] Case(string name, string? refusal, Action<TokenizationV2Feature> change) => new object?[] { name, refusal, change };
            yield return Case("as its ceremony writes it", null, _ => { });
            yield return Case("the validators in another order", null, f => f.ValidatorAddressesSnapshot.Reverse());
            yield return Case("with every participant's possession proof", null, f => f.DKGProof = Reproof(f.DKGProof, p => p.Round1Proofs = Possession(p)));
            yield return Case("linked to a contract with the longest id", null, f => f.LinkedContractUID = new string('a', 100));
            yield return Case("linked to more than an id", LinkRefusal, f => f.LinkedContractUID = new string('a', 101));
            yield return Case("a validator named twice", ListRefusal, f => f.ValidatorAddressesSnapshot.Add(f.ValidatorAddressesSnapshot[0]));
            yield return Case("a space in the proof", ProofRefusal, f => f.DKGProof = f.DKGProof.Insert(8, " "));
            yield return Case("a member no proof has", ProofRefusal, f => f.DKGProof = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                Encoding.UTF8.GetString(Convert.FromBase64String(f.DKGProof)).TrimEnd('}') + ",\"Note\":\"x\"}")));
            yield return Case("the attestations in another order", ProofRefusal, f => f.DKGProof = Reproof(f.DKGProof, p => p.Attestations.Reverse()));
            yield return Case("a signature in another spelling", ProofRefusal, f => f.DKGProof = Reproof(f.DKGProof, p => p.Attestations[0].Signature = p.Attestations[0].Signature.Replace(".", ".1")));
            yield return Case("a possession proof one character longer", ProofRefusal, f => f.DKGProof = Reproof(f.DKGProof, p => p.Round1Proofs = Possession(p, termLength: 67)));
            yield return Case("a participant without a possession proof", ProofRefusal, f => f.DKGProof = Reproof(f.DKGProof, p => (p.Round1Proofs = Possession(p)).Remove(p.Participants[0])));
            yield return Case("a possession proof of another's", ProofRefusal, f => f.DKGProof = Reproof(f.DKGProof, p => (p.Round1Proofs = Possession(p))["x"] = p.Round1Proofs.Values.First()));
        }

        /// <summary>
        /// From ContractTextBoundHeight a vault is created with the DKG proof and the validator list its key ceremony writes, and
        /// a linked contract no longer than an id. Below the height each is taken as before.
        /// </summary>
        [Theory]
        [MemberData(nameof(VaultTexts), DisableDiscoveryEnumeration = true)]
        public async Task AVaultIsCreated_WithTheTextsItsCeremonyWrites(string name, string? refusal, Action<TokenizationV2Feature> change)
        {
            const long height = Rule + 20;
            Globals.ContractTextBoundHeight = height;
            Transaction Creation(string uid, long? time)
            {
                var feature = VaultFeature(uid);
                change((TokenizationV2Feature)feature.FeatureFeatures);
                return Create(uid, Body(uid, feature), time: time);
            }

            var mined = Creation(UidMadeAt(BlockTime), BlockTime);
            var (ok, why) = await Verify(mined, height - 1, BlockTime);
            Assert.True(ok, $"{name}, below the height: {why}");
            (ok, why) = await Verify(mined, height, BlockTime);
            Assert.Equal((refusal == null, refusal), (ok, ok ? null : why));

            var sent = Creation(FrostDkgAttestation.NewContractUid(), null);
            (ok, why) = await Admit(sent, height - 1);
            Assert.True(ok, $"{name}, admitted below the height: {why}");
            (ok, why) = await Admit(sent, height);
            Assert.Equal((refusal == null, refusal), (ok, ok ? null : why));
        }

        /// <summary>An S3C vault's ceremony, whose proof carries what shows that its participants hold the key: created on both sides of the height.</summary>
        [Fact]
        public async Task AnS3CVault_IsCreated_WithTheTextsItsCeremonyWrites()
        {
            const long height = Rule + 20;
            Globals.ContractTextBoundHeight = height;
            var pool = Enumerable.Range(0, 3).Select(_ => (Key: NewKey(), Secret: new NBitcoin.Key().ToBytes())).ToList();
            foreach (var (v, i) in pool.Select((p, i) => (p.Key, i)))
            {
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = 30 + i, Hash = $"s{i}-{Guid.NewGuid():N}",
                    Transactions = new List<Transaction>
                    {
                        new Transaction
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "s" + i,
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.2", FrostPublicKey = v.Pub, IsS3C = true }),
                        },
                    },
                });
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            }
            var terms = pool.Select(p => { NBitcoin.Secp256k1.ECPrivKey.TryCreate(p.Secret, out var k); return k!.CreatePubKey(); }).ToList();
            Assert.True(NBitcoin.Secp256k1.ECPubKey.TryCombine(NBitcoin.Secp256k1.Context.Instance, terms, out var sum));
            var groupKey = Convert.ToHexString(sum!.ToBytes(true)[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, NBitcoin.Network.Main)!;
            var uid = UidMadeAt(BlockTime);
            var participants = pool.Select(p => p.Key.Address).ToList();
            var threshold = FrostDkgAttestation.ThresholdFor(3, 51);
            var keyPackageHash = FrostDkgAttestation.KeyPackageHash("pkp|" + uid);
            var message = FrostDkgAttestation.Message(uid, groupKey, address, _owner.Address, threshold, participants, keyPackageHash: keyPackageHash);
            var proof = FrostDkgAttestation.BuildProof(uid, groupKey, address, _owner.Address, threshold, participants,
                pool.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Key.Address, Signature = SignatureService.CreateSignature(message, p.Key.Key, p.Key.Pub) }), keyPackageHash,
                pool.ToDictionary(p => p.Key.Address, p => FrostDkgAttestation.SignPossession(
                    JsonConvert.SerializeObject(new { coefficients = new[] { Convert.ToHexString(p.Secret).ToLowerInvariant() } }), uid, _owner.Address, groupKey)!));

            foreach (var (text, refusal) in new[] { (proof, (string?)null), (proof.Insert(8, " "), ProofRefusal) })
            {
                var tx = Create(uid, VbtcTestContracts.VaultContractData(uid, _owner.Address, address, groupKey, isS3C: true, snapshot: participants, dkgProof: text), time: BlockTime);
                var (ok, why) = await Verify(tx, height - 1, BlockTime);
                Assert.True(ok, why);
                (ok, why) = await Verify(tx, height, BlockTime);
                Assert.Equal((refusal == null, refusal), (ok, ok ? null : why));
            }
        }

        /// <summary>
        /// The rule judges a creation and no vault that exists: one created before the height with texts of another form is read
        /// as before, its proof stands, and its holders and the key they made are the same.
        /// </summary>
        [Fact]
        public async Task AVaultCreatedBeforeTheHeight_IsReadAndSignedForAsBefore()
        {
            const long height = Rule + 20;
            Globals.ContractTextBoundHeight = height;
            var uid = FrostDkgAttestation.NewContractUid();
            var feature = VaultFeature(uid, proofBlockHeight: 100); // a block its ten validators are active at
            var made = (TokenizationV2Feature)feature.FeatureFeatures;
            made.DKGProof = made.DKGProof.Insert(8, " ");
            made.ValidatorAddressesSnapshot.Add(made.ValidatorAddressesSnapshot[0]);
            made.LinkedContractUID = new string('a', 101);
            var body = Body(uid, feature);
            var (ok, why) = await Verify(Create(uid, body), height - 1);
            Assert.True(ok, why);

            foreach (var tip in new[] { height - 5, height + 5 })
            {
                Assert.True(IsVaultAtTip(uid, body, tip));
                var vault = VBTCChainView.GetVault(uid)!;
                Assert.Null(FrostDkgAttestation.Validate(vault.Feature, uid, _owner.Address, () => VBTCValidatorRegistry.GetActiveValidatorsAt(height - 2), requireKeyPackageHash: true));
                Assert.True(Assert.Single(FrostKeyShareBinding.CarriersOf(_groupKey, new List<(string, string)> { (uid, _groupKey) })).Attested);
                Assert.True(FrostDkgGuard.ContractHasAttestedDkgProof(uid));
                Assert.Equal(FrostDkgAttestation.KeyPackageHash("pkp|" + uid), FrostMPCService.AttestedPackageHash(uid));
                Assert.Equal(_validators.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal), FrostDkgAttestation.Canonical(FrostMPCService.GetContractDkgParticipants(uid)));
            }
        }

        /// <summary>The leader of a creation's ceremony asks what the chain will, before the deposit address is shown.</summary>
        [Fact]
        public void ACeremonysResult_IsHeldToTheSameTexts()
        {
            Globals.ContractTextBoundHeight = Rule + 20;
            var uid = FrostDkgAttestation.NewContractUid();
            var made = (TokenizationV2Feature)VaultFeature(uid).FeatureFeatures;
            string? ResultError(string proof, long nextHeight)
            {
                Globals.LastBlock = new Block { Height = nextHeight - 1 };
                return FrostDkgAttestation.CeremonyResultError(uid, _groupKey, _address, proof, made.ValidatorAddressesSnapshot, false, _owner.Address);
            }
            Assert.Null(ResultError(made.DKGProof, Rule + 20));
            Assert.Null(ResultError(made.DKGProof.Insert(8, " "), Rule + 19));
            Assert.Equal(ProofRefusal, ResultError(made.DKGProof.Insert(8, " "), Rule + 20));
        }

        /// <summary>
        /// The wallet's creation routes refuse a linked contract that is no id before they save anything, at any height: the
        /// request corrected and sent again is saved as it was corrected.
        /// </summary>
        [Fact]
        public async Task TheCreationRoutes_RefuseALinkedContractThatIsNoId_BeforeTheySaveAnything()
        {
            Globals.ContractTextBoundHeight = long.MaxValue;
            var uid = FrostDkgAttestation.NewContractUid();
            var made = (TokenizationV2Feature)VaultFeature(uid).FeatureFeatures;
            var ceremonies = (ConcurrentDictionary<string, MPCCeremonyState>)typeof(VBTCController).GetField("_ceremonies", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            ceremonies[uid] = new MPCCeremonyState
            {
                CeremonyId = uid, ContractUID = uid, Status = CeremonyStatus.Completed, OwnerAddress = _owner.Address, DepositAddress = _address, FrostGroupPublicKey = _groupKey,
                DKGProof = made.DKGProof, ValidatorSnapshot = made.ValidatorAddressesSnapshot, ProofBlockHeight = 1, RequiredThreshold = 51, ProgressPercentage = 100, CompletedTimestamp = TimeUtil.GetTime(),
            };
            try
            {
                var api = new VBTCController();
                VBTCContractRawPayload Raw(string linked) => new() { OwnerAddress = _owner.Address, Name = "vBTC", Description = "a vault", CeremonyId = uid, LinkedContractUID = linked };
                var noId = new string('a', 101);
                foreach (var route in new Func<Task<string>>[]
                {
                    () => api.CreateVBTCContract(new VBTCContractPayload { OwnerAddress = _owner.Address, Name = "vBTC", Description = "a vault", CeremonyId = uid, LinkedContractUID = noId }),
                    () => api.CreateVBTCContractRaw(Raw(noId)),
                    () => api.GetRawCreateContractTxData(Raw(noId)),
                })
                {
                    var refused = JObject.Parse(await route());
                    Assert.Equal((false, LinkRefusal), ((bool)refused["Success"]!, (string?)refused["Message"]));
                    Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(uid));
                    Assert.Null(VBTCContractV2.GetContract(uid));
                }

                var id = new string('a', 100);
                var built = JObject.Parse(await api.GetRawCreateContractTxData(Raw(id)));
                Assert.True((bool)built["Success"]!, (string?)built["Message"]);
                Assert.Equal(id, VBTCContractV2.GetContract(uid)!.LinkedContractUID);
            }
            finally { ceremonies.TryRemove(uid, out _); }
        }

        /// <summary>
        /// A node keeps every vault's key and holders in memory; the texts that are only shown are left out, and the name and
        /// description kept up to a length. The contract's code still gives them whole.
        /// </summary>
        [Fact]
        public void WhatANodeKeepsOfAVault_LeavesOutTheTextsThatAreOnlyShown()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var feature = VaultFeature(uid);
            var made = (TokenizationV2Feature)feature.FeatureFeatures;
            (made.AssetName, made.AssetTicker, made.ImageBase, made.LinkedContractUID) = ("An asset", "ASSET", "an image", "a-linked-contract");
            var body = Body(uid, feature);
            Assert.True(IsVaultAtTip(uid, body, Rule));

            var vault = VBTCChainView.GetVault(uid)!;
            Assert.Equal(("", "", "", "", null), (vault.Feature.AssetName, vault.Feature.AssetTicker, vault.Feature.ImageBase, vault.Feature.CeremonyId, vault.Feature.LinkedContractUID));
            Assert.Equal((made.DKGProof, _groupKey, _address, 1L), (vault.Feature.DKGProof, vault.Feature.FrostGroupPublicKey, vault.Feature.DepositAddress, vault.Feature.ProofBlockHeight));
            Assert.Equal(made.ValidatorAddressesSnapshot, vault.Feature.ValidatorAddressesSnapshot);
            Assert.Equal("vBTC", vault.Name);
            Assert.NotEmpty(vault.Description);
            var read = (TokenizationV2Feature)SmartContractMain.GenerateSmartContractInMemory(body).Features!.Single().FeatureFeatures;
            Assert.Equal(("An asset", "ASSET", "an image", uid, "a-linked-contract"), (read.AssetName, read.AssetTicker, read.ImageBase, read.CeremonyId, read.LinkedContractUID));

            var longName = FrostDkgAttestation.NewContractUid();
            Assert.True(IsVaultAtTip(longName, VbtcTestContracts.BuildContractData(longName, _owner.Address, new List<SmartContractFeatures> { VaultFeature(longName) },
                name: new string('n', VBTCChainView.MaxDisplayChars + 1)), Rule));
            Assert.Equal(new string('n', VBTCChainView.MaxDisplayChars), VBTCChainView.GetVault(longName)!.Name);
        }

        [Fact]
        public void AVaultCarriesItsOneFeatureAndNoOther()
        {
            // A second feature is what gives a contract's code something to depend on (an evolving feature is handed the
            // node's tip height). The node's own writer and decompiler do not produce or read a vault with two; the
            // rule does not rest on that.
            var uid = FrostDkgAttestation.NewContractUid();
            var body = Body(uid, VaultFeature(uid));
            var alone = SmartContractMain.GenerateSmartContractInMemory(body);
            Assert.True(LedgerIntegrityRules.VaultCodeIsPlain(alone));

            var withAnother = SmartContractMain.GenerateSmartContractInMemory(body);
            withAnother.Features!.Add(new SmartContractFeatures { FeatureName = FeatureName.Evolving });
            Assert.False(LedgerIntegrityRules.VaultCodeIsPlain(withAnother));

            var notAVault = SmartContractMain.GenerateSmartContractInMemory(VbtcTestContracts.PlainNftContractData);
            Assert.False(LedgerIntegrityRules.VaultCodeIsPlain(notAVault));
            Assert.False(LedgerIntegrityRules.VaultCodeIsPlain(null));
        }

        [Fact]
        public async Task TheProofsBlockHeight_IsNotInTheFuture()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = Body(uid, VaultFeature(uid, proofBlockHeight: 2_000_000_000));
            var (ok, why) = await Verify(Create(uid, body), Rule - 1);
            Assert.True(ok, "before the rule: " + why);
            (ok, why) = await Verify(Create(uid, body), Rule);
            Assert.False(ok);
            Assert.Contains("ProofBlockHeight", why);
            // The block that creates it, or any before: accepted.
            var atCreation = FrostDkgAttestation.NewContractUid();
            (ok, why) = await Verify(Create(atCreation, Body(atCreation, VaultFeature(atCreation, proofBlockHeight: Rule))), Rule);
            Assert.True(ok, why);
        }

        /// <summary>
        /// A vault the chain watches is created within twelve hours of its key ceremony, and never under a UID from
        /// before these rules. Its deposit address exists from the ceremony, and its Bitcoin is watched from about a day
        /// before its creation: a vault created days later could have Bitcoin at its address that no report can credit
        /// and no withdrawal can spend. And a vault burned in the last hours in which burning was possible could be
        /// created again from its old transaction.
        /// </summary>
        [Fact]
        public async Task AWatchedVault_IsCreatedSoonAfterItsCeremony_AndNotUnderAUidFromBeforeTheRules()
        {
            Globals.BitcoinAttestationRecordHeight = Rule;
            Globals.VaultBurnRuleHeight = Rule;   // as released: one fork height
            string UidMade(long secondsAgo) => Guid.NewGuid().ToString("N") + ":" + (TimeUtil.GetTime() - secondsAgo);

            var stale = UidMade(13 * 3600);
            var (ok, why) = await Verify(Create(stale, Body(stale, VaultFeature(stale))), Rule - 1);
            Assert.True(ok, "before the rule: " + why);
            (ok, why) = await Verify(Create(stale, Body(stale, VaultFeature(stale))), Rule);
            Assert.False(ok);
            Assert.Contains("not made within the last 12 hours", why);
            var recent = UidMade(11 * 3600);
            (ok, why) = await Verify(Create(recent, Body(recent, VaultFeature(recent))), Rule);
            Assert.True(ok, why);

            // The block before the rules was mined two hours ago: a UID made before then (or within the hour a UID may be
            // dated ahead) is from before the rules.
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = Rule - 1, Hash = "before-the-rules", Timestamp = TimeUtil.GetTime() - 2 * 3600, Transactions = new List<Transaction>() });
            var fromBefore = UidMade(3 * 3600);
            (ok, why) = await Verify(Create(fromBefore, Body(fromBefore, VaultFeature(fromBefore))), Rule);
            Assert.False(ok);
            Assert.Contains("made before the present rules started", why);
            var fromAfter = UidMade(30 * 60);
            (ok, why) = await Verify(Create(fromAfter, Body(fromAfter, VaultFeature(fromAfter))), Rule);
            Assert.True(ok, why);
        }

        /// <summary>
        /// No vault is created once its key's shares may be deleted (FrostKeyBackupService.AbandonedShareDays after the time its UID
        /// names), in a block or at admission, whatever time its transaction gives itself. The oldest UID a block takes, with the
        /// transaction as old as a block allows and the chain not yet watching the vault, is well inside that.
        /// </summary>
        [Fact]
        public async Task AVault_IsNotCreated_OnceItsKeySharesMayBeDeleted()
        {
            Globals.VaultBurnRuleHeight = Rule;
            const long kept = VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.AbandonedShareDays * 86_400L;
            async Task<(bool Ok, string Why)> InABlock(long uidMade, long sent)
            {
                var uid = UidMadeAt(uidMade);
                return await Verify(Create(uid, Body(uid, VaultFeature(uid)), time: sent), Rule, BlockTime);
            }

            var (ok, why) = await InABlock(BlockTime - kept, BlockTime);
            Assert.False(ok);
            Assert.Contains("was not made within the last 7 days", why);
            (ok, why) = await InABlock(BlockTime - kept, BlockTime - kept);
            Assert.False(ok);
            Assert.Equal(LedgerIntegrityRules.TimestampOutsideItsBlockMessage, why);

            var oldestSent = BlockTime - Globals.MaxTxAgeSeconds - LedgerIntegrityRules.BlockTimeMarginSeconds;
            var oldestUid = oldestSent - LedgerIntegrityRules.VaultUidFreshSeconds;
            (ok, why) = await InABlock(oldestUid, oldestSent);
            Assert.True(ok, why);
            Assert.False((await InABlock(oldestUid - 1, oldestSent)).Ok);
            Assert.False((await InABlock(oldestUid - 1, oldestSent - 1)).Ok);
            Assert.InRange(BlockTime - oldestUid, 0, kept - 14 * 86_400L);

            var now = TimeUtil.GetTime();
            var old = UidMadeAt(now - kept);
            foreach (var sent in new[] { now, now - kept })
                Assert.False((await Admit(Create(old, Body(old, VaultFeature(old)), time: sent), Rule)).Ok);
        }

        /// <summary>
        /// From Globals.VaultUidBoundHeight block validation refuses a vault created under a UID that was not made from the
        /// creating address (FrostDkgAttestation.NewContractUid(owner)), so a UID seen in another owner's key ceremony
        /// cannot be taken first. The creator's own UID is accepted, and below the height nothing changes.
        /// </summary>
        [Fact]
        public async Task AVaultUnderAUidMadeForAnotherAddress_IsRefusedByBlockValidation_FromTheHeight()
        {
            Globals.VaultBurnRuleHeight = DkgRule;   // as released: long before this rule, on every network
            Globals.VaultUidBoundHeight = Rule;
            var someoneElses = FrostDkgAttestation.NewContractUid(_validators[0].Address);
            var (ok, why) = await Verify(Create(someoneElses, Body(someoneElses, VaultFeature(someoneElses))), Rule);
            Assert.False(ok);
            Assert.Contains("made for another address", why);                // refused for every kind of creation
            (ok, why) = await Verify(Create(someoneElses, Body(someoneElses, VaultFeature(someoneElses))), Rule - 1);
            Assert.True(ok, "below the height: " + why);

            var own = FrostDkgAttestation.NewContractUid(_owner.Address);
            (ok, why) = await Verify(Create(own, Body(own, VaultFeature(own))), Rule);
            Assert.True(ok, why);
        }

        /// <summary>
        /// From Globals.VaultUidBoundHeight no contract of any kind is created under a vault UID made for another address: a
        /// plain NFT minted first under a UID seen in an owner's key ceremony would make the owner's vault creation fail.
        /// </summary>
        [Fact]
        public async Task NoContractOfAnyKind_IsCreatedUnderAVaultUidMadeForAnotherAddress_FromTheHeight()
        {
            Globals.VaultUidBoundHeight = Rule;
            var someoneElses = FrostDkgAttestation.NewContractUid(_validators[0].Address);
            var nft = Create(someoneElses, Body(someoneElses), TransactionType.NFT_MINT);
            var (ok, why) = await Verify(nft, Rule);
            Assert.False(ok);
            Assert.Contains("made for another address", why);
            (_, why) = await Verify(nft, Rule - 1);
            Assert.DoesNotContain("made for another address", why ?? "");

            // An ordinary contract's UID (a GUID) is no vault UID, and an address may use a vault UID made for itself.
            var guid = FrostDkgAttestation.NewContractUid();
            Assert.Null(LedgerIntegrityRules.CreatedUidIsNotAnothersVault(Create(guid, Body(guid), TransactionType.NFT_MINT), Rule));
            var own = FrostDkgAttestation.NewContractUid(_owner.Address);
            Assert.Null(LedgerIntegrityRules.CreatedUidIsNotAnothersVault(Create(own, Body(own), TransactionType.NFT_MINT), Rule));
        }

        /// <summary>
        /// A node that does not hold the block before the rules (one started from a copy without it) judges a UID from
        /// before the rules as every other node does: from the time this network's chain has for that block, not by
        /// skipping the check. A node that holds the block reads its own copy.
        /// </summary>
        [Fact]
        public async Task AUidFromBeforeTheRules_IsRefused_AlsoOnANodeWithoutTheBlockBeforeThem()
        {
            Globals.BitcoinAttestationRecordHeight = Rule;
            Globals.VaultBurnRuleHeight = Rule;
            (Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime, Globals.PathAuditRulesBlockTime) = (Rule, TimeUtil.GetTime() - 2 * 3600, TimeUtil.GetTime() - 2 * 3600 + 10);
            string UidMade(long secondsAgo) => Guid.NewGuid().ToString("N") + ":" + (TimeUtil.GetTime() - secondsAgo);
            Assert.Null(BlockchainData.GetBlockByHeight(Rule - 1));

            var fromBefore = UidMade(3 * 3600);
            var (ok, why) = await Verify(Create(fromBefore, Body(fromBefore, VaultFeature(fromBefore))), Rule);
            Assert.False(ok);
            Assert.Contains("made before the present rules started", why);
            var fromAfter = UidMade(30 * 60);
            (ok, why) = await Verify(Create(fromAfter, Body(fromAfter, VaultFeature(fromAfter))), Rule);
            Assert.True(ok, why);

            // The node's own copy, where it holds one, is what it reads; below the rules, nothing stands in for it.
            var held = TimeUtil.GetTime() - 5 * 3600;
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = Rule - 1, Hash = "before-the-rules", Timestamp = held, Transactions = new List<Transaction>() });
            Assert.Equal(held, BlockchainData.PathAuditRulesBlockTime(Rule - 1, Rule));
            Assert.Null(BlockchainData.PathAuditRulesBlockTime(Rule, Rule));
        }

        [Fact]
        public void TwoVaultsWithOneDepositAddress_AreNotCreatedInOneBlock()
        {
            var (first, second, elsewhere) = (FrostDkgAttestation.NewContractUid(), Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime(), Guid.NewGuid().ToString("N") + ":" + (TimeUtil.GetTime() + 1));
            var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // As block validation registers a block's creations, one after the other.
            Assert.Null(LedgerIntegrityRules.RegisterCreationInBlock(Create(first, Body(first, VaultFeature(first))), created, Rule));
            Assert.Contains("same deposit address", LedgerIntegrityRules.RegisterCreationInBlock(Create(second, Body(second, VaultFeature(second))), created, Rule));
            // A contract that is not a vault, and the same pair before the rule: untouched.
            Assert.Null(LedgerIntegrityRules.RegisterCreationInBlock(Create(elsewhere, VbtcTestContracts.BuildContractData(elsewhere, _owner.Address, null)), created, Rule));
            var before = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Assert.Null(LedgerIntegrityRules.RegisterCreationInBlock(Create(first, Body(first, VaultFeature(first))), before, Rule - 1));
            Assert.Null(LedgerIntegrityRules.RegisterCreationInBlock(Create(second, Body(second, VaultFeature(second))), before, Rule - 1));

            // A block's builder leaves the second one out, as its own validation would refuse the block: with the rule
            // in validation only, two such creations in the mempool had every producer build a block it then rejected,
            // for as long as both sat there.
            var (a, b, plain) = (Create(first, Body(first, VaultFeature(first))), Create(second, Body(second, VaultFeature(second))), Create(elsewhere, VbtcTestContracts.BuildContractData(elsewhere, _owner.Address, null)));
            b.FromAddress = "xAnotherSender";
            Globals.LastBlock = new Block { Height = Rule };
            Assert.Equal(new[] { a.Hash, plain.Hash }, TransactionData.DropDuplicateContractCreations(new List<Transaction> { a, b, plain }).Select(t => t.Hash));
            Globals.LastBlock = new Block { Height = Rule - 10 };
            Assert.Equal(3, TransactionData.DropDuplicateContractCreations(new List<Transaction> { a, b, plain }).Count);
            // And a block that carried the pair is a producer's fault, not a sign that this node's state is wrong.
            Assert.False(BlockValidatorService.IsStateCorruptionSignal(LedgerIntegrityRules.SameDepositAddressInBlock));
        }

        [Fact]
        public void WhetherAVaultIsS3C_IsReadFromChainState_NotFromThisNodesOwnRecords()
        {
            var uid = Guid.NewGuid().ToString("N") + ":1755000009";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.VaultContractData(uid, _owner.Address, _address, isS3C: true), MinterAddress = _owner.Address, OwnerAddress = _owner.Address, Nonce = 0,
            });
            // A record this node holds for the same UID says otherwise (a public node writes one for anyone who asks it to
            // build a creation transaction).
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner.Address, DepositAddress = _address, IsS3C = false });
            Assert.True(VBTCService.ResolveContractIsS3C(uid));

            // Not on chain yet: the local record is all there is.
            var pending = Guid.NewGuid().ToString("N") + ":1755000010";
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = pending, OwnerAddress = _owner.Address, DepositAddress = _address, IsS3C = true });
            Assert.True(VBTCService.ResolveContractIsS3C(pending));
        }

        /// <summary>
        /// Who may vote on a vault's cancellation (and the share that decides it) comes from the vault's validator snapshot
        /// on chain, not from a record this node holds for the same UID, which can say otherwise; for a vault on chain
        /// without a snapshot, the public validators vote, whatever a local record says.
        /// </summary>
        [Fact]
        public void TheCancellationVotersOfAVault_AreReadFromChainState_NotFromThisNodesOwnRecords()
        {
            var onChain = new[] { "xSnapshotValidatorA", "xSnapshotValidatorB", "xSnapshotValidatorC" };
            var seeded = new List<string> { "xSeededValidator" };

            var uid = Guid.NewGuid().ToString("N") + ":1755000011";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.VaultContractData(uid, _owner.Address, _address, isS3C: true, snapshot: onChain), MinterAddress = _owner.Address, OwnerAddress = _owner.Address, Nonce = 0,
            });
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = uid, OwnerAddress = _owner.Address, DepositAddress = _address, IsS3C = true, ValidatorAddressesSnapshot = seeded });
            Assert.Equal(onChain, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal(new HashSet<string>(onChain), VBTCService.ResolveCancellationVoterSet(uid, 10));

            var noSnapshot = Guid.NewGuid().ToString("N") + ":1755000012";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = noSnapshot, ContractData = VbtcTestContracts.VaultContractData(noSnapshot, _owner.Address, _address + "x", snapshot: Array.Empty<string>()), MinterAddress = _owner.Address, OwnerAddress = _owner.Address, Nonce = 0,
            });
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = noSnapshot, OwnerAddress = _owner.Address, DepositAddress = _address, ValidatorAddressesSnapshot = seeded });
            Assert.Empty(VBTCService.ResolveContractSnapshot(noSnapshot));
            Assert.DoesNotContain("xSeededValidator", VBTCService.ResolveCancellationVoterSet(noSnapshot, 10));

            // Not on chain yet: the local record is all there is.
            var pending = Guid.NewGuid().ToString("N") + ":1755000013";
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = pending, OwnerAddress = _owner.Address, DepositAddress = _address, ValidatorAddressesSnapshot = seeded });
            Assert.Equal(seeded, VBTCService.ResolveContractSnapshot(pending));

            // A vault burned (its state row removed) whose record this node still holds: its cancellation voters are not
            // read from that record, which a node without it would not have.
            var burned = Guid.NewGuid().ToString("N") + ":1755000014";
            VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = burned, OwnerAddress = _owner.Address, DepositAddress = _address, ValidatorAddressesSnapshot = seeded });
            Assert.DoesNotContain("xSeededValidator", VBTCService.ResolveCancellationVoterSet(burned, 10));
            Assert.DoesNotContain("xSeededValidator", VBTCService.ResolveCancellationVoterSet(burned));
        }
    }
}
