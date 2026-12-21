using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// On the FROST port a validator's own slice (a connection's room, the recovery room's place beyond its total, a
    /// budget of checks of its own) goes to an address that holds a locked validator bond at the tip, not to one the
    /// registry lists or one that holds the balance. A validator that has exited keeps it while its bond still holds the
    /// stake, at the address it last named. The bonds here start and move as blocks apply them.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private const string UnbondedAt = "52.20.30.41", ExitedAt = "52.20.30.40";

        private static VfxTx NamingAddress(V v, TransactionType type, long height, string ip) => new()
        {
            TransactionType = type, FromAddress = v.Address, ToAddress = v.Address, Hash = $"{type}-{height}-{v.Address}-{ip}",
            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = ip, FrostPublicKey = v.Pub, IsS3C = false }),
        };

        /// <summary>
        /// A vault whose key every signer holds; <see cref="BtcAttestTestBase.Unfunded"/> (registered, 4,999 VFX) and the
        /// last signer name addresses of their own, the bonds start (the unfunded one's is released at its first look),
        /// someone then sends the unfunded validator the 1 VFX it lacked, and the last signer exits: its stake waits out
        /// its exit, still bonded.
        /// </summary>
        private async Task<(V Exited, V Unbonded)> BondedAndUnbonded()
        {
            await Start();
            await CreateVault(H1 + 1, keyHolders: Signers);
            var exited = Signers[3];
            // Their heartbeats name the addresses, in blocks the registry reads.
            var h = Tip + 1;
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = h, Hash = $"h{h}-{Guid.NewGuid():N}", Transactions = new List<VfxTx>
            {
                NamingAddress(Unfunded, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h, UnbondedAt), NamingAddress(exited, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h, ExitedAt),
            } });
            await Apply(h + FrostConnectionLimits.AddressSettleBlocks + 1); // the addresses settle
            Globals.ValidatorBondGrandfatherHeight = Tip;
            Globals.ValidatorBondHeight = Tip + 1;
            await Apply(Tip + 1);
            await Apply(Tip + 1);
            Assert.True(ValidatorBond.Row(Unfunded.Address)!.Released);
            var account = StateData.GetSpecificAccountStateTrei(Unfunded.Address)!;
            account.Balance = 5_000M;
            StateData.GetAccountStateTrei().UpdateSafe(account);
            Assert.True(VBTCValidatorRegistry.HoldsValidatorBalance(Unfunded.Address));

            var exitAt = Tip + 1;
            var exit = NamingAddress(exited, TransactionType.VBTC_V2_VALIDATOR_EXIT, exitAt, ExitedAt);
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = exitAt, Hash = $"h{exitAt}-{Guid.NewGuid():N}", Transactions = new List<VfxTx> { exit } });
            await Apply(exitAt, exit);
            VBTCValidatorRegistry.InvalidateCache();
            Globals.IsChainSynced = true;
            Assert.Null(VBTCValidatorRegistry.GetValidatorAt(exited.Address, Tip));
            Assert.NotNull(VBTCValidatorRegistry.GetValidatorAt(Unfunded.Address, Tip));
            Assert.True(ValidatorBond.Holds(ValidatorBond.Row(exited.Address), Tip + 1));
            return (exited, Unfunded);
        }

        private (long, long, bool, string) _bondedSlicesPrior;
        private void KeepGlobals() => _bondedSlicesPrior = (Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight, Globals.IsChainSynced, Globals.ValidatorAddress);
        private void PutGlobalsBack() =>
            (Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight, Globals.IsChainSynced, Globals.ValidatorAddress) = _bondedSlicesPrior;

        /// <summary>
        /// A validator the registry lists and that holds the validator balance, but whose bond does not hold it, has no
        /// validator's room for its connections, and its recovery request has no place beyond the recovery room's total; a
        /// bonded validator has both, and one that exited while its stake still waits has its connections' room.
        /// </summary>
        [Fact]
        public async Task ARegisteredButUnbondedCaller_GetsNoValidatorSlice_InTheConnectionPlacesOrTheRecoveryRoom()
        {
            KeepGlobals();
            var held = new List<IDisposable>();
            try
            {
                var (exited, unbonded) = await BondedAndUnbonded();
                var limits = new FrostConnectionLimits(FrostConnectionLimits.FundedValidatorAddresses);
                limits.ReadValidators();
                using (var place = limits.TryAdmit(IPAddress.Parse(UnbondedAt))) Assert.Null(place!.ValidatorAddress);
                using (var place = limits.TryAdmit(IPAddress.Parse("10.0.0.1"))) Assert.Equal("10.0.0.1", place!.ValidatorAddress);
                using (var place = limits.TryAdmit(IPAddress.Parse(ExitedAt))) Assert.Equal(ExitedAt, place!.ValidatorAddress);

                // The recovery room is full of bonded validators' answers, each with its first and second place.
                Globals.ValidatorAddress = Signers[0].Address;
                var answers = FrostPeerKeyBackup.AnswersInProgress;
                for (var i = 0; ; i++)
                {
                    var first = answers.Hold($"xBonded{i}", FrostPeerKeyBackup.AnswerBatchBytes, null, firstPlaceBeyondTotal: true);
                    Assert.True(first.Granted);
                    held.Add(first);
                    var second = answers.Hold($"xBonded{i}", FrostPeerKeyBackup.AnswerBatchBytes, null, firstPlaceBeyondTotal: true);
                    if (!second.Granted) break;
                    held.Add(second);
                    Assert.True(i < 1_000, "the room never filled");
                }
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
                async Task<(HttpStatusCode Status, string Body)> Recover(V requester)
                {
                    var at = TimeUtil.GetTime();
                    var nonce = FrostKeyBackupService.NewRecoveryNonce();
                    var peer = FrostHolderIdentity.Current;
                    var body = JsonConvert.SerializeObject(new
                    {
                        RequesterAddress = requester.Address, PeerAddress = peer, Timestamp = at, Nonce = nonce,
                        Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(requester.Address, peer, at, nonce), requester.Key, requester.Pub),
                    });
                    var answer = await server.CreateClient().PostAsync("/frost/backup/recover", new System.Net.Http.StringContent(body, Encoding.UTF8, "application/json"));
                    return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
                }
                var refused = await Recover(unbonded);
                Assert.True(refused.Status == HttpStatusCode.ServiceUnavailable, refused.Body);
                var bonded = await Recover(Signers[2]);
                Assert.True(bonded.Status == HttpStatusCode.OK, bonded.Body);
            }
            finally
            {
                held.ForEach(place => place.Dispose());
                PutGlobalsBack();
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        private static async Task<(HttpStatusCode Code, JObject Body)> AnnouncePlaced(TestServer server, string query, string from, FrostConnectionLimits.Place? place)
        {
            var context = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = "/frost/holder/address";
                c.Request.QueryString = new QueryString(query);
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                if (place != null) c.Features.Set(place);
            });
            using var reader = new System.IO.StreamReader(context.Response.Body);
            return ((HttpStatusCode)context.Response.StatusCode, JObject.Parse(await reader.ReadToEndAsync()));
        }

        /// <summary>
        /// A holder that has just exited says where it is, from the address it last validated at; no word of it is held
        /// yet. Two networks send forged words naming it until their counts are used: its word from the connection the
        /// FROST server places as a bonded validator's (its bond still holds the stake) is checked within a budget of its own
        /// and kept. Once it has moved, its word from its new address is checked through the forgeries in the same minute,
        /// and its room is where its own newest word says.
        /// </summary>
        [Fact]
        public async Task JunkCanNoLongerEmptyAnExitedHoldersChance_OnTheHolderRoute()
        {
            KeepGlobals();
            var at = TimeUtil.GetTime();
            var now = 1_000_000L;
            var priorNow = BtcReportSignatureBudget.NowMs;
            var priorChecksNow = FrostSignatureChecks.NowMs;
            try
            {
                var (exited, _) = await BondedAndUnbonded();
                BtcReportSignatureBudget.Clear();
                FrostSignatureChecks.Clear();
                BtcReportSignatureBudget.NowMs = () => now;
                FrostSignatureChecks.NowMs = () => now;
                FrostHolderIdentity.ForgetForTests(onDisk: true);
                var limits = new FrostConnectionLimits(FrostConnectionLimits.FundedValidatorAddresses);
                limits.ReadValidators();
                using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());

                for (var source = 0; source < 2; source++)
                {
                    var from = $"52.{source + 2}.0.1";
                    for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                        Assert.Equal(HttpStatusCode.Forbidden, (await AnnouncePlaced(server, AnnounceQuery(exited, Spread(from, i), at, signedBy: Signers[0]), Spread(from, i), null)).Code);
                    Assert.Equal(HttpStatusCode.TooManyRequests, (await AnnouncePlaced(server, AnnounceQuery(exited, from, at, signedBy: Signers[0]), from, null)).Code);
                }

                using var place = limits.TryAdmit(IPAddress.Parse(ExitedAt));
                Assert.Equal(ExitedAt, place!.ValidatorAddress);
                var kept = await AnnouncePlaced(server, AnnounceQuery(exited, ExitedAt, at), ExitedAt, place);
                Assert.True(kept.Code == HttpStatusCode.OK, kept.Body.ToString());
                Assert.Equal(ExitedAt, KeptFor(exited));

                // It moves and says so from its new address, in the same minute: checked through the forgeries, and its room
                // follows its own signed word there, which it keeps for as long as its bond holds.
                var moved = await AnnouncePlaced(server, AnnounceQuery(exited, MovedTo, at + 1), MovedTo, null);
                Assert.True(moved.Code == HttpStatusCode.OK, moved.Body.ToString());
                limits.ReadValidators();
                using (var there = limits.TryAdmit(IPAddress.Parse(MovedTo))) Assert.Equal(MovedTo, there!.ValidatorAddress);
                using (var before = limits.TryAdmit(IPAddress.Parse(ExitedAt))) Assert.Null(before!.ValidatorAddress);
            }
            finally
            {
                BtcReportSignatureBudget.NowMs = priorNow;
                FrostSignatureChecks.NowMs = priorChecksNow;
                BtcReportSignatureBudget.Clear();
                FrostSignatureChecks.Clear();
                FrostHolderIdentity.ForgetForTests(onDisk: true);
                PutGlobalsBack();
                VBTCValidatorRegistry.InvalidateCache();
            }
        }
    }
}
