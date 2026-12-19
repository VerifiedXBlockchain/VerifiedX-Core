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
    /// From BaseBurnFloorHeight the seats attest a Base burn with the Base block it is in, and no burn below BaseBurnFloorBlock
    /// is attested, so none is paid: a chain restarted with no record of the burns paid before it would otherwise pay each
    /// again. Each seat checks the block on its own read. Below the height the attestation is as before (no block).
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task FromTheFloorHeight_ABurnBelowTheFloor_IsNeitherAttestedNorPaid()
        {
            var prior = (Globals.BaseBurnFloorHeight, Globals.BaseBurnFloorBlock);
            try
            {
                await Start();
                SeatTheCommittee();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
                BurnAttestations.Claim Claim(string burn, long? block) => new()
                {
                    BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner, BaseBlockNumber = block,
                };

                // Below the height: no block named (V1), and one named is refused.
                Globals.BaseBurnFloorHeight = long.MaxValue;
                await RefusedInBlock(Attested(Claim(NewBurn(), 5_000), Signers.Take(3)), "only from the burn floor's height");
                var before = NewBurn();
                await Mine(Attested(Claim(before, null), Signers.Take(3)));
                Assert.Null(BurnAttestations.Row(before, BurnAttestations.BtcExit)!.BaseBlockNumber);

                // From it: the block is named, and none below the floor is attested.
                Globals.BaseBurnFloorHeight = Tip + 1;
                Globals.BaseBurnFloorBlock = 5_000;
                var below = NewBurn();
                await RefusedInBlock(Attested(Claim(below, null), Signers.Take(3)), "names the burn's Base block");
                await RefusedInBlock(Attested(Claim(below, 4_999), Signers.Take(3)), "below the floor");
                await RefusedInBlock(Exit(below, BtcDest, (lockId, vault.Uid, 0.004M)), "is not attested");          // so it is not paid
                var atFloor = NewBurn();
                await Mine(Attested(Claim(atFloor, 5_000), Signers.Take(3)));
                Assert.Equal(5_000, BurnAttestations.Row(atFloor, BurnAttestations.BtcExit)!.BaseBlockNumber);

                // A seat signs the block its own read shows, and none below the floor.
                var me = Signers[0];
                AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
                var (priorAddress, priorSeam) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests);
                Globals.ValidatorAddress = me.Address;
                var read = NewBurn();
                var shownBlock = 6_000L;
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner, BlockNumber = shownBlock }, "");
                BurnAttestations.ResetReadsForTests();
                try
                {
                    var epoch = VerifiedXCore.Services.ValidatorSeats.SetInForceAt(Tip + 1)!.ChangePointHeight;
                    Assert.Contains("Base shows the burn in block 6000", (await BurnAttestations.SignAsync(Claim(read, 5_500), epoch, Signers[1].Address)).Refusal);
                    Assert.NotNull((await BurnAttestations.SignAsync(Claim(read, 6_000), epoch, Signers[1].Address)).Signature);
                    shownBlock = 4_000;
                    var low = NewBurn();
                    Assert.Contains("below the floor", (await BurnAttestations.SignAsync(Claim(low, 4_000), epoch, Signers[1].Address)).Refusal);
                }
                finally
                {
                    (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests) = (priorAddress, priorSeam);
                    BurnAttestations.ResetReadsForTests();
                }
            }
            finally { (Globals.BaseBurnFloorHeight, Globals.BaseBurnFloorBlock) = prior; }
        }
    }
}
