using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    public partial class ValidatorSeatsTests
    {
        private static Transaction HeartbeatWithData(V v, string data)
        {
            var tx = new Transaction
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, Data = data,
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        /// <summary>
        /// A heartbeat whose IsS3C is an integer too large for a boolean read is applied as far as it goes, the same on every
        /// node, and the block's apply is complete: counted as incomplete, it left every node's state marked unfinished and no
        /// node signed the next block. An honest heartbeat in the next block still applies.
        /// </summary>
        [Theory]
        [InlineData("99999999999999999999")]
        [InlineData("9223372036854775808")]
        public async Task AHeartbeatWithAnOversizedIsS3C_LeavesTheApplyComplete(string number)
        {
            await BondEveryone();
            long h = 560;
            foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            var who = _old[2];
            Assert.Contains(who.Address, Members(Seats));

            var data = $"{{\"ValidatorAddress\":\"{who.Address}\",\"IPAddress\":\"8.8.8.8\",\"FrostPublicKey\":\"{who.Pub}\",\"IsS3C\":{number}}}";
            await Apply(650, HeartbeatWithData(who, data)); // asserts UpdateTreis returned true

            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(650, StateData.StateAppliedThrough);
            Assert.False(ValidatorSeats.Row(who.Address)!.IsS3C);

            await Apply(651, LifecycleTx(_old[3], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            Assert.Equal(651, StateData.StateAppliedThrough);
        }
    }
}
