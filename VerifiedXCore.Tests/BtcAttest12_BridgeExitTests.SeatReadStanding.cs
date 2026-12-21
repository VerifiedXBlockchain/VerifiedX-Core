using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A seat's Base reads for burn attestations: an asker whose ids name no burn three times in ten minutes is held to one
    /// read a minute until they age out, an asker in good standing keeps a floor of reads, and this node's own asks are
    /// counted apart. Eight askers flooding fake ids used up the reads every real burn's attestation needed.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task EightAskersFloodingFakeBurns_DoNotStopARealBurnsAttestation()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var (priorAddress, priorSeam, priorClock) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, BurnAttestations.Clock);
            Globals.ValidatorAddress = me.Address;
            var real = NewBurn();
            var now = DateTime.UtcNow;
            BurnAttestations.Clock = () => now;
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == real && !vfxExit
                ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "")
                : (false, null, $"{BaseBridgeService.NotYetOnBase}: {BaseRpc.ReceiptNotFound}");
            BurnAttestations.ResetReadsForTests();
            try
            {
                BurnAttestations.Claim Claim(string burn) => new() { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
                var flooders = Enumerable.Range(0, 8).Select(i => $"flooder{i}").ToList();
                var limited = 0;
                foreach (var flooder in flooders)
                    for (var i = 0; i < 15; i++)
                        if (((await BurnAttestations.SignAsync(Claim(NewBurn()), 1, flooder)).Refusal ?? "").Contains("named no burn")) limited++;
                Assert.True(limited >= 8 * 10, $"{limited} asks held back");                         // each after its first misses

                var honest = await BurnAttestations.SignAsync(Claim(real), 1, Signers[1].Address);
                Assert.True(honest.Signature != null, honest.Refusal);
                BurnAttestations.ResetReadsForTests();
                foreach (var flooder in flooders) for (var i = 0; i < 4; i++) await BurnAttestations.SignAsync(Claim(NewBurn()), 1, flooder);
                var own = await BurnAttestations.SignAsync(Claim(real), 1, me.Address);
                Assert.True(own.Signature != null, own.Refusal);

                // The misses age out: ten minutes on, a flooder's ask of a real burn is read again.
                now = now.AddMinutes(11);
                var other = NewBurn();
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => (hash == real || hash == other) && !vfxExit
                    ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "")
                    : (false, null, $"{BaseBridgeService.NotYetOnBase}: {BaseRpc.ReceiptNotFound}");
                var recovered = await BurnAttestations.SignAsync(Claim(other), 1, flooders[0]);
                Assert.True(recovered.Signature != null, recovered.Refusal);
            }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, BurnAttestations.Clock) = (priorAddress, priorSeam, priorClock);
                BurnAttestations.ResetReadsForTests();
            }
        }

        /// <summary>
        /// A burn the chain has attested already is never attested again, so a seat refuses to sign it before reading Base:
        /// askers repeating real, attested burns spend none of the seat's reads. A burn not yet attested is read and signed.
        /// </summary>
        [Fact]
        public async Task AnAttestedBurn_IsRefusedBeforeAnyBaseRead()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var (priorAddress, priorSeam) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests);
            Globals.ValidatorAddress = me.Address;
            var attested = NewBurn();
            var fresh = NewBurn();
            var reads = 0;
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) =>
            {
                reads++;
                return (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "");
            };
            BurnAttestations.ResetReadsForTests();
            VerifiedXCore.Data.DbContext.DB_BtcAttest.GetCollection<BurnAttestationRow>(BurnAttestations.Collection).Insert(new BurnAttestationRow
            {
                Id = $"{VerifiedXCore.Services.ConsensusMessageFormatter.NormalizeHash(attested)}|{BurnAttestations.BtcExit}", BurnHash = attested, BurnType = BurnAttestations.BtcExit,
                AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner, RecordedAtHeight = Tip,
            });
            try
            {
                BurnAttestations.Claim Claim(string burn) => new() { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
                for (var i = 0; i < 20; i++)
                {
                    var (signature, refusal) = await BurnAttestations.SignAsync(Claim(attested), 1, $"asker{i % 8}");
                    Assert.Null(signature);
                    Assert.Contains("attested already", refusal);
                }
                Assert.Equal(0, reads);
                var signed = await BurnAttestations.SignAsync(Claim(fresh), 1, Signers[1].Address);
                Assert.True(signed.Signature != null, signed.Refusal);
                Assert.True(reads > 0);
            }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests) = (priorAddress, priorSeam);
                BurnAttestations.ResetReadsForTests();
            }
        }

        /// <summary>A refund of an exit to VFX is read first as one to Bitcoin: that read is no miss, and an honest asker's refunds are all signed.</summary>
        [Fact]
        public async Task ValidRefundsOfExitsToVfx_AreNoMisses()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var (priorAddress, priorSeam) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests);
            Globals.ValidatorAddress = me.Address;
            var burns = Enumerable.Range(0, 4).Select(_ => NewBurn()).ToList();
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => burns.Contains(hash) && vfxExit
                ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 5_000, Destination = Minter.Address, Burner = SeatBurner }, "")
                : (false, null, "not a burn of this kind");
            BurnAttestations.ResetReadsForTests();
            try
            {
                foreach (var burn in burns)
                {
                    var answer = await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.Refund, AmountSats = 5_000, Burner = SeatBurner }, 1, Signers[1].Address);
                    Assert.True(answer.Signature != null, answer.Refusal);
                }
            }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests) = (priorAddress, priorSeam);
                BurnAttestations.ResetReadsForTests();
            }
        }
    }
}
