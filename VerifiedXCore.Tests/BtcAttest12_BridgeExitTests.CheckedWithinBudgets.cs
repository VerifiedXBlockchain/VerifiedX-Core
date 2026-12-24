using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Signatures anyone can send are checked only after what costs nothing, and within a budget a source cannot grow by
    /// using more addresses: a copy of a held burn attestation or finality vote is refused at admission before its
    /// signatures are checked; a seat's request to attest a burn is matched against those answered already and then checked
    /// within its caller's budget, the asker at its own address keeping its own; a burn exit's round messages from callers
    /// that are not casters share one budget.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static ValidatorController RouteFrom(string ip) => new()
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Parse(ip) } } },
        };

        private static string TextOf<T>(ActionResult<T> result) => (string?)((result.Result as ObjectResult)?.Value) ?? result.Value?.ToString() ?? "";

        [Fact]
        public async Task ACopyOfAHeldBurnAttestation_IsRefusedAtAdmissionBeforeItsSignaturesAreChecked()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var claim = new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
            var otherAmount = new BurnAttestations.Claim { BurnHash = claim.BurnHash, BurnType = BurnAttestations.BtcExit, AmountSats = 400_001, Destination = BtcDest, Burner = SeatBurner };
            // The burn as the seats attested it, carrying signatures over another amount: each one a check that fails.
            VfxTx Forged() => BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION,
                BurnAttestations.ToData(claim, 1, Signers.Take(3).Select(s => SeatSigns(s, otherAmount, 1))));
            try
            {
                // Not held: its signatures are checked, and refused.
                var (aloneOk, aloneWhy) = await TransactionValidatorService.VerifyTX(Forged());
                Assert.False(aloneOk);
                Assert.Contains("Burn attestation refused", aloneWhy);

                Assert.True(await TransactionData.AddToPool(Attested(claim, Signers.Take(3))));
                // Held: a copy wrapped anew is refused as one, whatever its signatures, before any is checked.
                var (copyOk, copyWhy) = await TransactionValidatorService.VerifyTX(Forged());
                Assert.False(copyOk);
                Assert.Equal("An attestation of this burn is already in the mempool.", copyWhy);
                // Another burn is judged on its own.
                var another = new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner };
                var (anotherOk, anotherWhy) = await TransactionValidatorService.VerifyTX(Attested(another, Signers.Take(3)));
                Assert.True(anotherOk, anotherWhy);
            }
            finally { TransactionData.GetPool().DeleteAll(); }
        }

        [Fact]
        public async Task ACopyOfAHeldFinalityVote_IsRefusedAtAdmissionBeforeAnyVoteIsChecked()
        {
            await Start();
            string Votes(string signature) => "{\"Votes\":[{\"Text\":\"" + "VFX_FINALITY_V1|mainnet:abc:0|60|" + new string('6', 64) + "|61|" + new string('7', 64) + "|" + new string('1', 64) + "|" + Signers[0].Address + "\",\"Signature\":\"" + signature + "\"}]}";
            // Signatures in their one spelling (a mempool takes no other), over another text: each vote is refused once checked.
            string Spelled(string over) => VerifiedXCore.Services.SignatureService.CreateSignature(over, Signers[0].Key, Signers[0].Pub);
            var held = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Votes(Spelled("held")));
            Assert.NotNull(Finality.Parse(held.Data, Tip + 1));
            try
            {
                // Not held: judged in full, and refused for what it is.
                var (aloneOk, aloneWhy) = await TransactionValidatorService.VerifyTX(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Votes(Spelled("junk"))));
                Assert.False(aloneOk);
                Assert.Contains("Finality votes refused", aloneWhy);

                TransactionData.GetPool().InsertSafe(held);
                var (copyOk, copyWhy) = await TransactionValidatorService.VerifyTX(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Votes(Spelled("junk"))));
                Assert.False(copyOk);
                Assert.Equal("A vote this transaction carries is already in the mempool.", copyWhy);
            }
            finally { TransactionData.GetPool().DeleteAll(); }
        }

        [Fact]
        public async Task ASeatsRequestsToAttestABurn_AreCheckedWithinTheCallersBudget_AndTheAskerAtItsOwnAddressKeepsItsOwn()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            var asker = Signers[1];
            const string askersAddress = "52.9.9.9";
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var (priorAddress, priorSeam, priorRegistered, priorNow) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, BtcReportSignatureBudget.RegisteredIpForTests, BtcReportSignatureBudget.NowMs);
            Globals.ValidatorAddress = me.Address;
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => (true, new BaseBridgeService.BurnEventInfo { AmountSats = 1, Destination = BtcDest, Burner = SeatBurner }, "");
            BtcReportSignatureBudget.RegisteredIpForTests = (member, tip) => member == asker.Address ? askersAddress : null;
            var now = 1_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            BtcReportSignatureBudget.Clear();
            BurnAttestations.ResetReadsForTests();
            BurnAttestations.Claim ClaimOf(string b) => new() { BurnHash = b, BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner };
            object Request(BurnAttestations.Claim c, V signer) => new
            {
                Claim = c, Epoch = 1L, Asker = asker.Address, Time = TimeUtil.GetTime(),
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BurnAttestations.AskMessage(c, 1, TimeUtil.GetTime(), asker.Address, me.Address), signer.Key, signer.Pub),
            };
            async Task<JObject> Ask(string from, object body) =>
                JObject.Parse(TextOf(await RouteFrom(from).SignBurnAttestation(System.Text.Json.JsonDocument.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(body)).RootElement)));
            try
            {
                // Junk named for the seat, from many addresses: each source has its minute, and all of them one between them.
                var checkedJunk = 0;
                for (var source = 0; source < 3; source++)
                    for (var i = 0; i < BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                        if (((string?)(await Ask($"203.0.{113 + source}.5", Request(ClaimOf(NewBurn()), Signers[2])))["Message"] ?? "").Contains("not signed by its asker")) checkedJunk++;
                Assert.Equal(BtcReportSignatureBudget.ChecksAMinuteFromOthers, checkedJunk);
                var refusedUnchecked = await Ask("192.0.2.9", Request(ClaimOf(NewBurn()), Signers[2]));
                Assert.Equal(BurnAttestations.AskBudgetRefusal, (string?)refusedUnchecked["Message"]);

                // The asker at its registered address is answered all the same.
                var genuine = Request(ClaimOf(NewBurn()), asker);
                var answer = await Ask(askersAddress, genuine);
                Assert.True((bool?)answer["Success"], (string?)answer["Message"]);
                // A copy of it, from anywhere, is refused as answered before its signature is checked.
                Assert.Contains("answered already", (string?)(await Ask("192.0.2.9", genuine))["Message"]);

                // A minute on, the sources are checked again.
                now += 60_000;
                Assert.Contains("not signed by its asker", (string?)(await Ask("192.0.2.9", Request(ClaimOf(NewBurn()), Signers[2])))["Message"]);
            }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, BtcReportSignatureBudget.RegisteredIpForTests, BtcReportSignatureBudget.NowMs) = (priorAddress, priorSeam, priorRegistered, priorNow);
                BtcReportSignatureBudget.Clear();
                BurnAttestations.ResetReadsForTests();
            }
        }

        [Fact]
        public void ABurnExitsRoundMessages_FromCallersThatAreNotCasters_ShareOneBudget_AndACastersAreNotHeldUp()
        {
            var (priorCasters, priorNow) = (Globals.BlockCasters, BtcReportSignatureBudget.NowMs);
            var now = 1_000_000L;
            BtcReportSignatureBudget.NowMs = () => now;
            BtcReportSignatureBudget.Clear();
            Globals.BlockCasters = new ConcurrentBag<Peers> { new Peers { ValidatorAddress = "xCaster", PeerIP = "10.1.2.3", ValidatorPublicKey = "pk" } };
            var proposal = new BurnExitConsensusService.BurnExitProposal { BaseBurnTxHash = "0x" + new string('a', 64), ProposerCasterAddress = "xCaster", ProposerHash = "h", Timestamp = TimeUtil.GetTime(), Signature = "junk" };
            var confirmation = new BurnExitConsensusService.BurnExitConfirmation { BaseBurnTxHash = proposal.BaseBurnTxHash, ConfirmingCasterAddress = "xCaster", Signature = "junk", Timestamp = TimeUtil.GetTime() };
            bool Refused<T>(ActionResult<T> result) => (result.Result as ObjectResult)?.StatusCode == StatusCodes.Status429TooManyRequests;
            try
            {
                var taken = 0;
                for (var source = 0; source < 3; source++)
                    for (var i = 0; i < BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                        if (!Refused(i % 2 == 0 ? RouteFrom($"203.0.{113 + source}.6").BurnExitProposal(proposal) : RouteFrom($"203.0.{113 + source}.6").BurnExitConfirmation(confirmation))) taken++;
                Assert.Equal(BtcReportSignatureBudget.ChecksAMinuteFromOthers, taken);
                Assert.True(Refused(RouteFrom("192.0.2.10").BurnExitProposal(proposal)));
                Assert.True(Refused(RouteFrom("192.0.2.10").BurnExitConfirmation(confirmation)));
                // A caster's are taken whatever others sent.
                for (var i = 0; i < 2 * BtcReportSignatureBudget.ChecksPerSourceAMinute; i++)
                    Assert.False(Refused(RouteFrom("10.1.2.3").BurnExitProposal(proposal)));
                now += 60_000;
                Assert.False(Refused(RouteFrom("192.0.2.10").BurnExitProposal(proposal)));
            }
            finally
            {
                (Globals.BlockCasters, BtcReportSignatureBudget.NowMs) = (priorCasters, priorNow);
                BtcReportSignatureBudget.Clear();
            }
        }
    }
}
