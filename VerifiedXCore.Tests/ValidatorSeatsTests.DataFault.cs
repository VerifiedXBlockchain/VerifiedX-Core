using System.Linq;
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

        /// <summary>
        /// From the rule a registration's or heartbeat's IsS3C is a JSON boolean, null or absent; anything else is refused, at
        /// admission and in a block. Below it the same data is judged as before.
        /// </summary>
        [Theory]
        [InlineData("1", false)]
        [InlineData("2", false)]
        [InlineData("1.0", false)]
        [InlineData("\"true\"", false)]
        [InlineData("73786976294838206464", false)]
        [InlineData("{}", false)]
        [InlineData("true", true)]
        [InlineData("false", true)]
        [InlineData("null", true)]
        [InlineData(null, true)]
        public async Task FromTheRule_IsS3C_IsAJsonBooleanOrNothing(string? value, bool accepted)
        {
            var prior = Globals.CsReportV3RulesHeight;
            try
            {
                Globals.CsReportV3RulesHeight = 700;
                var who = _old[4];
                var field = value == null ? "" : $",\"IsS3C\":{value}";
                foreach (var type in new[] { TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_REGISTER })
                {
                    var tx = HeartbeatWithData(who, $"{{\"ValidatorAddress\":\"{who.Address}\",\"IPAddress\":\"8.8.8.8\",\"FrostPublicKey\":\"{who.Pub}\"{field}}}");
                    tx.TransactionType = type;
                    tx.Build();
                    tx.Signature = SignatureService.CreateSignature(tx.Hash, who.Key, who.Pub);

                    var (atRule, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, 700);
                    if (accepted) Assert.NotEqual("IsS3C must be true, false or absent.", why);
                    else Assert.Equal("IsS3C must be true, false or absent.", why);
                    Assert.Equal(accepted ? null : "IsS3C must be true, false or absent.", TransactionValidatorService.DeclaredS3CRefusal(Newtonsoft.Json.Linq.JObject.Parse(tx.Data), 700));

                    var (_, below) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, 699);
                    Assert.NotEqual("IsS3C must be true, false or absent.", below);
                }
            }
            finally { Globals.CsReportV3RulesHeight = prior; }
        }

        /// <summary>From the rule the seats read IsS3C as a JSON boolean only; below it as before ("true" in text read as true).</summary>
        [Fact]
        public async Task FromTheRule_TheSeatsReadIsS3C_AsAJsonBooleanOnly()
        {
            var prior = Globals.CsReportV3RulesHeight;
            try
            {
                Globals.CsReportV3RulesHeight = 700;
                await BondEveryone();
                long h = 560;
                foreach (var v in _old.Take(8)) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
                await Apply(Seats);
                string Data(V v) => $"{{\"ValidatorAddress\":\"{v.Address}\",\"IPAddress\":\"8.8.8.8\",\"FrostPublicKey\":\"{v.Pub}\",\"IsS3C\":\"true\"}}";

                await Apply(650, HeartbeatWithData(_old[5], Data(_old[5])));   // below the rule: text "true" reads as true
                Assert.True(ValidatorSeats.Row(_old[5].Address)!.IsS3C || ValidatorSeats.Row(_old[5].Address)!.LeaveToS3C);
                await Apply(700, HeartbeatWithData(_old[6], Data(_old[6])));   // from the rule: text is not a boolean
                Assert.False(ValidatorSeats.Row(_old[6].Address)!.IsS3C);
                Assert.False(ValidatorSeats.Row(_old[6].Address)!.LeaveToS3C);
            }
            finally { Globals.CsReportV3RulesHeight = prior; }
        }
    }
}
