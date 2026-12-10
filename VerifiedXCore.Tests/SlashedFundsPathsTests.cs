using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight the funds paths leave a slashed seat out from the block after its slash, before P's next change
    /// point: its signature on a burn attestation counts for nothing while the seats needed stay two thirds of P, and it
    /// votes on no withdrawal cancellation. Below the gate, and in the block that slashed it, it counts as before. For P of
    /// three to 512 seats.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SlashedFundsPathsTests : IDisposable
    {
        private const long ChangePoint = 400;
        private const long Height = 450;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long, long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.SlashBurnHeight);

        public SlashedFundsPathsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"slashfunds_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.SeatPopulationHeight = 0;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatRolesHeight = 300;
            Globals.SlashBurnHeight = 420;
            ConsensusMessageFormatter.UseGenesisForTests(new string('9', 64));
        }

        public void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.SlashBurnHeight) = _prior;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private sealed record Seat(PrivateKey Key, string Pub, string Address);

        private static Seat NewSeat()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Seat(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static void SeatsInForce(IEnumerable<string> members) =>
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                .Upsert(new SeatSetRow { ChangePointHeight = ChangePoint, Members = members.OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = members.Count() });

        private static void Slash(string address, long at) =>
            DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                .Upsert(new ValidatorBondRow { Address = address, BondedAtHeight = 1, SlashedAtHeight = at });

        [Theory]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(512)]
        public void ASlashedSeatsSignature_CountsForNoBurnAttestation_AndTheNeedStaysTwoThirdsOfP(int n)
        {
            var seats = Enumerable.Range(0, n).Select(_ => NewSeat()).OrderBy(s => s.Address, StringComparer.Ordinal).ToList();
            SeatsInForce(seats.Select(s => s.Address));
            var need = BurnAttestations.Need(n);
            var claim = new BurnAttestations.Claim { BurnHash = "0x" + new string('b', 64), BurnType = BurnAttestations.Refund, AmountSats = 5_000, Burner = "0x" + new string('c', 40) };
            var message = BurnAttestations.Message(claim, ChangePoint);
            BurnAttestations.Parsed By(IEnumerable<Seat> signers) => new(claim, ChangePoint,
                signers.Select(s => new BurnAttestations.SeatSignature { Signer = s.Address, Signature = SignatureService.CreateSignature(message, s.Key, s.Pub) }).ToList());

            // Exactly the seats needed, one of them slashed at block 430.
            var slashed = seats[0];
            Slash(slashed.Address, 430);
            var signers = seats.Take(need).ToList();
            var attestation = By(signers);
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Null(BurnAttestations.Refusal(attestation, Height));                    // below the gate: as before
            Globals.SlashBurnHeight = 420;
            Assert.Contains($"attested by {need - 1} seats that are not slashed; it needs {need} of {n}", BurnAttestations.Refusal(attestation, Height));
            Assert.Null(BurnAttestations.Refusal(attestation, 430));                       // judged in the block that slashed it
            if (n > need)
                Assert.Null(BurnAttestations.Refusal(By(seats.Skip(1).Take(need)), Height));

        }

        /// <summary>
        /// A funded address slashed at block 430 makes no block-producer proof from block 431, and none it sends is accepted:
        /// generation and incoming proofs share the eligibility rule. In the slash block and below the gate it may produce.
        /// </summary>
        [Fact]
        public void ASlashedAddress_ProducesNoBlock_FromTheBlockAfterItsSlash()
        {
            var priorVrf = Globals.VrfSeedHeight;
            try
            {
                Globals.VrfSeedHeight = long.MaxValue;
                var producer = NewSeat();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = producer.Address, Balance = 12_000M, Nonce = 0 });
                Assert.Null(VerifiedXCore.Utilities.ProofUtility.ProducerIneligibility(producer.Address, Height));
                Slash(producer.Address, 430);
                Assert.Null(VerifiedXCore.Utilities.ProofUtility.ProducerIneligibility(producer.Address, 430));
                Assert.Equal(VerifiedXCore.Utilities.VrfSeed.SlashedReason, VerifiedXCore.Utilities.ProofUtility.ProducerIneligibility(producer.Address, 431));
                Assert.Equal(VerifiedXCore.Utilities.VrfSeed.SlashedReason, VerifiedXCore.Utilities.VrfSeed.Ineligibility(producer.Address, Height));
                Globals.SlashBurnHeight = long.MaxValue;
                Assert.Null(VerifiedXCore.Utilities.ProofUtility.ProducerIneligibility(producer.Address, Height));
            }
            finally { Globals.VrfSeedHeight = priorVrf; }
        }

        [Theory]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(512)]
        public void ASlashedSeat_VotesOnNoCancellation(int n)
        {
            var seats = Enumerable.Range(0, n).Select(i => $"xSeat{i:D4}").ToList();
            SeatsInForce(seats);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = "v:1", MinterAddress = "xMinter", OwnerAddress = "xMinter",
                ContractData = VbtcTestContracts.VaultContractData("v:1", "xMinter", "bc1qexample", isS3C: false, snapshot: seats),
            });
            Slash(seats[1], 430);
            Assert.Equal(n, VBTCCancellationVoting.ActiveVoters("v:1", 429).Count);         // the block that slashed it
            var after = VBTCCancellationVoting.ActiveVoters("v:1", Height - 1);
            Assert.Equal(n - 1, after.Count);
            Assert.DoesNotContain(seats[1], after);
            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Equal(n, VBTCCancellationVoting.ActiveVoters("v:1", Height - 1).Count);
        }
    }
}
