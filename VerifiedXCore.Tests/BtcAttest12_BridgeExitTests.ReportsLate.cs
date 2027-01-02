using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>Bitcoin has confirmed the payment of an exit and no report says so: the exit's route names it, and the exit, until it is complete.</summary>
        [Fact]
        public async Task ALatePaymentOfAnExit_IsNamed_UntilTheExitIsComplete()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pin = Part(burn, vault.Uid).Pins.Single();
            var at = _btc.Mine(NBitcoin.Transaction.Parse(pin.TxHex, NBitcoin.Network.Main));
            using var heard = new HeardOfBitcoin();
            heard.Lists(vault.Address, pin.Txid, at);
            heard.Tip(at + BtcAttestRules.Depth + BtcReportDelay.LateBlocks);
            Task<JToken> Said() => HeardOfBitcoin.Says(() => new VBTCController().GetBridgeExit(burn));

            var said = await Said();
            Assert.Equal(BtcReportDelay.Delayed, (string)said["Status"]!);
            Assert.EndsWith("Bitcoin has confirmed a transaction of this exit. It is recorded once a report covers it.", (string)said["Warning"]!);
            var named = Assert.Single((JArray)said["WaitingTransactions"]!);
            Assert.Equal(("BridgeExit", pin.Txid, Part(burn, vault.Uid).ExitBurnHash), ((string)named["Kind"]!, (string)named["BitcoinTxid"]!, (string?)named["BaseBurnTxHash"]));

            await Report(at);
            Assert.True(Record(burn).IsComplete);
            Assert.Equal(JTokenType.Null, (await Said()).Type);
        }
    }
}
