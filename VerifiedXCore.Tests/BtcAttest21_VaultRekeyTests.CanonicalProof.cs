using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A re-key's Data is its one canonical text, but the ceremony proof inside it was read leniently: Base64 with line
    /// breaks, and JSON with numbers written as text and members nobody reads. Anyone could copy a pending re-key with its
    /// proof re-spelled or padded under another hash, and the copy installed the same key. From CanonicalReadsHeight the
    /// proof is exactly the text of what it parses to, as the ceremony writes it. Through VerifyTX at the block's height and
    /// at admission, and UpdateTreis; below the height every proof that reads is taken as before.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        [Fact]
        public async Task FromTheHeight_AReKeysProofIsTheOneTextOfWhatItReads_AndBelowItEveryTextThatReadsIsTaken()
        {
            var prior = Globals.CanonicalReadsHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                var honest = RekeyTx(vault.Uid, ceremony.Proof);
                Assert.Equal(ceremony.Proof, FrostDkgAttestation.Encode(FrostDkgAttestation.ParseProof(ceremony.Proof)!));

                var bytes = Convert.FromBase64String(ceremony.Proof);
                var json = JObject.Parse(Encoding.UTF8.GetString(bytes));
                json["Threshold"] = json["Threshold"]!.ToString();        // a number written as text
                json["Padding"] = new string('x', 20_000);                 // a member nobody reads
                // Copies in the proof's own compact text: possession terms nobody reads, the attestations in another order, one
                // attestation's signature in its other form of s.
                FrostDkgAttestation.Proof Parsed() => FrostDkgAttestation.ParseProof(ceremony.Proof)!;
                var padded = Parsed();
                padded.Round1Proofs = new() { [Signers[0].Address] = new FrostDkgAttestation.Round1Proof { ConstantTerm = new string('a', 20_000), PossessionSignature = "" } };
                var reordered = Parsed();
                reordered.Attestations.Reverse();
                var twin = Parsed();
                var sig = VerifiedXCore.EllipticCurve.Signature.fromBase64(twin.Attestations[0].Signature.Split('.')[0]);
                twin.Attestations[0].Signature = new VerifiedXCore.EllipticCurve.Signature(sig.r, VerifiedXCore.EllipticCurve.Curves.secp256k1.N - sig.s).toBase64()
                    + "." + twin.Attestations[0].Signature.Split('.')[1];
                var copies = new[]
                {
                    ("Base64 with line breaks", Convert.ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks)),
                    ("indented, a number as text and a padding member", Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToString(Formatting.Indented)))),
                    ("possession terms nobody reads", FrostDkgAttestation.Encode(padded)),
                    ("the attestations in another order", FrostDkgAttestation.Encode(reordered)),
                    ("an attestation in its other form of s", FrostDkgAttestation.Encode(twin)),
                };
                foreach (var (name, proof) in copies)
                {
                    var copy = RekeyTx(vault.Uid, proof);
                    Assert.NotEqual(honest.Hash, copy.Hash);

                    Globals.CanonicalReadsHeight = Tip + 2;                // below the height: taken, as before
                    var (below, whyBelow) = await Verify(copy, Tip + 1);
                    Assert.True(below, $"{name}: {whyBelow}");

                    Globals.CanonicalReadsHeight = Tip + 1;                // from it: refused, in a block and at admission
                    await Refused(copy, "the re-key's key ceremony proof is not in its canonical form");
                    Assert.Contains("the re-key's key ceremony proof is not in its canonical form", (await TransactionValidatorService.VerifyTX(copy)).Item2);
                }

                // A proof with its lists missing or holding empty entries is refused like any other, in the proof's own text.
                Globals.CanonicalReadsHeight = Tip + 1;
                var noAttestations = Parsed();
                noAttestations.Participants = new();
                noAttestations.Attestations = null!;
                var emptyEntry = Parsed();
                emptyEntry.Attestations[0] = null!;
                var noSignature = Parsed();
                noSignature.Attestations[0].Signature = null!;
                var noParticipants = Parsed();
                noParticipants.Participants = null!;
                foreach (var malformed in new[] { noAttestations, emptyEntry, noSignature, noParticipants })
                    await Refused(RekeyTx(vault.Uid, FrostDkgAttestation.Encode(malformed)), "the re-key's key ceremony proof is not in its canonical form");

                // The proof the ceremony writes is taken from the height, and installs the new key.
                Globals.CanonicalReadsHeight = Tip + 1;
                var (ok, why) = await Verify(honest, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, honest);
                Assert.Equal(ceremony.KeyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);
            }
            finally { Globals.CanonicalReadsHeight = prior; }
        }

        /// <summary>
        /// One participant answers with its attestation in the other form of s (the same signature). The proof the ceremony
        /// builds writes it as the chain takes it, so the re-key installs; the leader's own check refuses a proof that is not
        /// in that form, as block validation does, rather than sending a re-key every node refuses with nobody named.
        /// </summary>
        [Fact]
        public async Task AParticipantsReSpelledAttestation_IsWrittenAsTheChainTakesIt_AndTheReKeyInstalls()
        {
            var prior = Globals.CanonicalReadsHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                var parsed = FrostDkgAttestation.ParseProof(ceremony.Proof)!;
                var sig = VerifiedXCore.EllipticCurve.Signature.fromBase64(parsed.Attestations[0].Signature.Split('.')[0]);
                parsed.Attestations[0].Signature = new VerifiedXCore.EllipticCurve.Signature(sig.r, VerifiedXCore.EllipticCurve.Curves.secp256k1.N - sig.s).toBase64()
                    + "." + parsed.Attestations[0].Signature.Split('.')[1];
                var asReceived = FrostDkgAttestation.Encode(parsed);

                var built = FrostDkgAttestation.BuildProof(parsed.ContractUID, parsed.GroupPublicKey, parsed.TaprootAddress, parsed.Owner, parsed.Threshold,
                    parsed.Participants, parsed.Attestations, parsed.PublicKeyPackageHash);
                Assert.Equal(ceremony.Proof, built);
                Assert.Null(FrostDkgAttestation.RekeyProofSpellingRefusal(FrostDkgAttestation.ParseProof(built)!, built));

                Globals.CanonicalReadsHeight = Tip + 1;
                Assert.Contains("canonical form", FrostDkgAttestation.CeremonyResultError(parsed.ContractUID, parsed.GroupPublicKey, parsed.TaprootAddress, asReceived,
                    parsed.Participants, false, parsed.Owner, rekeyOf: vault.Uid) ?? "");
                var (ok, why) = await Verify(RekeyTx(vault.Uid, built), Tip + 1);
                Assert.True(ok, why);
            }
            finally { Globals.CanonicalReadsHeight = prior; }
        }
    }
}
