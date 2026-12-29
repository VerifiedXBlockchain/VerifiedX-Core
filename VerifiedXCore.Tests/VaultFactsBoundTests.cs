using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Bitcoin.FROST;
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
    /// What VBTCService keeps of a vault it has read (its deposit address, whether it is S3C, its holders) names each holder
    /// once, whatever the vault's code repeats, and the table is bounded in bytes: facts heavier than any vault its key
    /// ceremony could make are answered and not kept. Every reader answers as it did: who the holders are does not change.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VaultFactsBoundTests : IDisposable
    {
        private const string Deposit = "tb1pvaultfactsdeposit0000000000000000000000000000000000000";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorPathAudit = Globals.PathAuditRulesHeight;
        private readonly string _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly bool _priorIsBlockCaster = Globals.IsBlockCaster;
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _stranger = NewKey();

        public VaultFactsBoundTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vault_facts_bound_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 10_000, Timestamp = TimeUtil.GetTime() };
            Globals.PathAuditRulesHeight = 1; // a vault's code is plain, and its facts are kept
            Globals.ValidatorAddress = "";
            Globals.IsBlockCaster = false;
            foreach (var k in new[] { _owner, _stranger })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 100M, Nonce = 0 });
            VBTCService.ForgetVaultFactsForTests();
        }

        public void Dispose()
        {
            VBTCService.ForgetVaultFactsForTests();
            Globals.PathAuditRulesHeight = _priorPathAudit;
            Globals.LastBlock = _priorLastBlock;
            Globals.ValidatorAddress = _priorValidatorAddress;
            Globals.IsBlockCaster = _priorIsBlockCaster;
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

        private static readonly string[] Holders = { "xVaultFactsHolderA", "xVaultFactsHolderB", "xVaultFactsHolderC" };

        private string StoreVault(IEnumerable<string> snapshot, string deposit = Deposit, string proof = "proof")
        {
            var uid = Guid.NewGuid().ToString("N") + ":1786715889";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.VaultContractData(uid, _owner.Address, deposit, snapshot: snapshot, dkgProof: proof),
                MinterAddress = _owner.Address, OwnerAddress = _owner.Address, SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX>(),
            });
            return uid;
        }

        [Fact]
        public void AChainViewKeepsAnOrdinaryVaultAndReturnsItsListInTheOriginalOrder()
        {
            var listed = Holders.Reverse().ToList();
            var uid = StoreVault(listed);
            var first = VBTCChainView.GetVault(uid)!.Feature;
            Assert.Equal(listed, first.ValidatorAddressesSnapshot);
            Assert.Equal("proof", first.DKGProof);
            Assert.Same(first, VBTCChainView.GetVault(uid)!.Feature);
        }

        /// <summary>How often the code of any contract is run while <paramref name="read"/> goes on.</summary>
        private static int RunsOf(Action read)
        {
            var runs = 0;
            var prior = SmartContractMain.DecompileForTests;
            SmartContractMain.DecompileForTests = _ => System.Threading.Interlocked.Increment(ref runs);
            try { read(); }
            finally { SmartContractMain.DecompileForTests = prior; }
            return runs;
        }

        private static FrostDkgAttestation.Proof CeremonyProof(string hash) => new()
        {
            ProofType = FrostDkgAttestation.ProofType, ContractUID = "vault", GroupPublicKey = "key", TaprootAddress = Deposit, Owner = "owner", Threshold = 2,
            Participants = Holders.ToList(), PublicKeyPackageHash = hash,
            Attestations = Holders.Select(h => new FrostDkgAttestation.Attestation { ValidatorAddress = h, Signature = "c2lnbmVk." + h }).ToList(),
            Round1Proofs = Holders.ToDictionary(h => h, _ => new FrostDkgAttestation.Round1Proof { ConstantTerm = new string('2', 66), PossessionSignature = new string('3', 128) }),
        };

        /// <summary>
        /// A vault whose code repeats its holders and spaces out its proof is kept as its key ceremony writes them: each holder once, in the
        /// canonical order, and the proof as the text of what it parses to. It weighs what any vault of its size does, its readers
        /// get the same answers, and its code is not run again for them.
        /// </summary>
        [Fact]
        public void AVaultThatRepeatsItsHoldersAndSpacesItsProof_IsKeptAsItsCeremonyWritesIt()
        {
            var hash = new string('4', 64);
            var proof = FrostDkgAttestation.Encode(CeremonyProof(hash));
            var spaced = string.Concat(proof.Select(c => c + new string(' ', 100)));
            var uid = StoreVault(Enumerable.Repeat(Holders, 2_000).SelectMany(h => h), proof: spaced);
            var ordinary = StoreVault(Holders, proof: proof);

            var feature = VBTCChainView.GetVault(uid)!.Feature;
            Assert.Equal(Holders, feature.ValidatorAddressesSnapshot);
            Assert.Equal(proof, feature.DKGProof);
            Assert.Equal(Deposit, feature.DepositAddress);
            Assert.Equal(proof, VBTCChainView.GetVault(ordinary)!.Feature.DKGProof);
            Assert.Equal(VBTCChainView.KeptForTests(ordinary), VBTCChainView.KeptForTests(uid));

            Assert.Equal(0, RunsOf(() =>
            {
                Assert.Same(feature, VBTCChainView.GetVault(uid)!.Feature);
                Assert.Equal(Holders, VerifiedXCore.Bitcoin.Attestation.BtcWithdrawalSigner.SignersOf(uid));
            }));
            Assert.Equal(hash, FrostMPCService.AttestedPackageHash(uid));
        }

        /// <summary>What a proof parses to besides what its ceremony writes is left out of the kept text, and what its readers take from it stays.</summary>
        [Fact]
        public void TheKeptProof_HoldsWhatItsCeremonyWrites_HoweverMuchElseTheTextHolds()
        {
            var made = CeremonyProof(new string('4', 64));
            foreach (var a in made.Attestations) a.Signature = a.Signature.Insert(8, new string(' ', 5_000));
            made.Round1Proofs!["none"] = new FrostDkgAttestation.Round1Proof { ConstantTerm = new string('5', 50_000), PossessionSignature = "" };
            var json = JsonConvert.SerializeObject(made).TrimEnd('}') + "}},\"Other\":\"" + new string('o', 50_000) + "\"}";
            var text = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json));
            Assert.NotNull(FrostDkgAttestation.ParseProof(text));

            var kept = FrostDkgAttestation.ProofToKeep(text)!;
            Assert.Equal(FrostDkgAttestation.Encode(CeremonyProof(new string('4', 64))), kept);
            Assert.True(kept.Length <= FrostDkgAttestation.MostProofChars(Holders.Length));

            // A long text that parses to no proof is none to a reader either way; a short one stays as it is.
            Assert.Equal("", FrostDkgAttestation.ProofToKeep(new string('p', 10_000)));
            Assert.Null(FrostDkgAttestation.ParseProof(new string('p', 10_000)));
            Assert.Equal("proof", FrostDkgAttestation.ProofToKeep("proof"));
            Assert.Null(FrostDkgAttestation.ProofToKeep(null));
        }

        /// <summary>More participants or attestations than a ceremony has are still too many in the kept text, so a check that counts them says the same.</summary>
        [Fact]
        public void TheKeptProof_StillHasTooManyParticipantsAndAttestations_WhereTheTextHas()
        {
            var made = CeremonyProof("");
            made.Participants = Enumerable.Range(0, 5_000).Select(i => "xParticipant" + i.ToString("D22")).ToList();
            made.Attestations = made.Participants.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p, Signature = new string('s', 180) }).ToList();
            var kept = FrostDkgAttestation.ProofToKeep(FrostDkgAttestation.Encode(made))!;
            var read = FrostDkgAttestation.ParseProof(kept)!;
            Assert.Equal(FrostDkgAttestation.MaxParticipants + 1, read.Participants.Count);
            Assert.Equal(FrostDkgAttestation.MaxParticipants + 1, read.Attestations.Count);
            Assert.Equal(made.Threshold, read.Threshold);
        }

        /// <summary>The proof of the largest ceremony, each participant with its signature and its possession proof, is kept as it is, for good.</summary>
        [Fact]
        public void TheLargestCeremonysProof_IsKeptAsItIs()
        {
            var made = CeremonyProof(new string('4', 64));
            made.Participants = Enumerable.Range(0, FrostDkgAttestation.MaxParticipants).Select(i => "xParticipant" + i.ToString("D22")).ToList();
            var signature = VerifiedXCore.Services.SignatureService.CreateSignature("message", _owner.Key, _owner.Pub);
            made.Attestations = made.Participants.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p, Signature = signature }).ToList();
            made.Round1Proofs = made.Participants.ToDictionary(p => p, _ => new FrostDkgAttestation.Round1Proof { ConstantTerm = new string('2', 66), PossessionSignature = new string('3', 128) });
            var proof = FrostDkgAttestation.Encode(made);
            Assert.Equal(proof, FrostDkgAttestation.ProofToKeep(proof));

            var uid = StoreVault(made.Participants, proof: proof);
            var kept = VBTCChainView.GetVault(uid)!.Feature;
            Assert.Equal((proof, Deposit), (kept.DKGProof, kept.DepositAddress));
            Assert.Equal(made.Participants, kept.ValidatorAddressesSnapshot);
            Assert.InRange(VBTCChainView.KeptForTests(uid)!.Value, 1, VBTCChainView.MostEntryBytes);
        }

        /// <summary>
        /// A vault can name more holders than any ceremony has, in names no address has. It is kept with one name too many, each no longer than
        /// an address can be, the addresses among them first, and its code is not run again.
        /// </summary>
        [Fact]
        public void AVaultThatNamesMoreThanAnyCeremonyHas_IsKeptWithOneNameTooMany()
        {
            var many = Enumerable.Range(0, 12_000).Select(i => "AVaultFactsHolder" + i.ToString("D6") + new string('h', 64)).Append(_owner.Address).ToList();
            var uid = StoreVault(many);
            var kept = VBTCChainView.GetVault(uid)!.Feature;
            Assert.Equal(many.Take(FrostDkgAttestation.MaxParticipants).Select(n => n[..64]).Append(_owner.Address), kept.ValidatorAddressesSnapshot);
            Assert.InRange(VBTCChainView.KeptForTests(uid)!.Value, 1, VBTCChainView.MostEntryBytes);
            Assert.Equal(0, RunsOf(() => Assert.Same(kept, VBTCChainView.GetVault(uid)!.Feature)));
            Assert.Equal(many, VBTCChainView.GetVaultAsWritten(uid)!.Feature.ValidatorAddressesSnapshot);
        }

        /// <summary>
        /// A character can take up to six in a proof's text, and none that does is in what a ceremony writes. So the kept text is no longer than
        /// the largest ceremony's whatever the names, signatures and values are made of, and none of them is taken for a real one.
        /// </summary>
        [Theory]
        [InlineData('\u0001')]
        [InlineData('"')]
        [InlineData('\u20AC')]
        [InlineData('s')]
        public void TheKeptProof_IsNoLongerThanACeremonys_WhateverItsTextsAreMadeOf(char character)
        {
            const int many = FrostDkgAttestation.MaxParticipants + 1;
            string Text(int length) => new(character, length);
            var made = CeremonyProof(Text(300));
            (made.ProofType, made.ContractUID, made.GroupPublicKey, made.TaprootAddress, made.Owner) = (Text(300), Text(300), Text(300), Text(300), Text(300));
            made.Participants = Enumerable.Range(0, many).Select(i => i.ToString("D4") + Text(60)).ToList();
            made.Attestations = made.Participants.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p, Signature = Text(600) }).ToList();
            made.Round1Proofs = made.Participants.ToDictionary(p => p, _ => new FrostDkgAttestation.Round1Proof { ConstantTerm = new string('2', 66), PossessionSignature = new string('3', 128) });

            var kept = FrostDkgAttestation.ProofToKeep(FrostDkgAttestation.Encode(made))!;
            Assert.InRange(kept.Length, 1, FrostDkgAttestation.MostProofChars(FrostDkgAttestation.MaxParticipants));
            var read = FrostDkgAttestation.ParseProof(kept)!;
            Assert.Equal((many, many, made.Threshold), (read.Participants.Count, read.Attestations.Count, read.Threshold));
            Assert.Equal(character == 's' ? many : 0, read.Round1Proofs!.Count);
        }

        [Fact]
        public void AParticipantNameInADiagnostic_Fits64CharactersAndKeepsWholeCharacters()
        {
            string? Refusal(string name)
            {
                var proof = new FrostDkgAttestation.Proof
                {
                    Round1Proofs = new Dictionary<string, FrostDkgAttestation.Round1Proof> { ["other"] = new() }
                };
                return FrostDkgAttestation.KeyPossessionRefusal(proof, new[] { name }, "group", "vault", "owner");
            }
            const string start = "The key ceremony proof has no valid possession signature from participant ";
            Assert.Equal(start + Holders[0] + ".", Refusal(Holders[0]));
            var prefix = new string('p', 63);
            Assert.Equal(start + prefix + "a.", Refusal(prefix + "ab"));
            Assert.Equal(start + prefix + ".", Refusal(prefix + "🚀"));
        }

        private Transaction StrangersBridgeLock(string uid)
        {
            const long sats = 1_000_000;
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _stranger.Address, ToAddress = _stranger.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_LOCK,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "VBTCBridgeLock()", ContractUID = uid, LockId = Guid.NewGuid().ToString("N"),
                    Amount = sats / 100_000_000M, AmountSats = sats, EvmDestination = "0x" + new string('1', 40),
                }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, _stranger.Key, _stranger.Pub);
            return tx;
        }

        /// <summary>
        /// Bridge locks from someone who holds nothing on vaults whose code repeats their holder list thousands of times: each is
        /// refused, and what is kept of each vault names its three holders once, not the list as the code repeats it.
        /// </summary>
        [Fact]
        public async Task RefusedLocksOnVaultsThatRepeatTheirHolders_KeepEachHolderOnce()
        {
            var repeated = Enumerable.Repeat(Holders, 2_000).SelectMany(h => h).ToList();
            var vaults = Enumerable.Range(0, 5).Select(_ => StoreVault(repeated)).ToList();

            foreach (var uid in vaults)
            {
                using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(StrangersBridgeLock(uid));
                    Assert.False(ok);
                    Assert.Contains("Insufficient vBTC balance", why); // refused after the vault was read as one, and as not S3C
                }
            }

            // Each vault kept whole, with exactly its three holders: an admission read keeps one entry a vault, of an honest
            // three-holder vault's weight, and its holders are then answered from it without the code being run.
            var one = VBTCService.VaultFactsBytes(Deposit, Holders);
            Assert.Equal((vaults.Count, vaults.Count * one), VBTCService.KeptVaultFactsForTests());
            var runs = 0;
            var prior = SmartContractMain.DecompileForTests;
            SmartContractMain.DecompileForTests = _ => System.Threading.Interlocked.Increment(ref runs);
            try
            {
                foreach (var uid in vaults) Assert.Equal(Holders, VBTCService.ResolveContractSnapshot(uid));
            }
            finally { SmartContractMain.DecompileForTests = prior; }
            Assert.Equal(0, runs);
        }

        /// <summary>A refused bridge lock read as a block's check reads it: under the block's clock, at the block's height.</summary>
        private async Task<bool> LockInABlock(string uid, long height)
        {
            var time = TimeUtil.GetTime();
            using (ContractClock.ForBlock(time, height))
                return (await TransactionValidatorService.VerifyTX(StrangersBridgeLock(uid), false, true, false, null, false, height, time)).Item1;
        }

        /// <summary>A refused bridge lock as admission reads it.</summary>
        private async Task<bool> LockAtAdmission(string uid)
        {
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                return (await TransactionValidatorService.VerifyTX(StrangersBridgeLock(uid))).Item1;
        }

        /// <summary>
        /// The same vaults read at admission (run limits on) and in a block's check below the run-limits height (off) are kept
        /// under one key each: each vault twice, each entry whole, and the two together within one table's byte bound, at the
        /// production bound and at a lowered one.
        /// </summary>
        [Fact]
        public async Task AdmissionAndBlockReads_OfTheSameVaults_StayWithinOneByteBound()
        {
            var priorRunLimits = Globals.ContractRunLimitsHeight;
            var priorBound = VBTCService.VaultFactsWeightPerGenerationForTests;
            var height = Globals.LastBlock.Height + 1;
            var one = VBTCService.VaultFactsBytes(Deposit, Holders);
            try
            {
                Globals.ContractRunLimitsHeight = height + 1_000; // a block here reads without the run limits, admission with them
                var vaults = Enumerable.Range(0, 5).Select(_ => StoreVault(Enumerable.Repeat(Holders, 2_000).SelectMany(h => h))).ToList();

                foreach (var uid in vaults)
                {
                    Assert.False(await LockAtAdmission(uid));
                    Assert.False(await LockInABlock(uid, height));
                }
                Assert.Equal((2 * vaults.Count, 2 * vaults.Count * one), VBTCService.KeptVaultFactsForTests());

                VBTCService.ForgetVaultFactsForTests();
                VBTCService.VaultFactsWeightPerGenerationForTests = 3 * one;
                foreach (var uid in vaults)
                {
                    Assert.False(await LockAtAdmission(uid));
                    Assert.True(VBTCService.KeptVaultFactsForTests().Bytes <= 2 * 3 * one);
                    Assert.False(await LockInABlock(uid, height));
                    Assert.True(VBTCService.KeptVaultFactsForTests().Bytes <= 2 * 3 * one);
                }
                Assert.InRange(VBTCService.KeptVaultFactsForTests().Entries, 4, 6); // the count alone would keep all 10
            }
            finally
            {
                VBTCService.VaultFactsWeightPerGenerationForTests = priorBound;
                Globals.ContractRunLimitsHeight = priorRunLimits;
            }
        }

        /// <summary>
        /// The holders and cancellation voters of a vault that repeats its holders: the same set as its code names, the first
        /// time and from what is kept, and the same as where nothing is kept (below the plain-code rule).
        /// </summary>
        [Fact]
        public void AVaultThatRepeatsItsHolders_HasTheSameHoldersAndVoters_AsItsCodeNames()
        {
            var uid = StoreVault(Enumerable.Repeat(Holders, 50).SelectMany(h => h));
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            var named = ((TokenizationV2Feature)SmartContractMain.ReadStored(state).Features!
                .Single(f => f.FeatureName == FeatureName.TokenizationV2).FeatureFeatures).ValidatorAddressesSnapshot!;
            Assert.Equal(150, named.Count);
            var expected = new HashSet<string>(named);

            Globals.PathAuditRulesHeight = long.MaxValue; // nothing kept: the code's own list
            Assert.Equal(named, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal(expected, VBTCService.ResolveCancellationVoterSet(uid, 10));
            Assert.Equal(0, VBTCService.KeptVaultFactsForTests().Entries);
            Globals.PathAuditRulesHeight = 1;

            var first = VBTCService.ResolveContractSnapshot(uid);
            Assert.Equal(Holders, first); // each once, in the order the code first names it
            Assert.Equal(1, VBTCService.KeptVaultFactsForTests().Entries);
            Assert.Equal(expected, VBTCService.ResolveCancellationVoterSet(uid, 10));
            var kept = VBTCService.ResolveContractSnapshot(uid);
            Assert.Equal(Holders, kept);
            Assert.All(named, h => Assert.Contains(h, kept));
            Assert.DoesNotContain(_stranger.Address, kept);
        }

        /// <summary>An honest vault, each holder named once: its holders read exactly as its code lists them, cold and kept, and its facts are kept.</summary>
        [Fact]
        public void AnHonestVault_ReadsItsHoldersAsListed_AndIsKept()
        {
            var listed = new[] { "xVaultFactsHolderC", "xVaultFactsHolderA", "xVaultFactsHolderB" };
            var uid = StoreVault(listed);

            Assert.Equal(listed, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal(listed, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal(Deposit, VBTCService.ResolveDepositAddress(SmartContractStateTrei.GetSmartContractState(uid)!, null));
            Assert.False(VBTCService.ResolveContractIsS3C(uid));
            var (entries, bytes) = VBTCService.KeptVaultFactsForTests();
            Assert.Equal(1, entries);
            Assert.Equal(VBTCService.VaultFactsBytes(Deposit, listed), bytes);
        }

        private static List<string> MoreHoldersThanACeremonyHas() =>
            Enumerable.Range(0, VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants + 100)
                .Select(i => "xVaultFactsHolder" + i.ToString("D6") + new string('h', 64)).ToList();

        /// <summary>
        /// A vault naming more distinct holders than any key ceremony has: its holders are answered in full every time, and what is
        /// kept of it is its other facts, without the holders.
        /// </summary>
        [Fact]
        public void FactsHeavierThanAnyCeremonysVault_AreAnswered_AndKeptWithoutTheirHolders()
        {
            var many = MoreHoldersThanACeremonyHas();
            Assert.True(VBTCService.VaultFactsBytes(Deposit, many) > VBTCService.MaxKeptVaultFactsBytes);
            var uid = StoreVault(many);

            Assert.Equal(many, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal(new HashSet<string>(many), VBTCService.ResolveCancellationVoterSet(uid, 10));
            Assert.Equal(many, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal((1, VBTCService.VaultFactsBytes(Deposit, null)), VBTCService.KeptVaultFactsForTests());
            Assert.Equal(Deposit, VBTCService.ResolveDepositAddress(SmartContractStateTrei.GetSmartContractState(uid)!, null));
            Assert.False(VBTCService.ResolveContractIsS3C(uid));
        }

        /// <summary>
        /// Twenty refused bridge locks after the first on a vault with more holders than a ceremony has: its code is not run
        /// again for them (they need only whether it is S3C), and its holders are still read in full afterwards.
        /// </summary>
        [Fact]
        public async Task LocksOnAVaultTooHeavyToKeepWhole_DoNotRunItsCodeAgain_AndItsHoldersStillReadInFull()
        {
            var many = MoreHoldersThanACeremonyHas();
            var uid = StoreVault(many);
            var body = SmartContractStateTrei.GetSmartContractState(uid)!.ContractData;
            var runs = 0;
            var prior = SmartContractMain.DecompileForTests;
            SmartContractMain.DecompileForTests = text => { if (text == body) System.Threading.Interlocked.Increment(ref runs); };
            try
            {
                async Task Lock()
                {
                    using (ElectrumCheckScope.Enter(ElectrumCheckMode.PeerAdmission))
                    {
                        var (ok, why) = await TransactionValidatorService.VerifyTX(StrangersBridgeLock(uid));
                        Assert.False(ok);
                        Assert.Contains("Insufficient vBTC balance", why);
                    }
                }
                await Lock();
                var first = runs;
                Assert.True(first >= 1, "the first lock did not read the vault's code: the test proves nothing");
                for (var i = 0; i < 20; i++) await Lock();
                Assert.Equal(first, runs); // none for the twenty after it
            }
            finally { SmartContractMain.DecompileForTests = prior; }

            Assert.Equal(many, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal(new HashSet<string>(many), VBTCService.ResolveCancellationVoterSet(uid, 10));
        }

        /// <summary>The largest facts a ceremony's vault can have, exactly at the most kept, are kept.</summary>
        [Fact]
        public void TheLargestFactsACeremonysVaultCanHave_AreKept()
        {
            var most = Enumerable.Range(0, VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.MaxParticipants)
                .Select(i => ("xVaultFactsHolder" + i.ToString("D6") + new string('h', 64))[..64]).ToList();
            var longest = "tb1p" + new string('q', 252);
            Assert.Equal(VBTCService.MaxKeptVaultFactsBytes, VBTCService.VaultFactsBytes(longest, most));
            var uid = StoreVault(most, longest);
            Assert.Equal(most, VBTCService.ResolveContractSnapshot(uid));
            Assert.Equal((1, VBTCService.MaxKeptVaultFactsBytes), VBTCService.KeptVaultFactsForTests());
        }

        /// <summary>
        /// The table holds no more bytes than two generations of its bound, through the readers of a vault's holders: past the
        /// bound the oldest are let go and the newest kept. The bound is 16 MiB a generation.
        /// </summary>
        [Fact]
        public void TheTableIsBoundedInBytes_AsVaultsAreRead()
        {
            Assert.Equal(16L * 1024 * 1024, VBTCService.VaultFactsBytesPerGeneration);
            Assert.Equal(VBTCService.VaultFactsBytesPerGeneration, VBTCService.VaultFactsWeightPerGenerationForTests);
            var prior = VBTCService.VaultFactsWeightPerGenerationForTests;
            var one = VBTCService.VaultFactsBytes(Deposit, Holders);
            try
            {
                VBTCService.VaultFactsWeightPerGenerationForTests = 3 * one;
                var vaults = Enumerable.Range(0, 12).Select(_ => StoreVault(Holders)).ToList();
                foreach (var uid in vaults)
                {
                    Assert.Equal(Holders, VBTCService.ResolveContractSnapshot(uid));
                    Assert.True(VBTCService.KeptVaultFactsForTests().Bytes <= 2 * 3 * one);
                }
                Assert.InRange(VBTCService.KeptVaultFactsForTests().Entries, 4, 6); // a count of 1,024 alone would keep all 12
                Assert.Equal(Holders, VBTCService.ResolveContractSnapshot(vaults[0])); // let go: read again, the same answer
            }
            finally { VBTCService.VaultFactsWeightPerGenerationForTests = prior; }
        }
    }

    /// <summary>The weighed bound of <see cref="TwoGenerationCache{TKey, TValue}"/>, and its count bound unchanged without one.</summary>
    public class TwoGenerationCacheWeightTests
    {
        [Fact]
        public void AWeighedCache_NeverHoldsMoreThanTwoGenerationsOfWeight()
        {
            var cache = new TwoGenerationCache<int, string>(1_000, 100, s => s.Length);
            for (var i = 0; i < 500; i++)
            {
                cache.Set(i, new string('x', 1 + i % 30));
                Assert.True(cache.ValuesForTests().Sum(v => v.Length) <= 200);
            }
            Assert.True(cache.TryGet(499, out var last) && last.Length == 1 + 499 % 30); // the newest is kept
        }

        [Fact]
        public void AValueHeavierThanAGeneration_IsNotKept_AndWhatItsKeyHeldIsDropped()
        {
            var cache = new TwoGenerationCache<string, string>(10, 100, s => s.Length, StringComparer.Ordinal);
            cache.Set("a", "small");
            cache.Set("b", "other");
            cache.Set("a", new string('x', 101));
            Assert.False(cache.TryGet("a", out _));
            Assert.True(cache.TryGet("b", out var b) && b == "other");
        }

        [Fact]
        public void ReplacingAValue_CountsOnlyTheNewWeight()
        {
            var cache = new TwoGenerationCache<string, string>(10, 100, s => s.Length, StringComparer.Ordinal);
            cache.Set("a", new string('x', 60));
            cache.Set("b", new string('y', 30));
            cache.Set("a", new string('z', 60)); // 60 + 30: the first 60 is no longer held, so this generation stays
            cache.Set("c", new string('w', 50)); // turns that generation old, with "b" in it
            Assert.True(cache.TryGet("b", out _));
            Assert.True(cache.TryGet("a", out var a) && a[0] == 'z');
        }

        [Fact]
        public void TheTestObserver_CountsAReplacedValueStillInTheOldGeneration()
        {
            var cache = new TwoGenerationCache<string, string>(10, 100, s => s.Length, StringComparer.Ordinal);
            cache.Set("a", new string('x', 60));
            cache.Set("b", new string('y', 50)); // turns "a" old
            cache.Set("a", new string('z', 40)); // the old 60 is still held until its generation goes
            Assert.Equal(150, cache.ValuesForTests().Sum(v => v.Length));
        }

        [Fact]
        public void WithoutAWeight_TheCountAloneBoundsIt()
        {
            var cache = new TwoGenerationCache<int, string>(2);
            cache.Set(1, new string('x', 10_000));
            cache.Set(2, new string('x', 10_000));
            cache.Set(3, new string('x', 10_000));
            Assert.True(cache.TryGet(1, out _)); // in the old generation: still held
            cache.Set(4, "x");
            cache.Set(5, "x");
            Assert.False(cache.TryGet(2, out _));
        }
    }
}
