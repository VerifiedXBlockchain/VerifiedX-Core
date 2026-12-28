using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin.Secp256k1;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a node keeps in memory of a vault's key ceremony proof: of the possession proofs, one for each participant and in hex, as a
    /// ceremony writes them. So a vault weighs what its participants make of it, and is kept for good.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>A public ceremony's proof among <paramref name="holders"/> for a vault of the minter's.</summary>
        private FrostDkgAttestation.Proof CeremonyOf(IReadOnlyCollection<V> holders, string? groupKey = null)
        {
            var uid = FrostDkgAttestation.NewContractUid();
            groupKey ??= Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var names = FrostDkgAttestation.Canonical(holders.Select(h => h.Address));
            var threshold = FrostDkgAttestation.ThresholdFor(names.Count, 51);
            var package = FrostDkgAttestation.KeyPackageHash("package|" + uid); // the one every participant finished with
            var message = FrostDkgAttestation.Message(uid, groupKey, address, Minter.Address, threshold, names, null, package);
            return FrostDkgAttestation.ParseProof(FrostDkgAttestation.BuildProof(uid, groupKey, address, Minter.Address, threshold, names, holders.Select(h =>
                new FrostDkgAttestation.Attestation { ValidatorAddress = h.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, h.Key, h.Pub) }), package))!;
        }

        private static FrostDkgAttestation.Round1Proof Possession(char character = '2') =>
            new() { ConstantTerm = new string(character, 66), PossessionSignature = new string(character, 128) };

        /// <summary>The text of a proof with white space, which Base64 skips: longer than any ceremony writes it.</summary>
        private static string Spaced(FrostDkgAttestation.Proof proof) => FrostDkgAttestation.Encode(proof) + new string(' ', FrostDkgAttestation.MostProofChars(proof.Participants.Count));

        private VfxTx CreationWith(FrostDkgAttestation.Proof proof, string text) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_CONTRACT_CREATE, new[]
        {
            new
            {
                Function = "Mint()", ContractUID = proof.ContractUID, MD5List = "NA",
                Data = VbtcTestContracts.VaultContractData(proof.ContractUID, Minter.Address, proof.TaprootAddress, proof.GroupPublicKey, snapshot: proof.Participants, dkgProof: text),
            },
        });

        private static (long Bytes, bool ForGood) KeptOf(FrostDkgAttestation.Proof proof)
        {
            Assert.NotNull(VBTCChainView.GetVault(proof.ContractUID));
            return VBTCChainView.KeptForTests(proof.ContractUID)!.Value;
        }

        /// <summary>Entries of nobody that took part, or of a participant but not in hex, are left out: the vault weighs what an ordinary one does.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PossessionProofsNoCeremonyWrites_AreNotKept(bool ofOthers)
        {
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                await Start();
                var ordinary = CeremonyOf(Signers);
                var other = CeremonyOf(Signers);
                other.Round1Proofs = ofOthers
                    ? Enumerable.Range(0, 392).ToDictionary(i => $"xNotAParticipantOfIt{i:D14}", _ => Possession())
                    : other.Participants.ToDictionary(p => p, _ => Possession('\u0001'));
                foreach (var (proof, text) in new[] { (ordinary, FrostDkgAttestation.Encode(ordinary)), (other, Spaced(other)) })
                {
                    var create = CreationWith(proof, text);
                    var (ok, why) = await Verify(create, Tip + 1);
                    Assert.True(ok, why);
                    await Apply(Tip + 1, create);
                    Assert.NotNull(BtcAttestStore.ScriptRowForVault(proof.ContractUID));
                }

                var (usual, kept) = (KeptOf(ordinary), KeptOf(other));
                Assert.True(usual.ForGood && kept.ForGood);
                Assert.InRange(kept.Bytes, 1, usual.Bytes + 1_000);
                var read = FrostDkgAttestation.ParseProof(VBTCChainView.GetVault(other.ContractUID)!.Feature.DKGProof)!;
                Assert.Empty(read.Round1Proofs!);
                Assert.Equal(other.Participants, read.Participants);
                Assert.Equal(other.Attestations.Select(a => a.Signature), read.Attestations.Select(a => a.Signature));
                Assert.Equal(other.Threshold, read.Threshold);
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>A block that counts every key's holders reads each vault from memory, however many entries the vaults' proofs came with.</summary>
        [Fact]
        public async Task ACheckBlock_RunsNoVaultsCodeAgain_WhateverTheirProofsCameWith()
        {
            var prior = (Globals.CeremonyLivenessHeight, Globals.CheckBlockHealthHeight);
            var runs = 0;
            try
            {
                await Start();
                await BondsAndHoldsStart();
                var vaults = Enumerable.Range(0, 30).Select(_ => CeremonyOf(Signers)).ToList();
                foreach (var proof in vaults)
                    proof.Round1Proofs = Enumerable.Range(0, FrostDkgAttestation.MaxParticipants + 1).ToDictionary(i => $"xNotAParticipantOfIt{i:D44}", _ => Possession('\u0001'));
                await Apply(Tip + 1, vaults.Select(proof => CreationWith(proof, FrostDkgAttestation.Encode(proof))).ToArray());
                Globals.CeremonyLivenessHeight = Globals.CheckBlockHealthHeight = Tip + 1;
                var check = await ToTheBlockBeforeACheck(Signers);

                SmartContractMain.DecompileForTests = _ => Interlocked.Increment(ref runs);
                await Apply(check);
                Assert.Equal(0, runs);
                Assert.All(vaults, proof => Assert.Equal(check, BtcAttestStore.ScriptRowForVault(proof.ContractUID)!.HealthCheckedAtVfxHeight));
            }
            finally
            {
                SmartContractMain.DecompileForTests = null;
                (Globals.CeremonyLivenessHeight, Globals.CheckBlockHealthHeight) = prior;
            }
        }

        private static List<VBTCValidator> Active(IEnumerable<V> validators, bool isS3C) =>
            validators.Select(v => new VBTCValidator { ValidatorAddress = v.Address, FrostPublicKey = v.Pub, IsActive = true, IsS3C = isS3C }).ToList();

        /// <summary>A ceremony's own possession proofs all stay when its text is written again, and the kept proof passes the check of a creation.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACeremonysOwnPossessionProofs_AllStay(bool isS3C)
        {
            await Start();
            var holders = Signers.Take(3).ToList();
            var secrets = holders.ToDictionary(h => h.Address, _ => new NBitcoin.Key());
            Assert.True(ECPubKey.TryCombine(Context.Instance, secrets.Values.Select(s => ECPubKey.Create(s.PubKey.ToBytes())).ToList(), out var sum));
            var made = CeremonyOf(holders, Convert.ToHexString(sum!.ToBytes(true)[1..]).ToLowerInvariant());
            made.Round1Proofs = made.Participants.ToDictionary(p => p, p => FrostDkgAttestation.SignPossession(
                $"{{\"coefficients\":[\"{Convert.ToHexString(secrets[p].ToBytes())}\"]}}", made.ContractUID, Minter.Address, made.GroupPublicKey)!);

            await Apply(Tip + 1, CreationWith(made, Spaced(made)));
            var kept = VBTCChainView.GetVault(made.ContractUID)!.Feature;
            Assert.Equal(FrostDkgAttestation.Encode(made), kept.DKGProof);
            kept = new TokenizationV2Feature
            {
                DKGProof = kept.DKGProof, DepositAddress = kept.DepositAddress, FrostGroupPublicKey = kept.FrostGroupPublicKey,
                ValidatorAddressesSnapshot = kept.ValidatorAddressesSnapshot, IsS3C = isS3C,
            };
            Assert.Null(FrostDkgAttestation.Validate(kept, made.ContractUID, Minter.Address, () => Active(holders, isS3C), requireKeyPackageHash: true, requireKeyPossession: true));
        }

        /// <summary>
        /// The largest proof a creation can have, whose signatures still verify as they are padded: white space in their Base64, which it skips, or
        /// leading ones in their keys, which add nothing. Such a vault too is kept for good, with room for the longest name and description.
        /// </summary>
        [Theory]
        [InlineData('\n')]
        [InlineData('1')]
        public async Task TheLargestProofACreationCanHave_IsKeptForGood(char padding)
        {
            await Start();
            var holders = Enumerable.Range(0, FrostDkgAttestation.MaxParticipants).Select(_ => NewKey()).ToList();
            var made = CeremonyOf(holders);
            foreach (var a in made.Attestations) a.Signature = a.Signature.Insert(padding == '1' ? a.Signature.IndexOf('.') + 1 : 8, new string(padding, 512 - a.Signature.Length));
            made.Round1Proofs = made.Participants.ToDictionary(p => p, _ => Possession());
            Assert.All(made.Attestations, a => Assert.Equal(512, a.Signature.Length));
            var text = Spaced(made);
            var feature = new TokenizationV2Feature { DKGProof = text, DepositAddress = made.TaprootAddress, FrostGroupPublicKey = made.GroupPublicKey, ValidatorAddressesSnapshot = made.Participants };
            Assert.Null(FrostDkgAttestation.Validate(feature, made.ContractUID, Minter.Address, () => Active(holders, false), requireKeyPackageHash: true));

            await Apply(Tip + 1, CreationWith(made, text));
            var (bytes, forGood) = KeptOf(made);
            Assert.True(forGood, $"{bytes:N0} of {VBTCChainView.MostEntryBytes:N0} bytes");
            Assert.InRange(bytes, 1, VBTCChainView.MostEntryBytes - 2 * 2 * VBTCChainView.MaxDisplayChars);
            var kept = VBTCChainView.GetVault(made.ContractUID)!.Feature;
            Assert.Null(FrostDkgAttestation.Validate(kept, made.ContractUID, Minter.Address, () => Active(holders, false), requireKeyPackageHash: true));
        }
    }
}
