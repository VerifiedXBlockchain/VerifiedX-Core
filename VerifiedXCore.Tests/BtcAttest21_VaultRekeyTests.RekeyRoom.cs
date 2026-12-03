using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The re-key room is shared by every vault. When all its places are taken, the leader whose turn it is for a due
    /// vault's key takes the place of a ceremony whose leader does not hold its own vault's turn; any other leader is
    /// refused as before. Fifty validators renewing starts no longer keep every vault's re-key out.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private async Task<(string Vault, VaultDepositScriptRow Key, List<string> Order)> DueVaultWithTurns()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.True(key.RekeyDueSinceVfxHeight > 0);
            var eligible = stillHere.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            BtcVaultKeyService.Eligible = _ => eligible;
            return (vault.Uid, key, eligible.OrderBy(a => BtcVaultKeyService.Turn(key, a, eligible)).ToList());
        }

        [Fact]
        public async Task OneValidatorAtATime_HoldsADueKeysTurn_RoundTheEligibleInTheirOrder()
        {
            var priorEligible = BtcVaultKeyService.Eligible;
            try
            {
                var (vault, key, order) = await DueVaultWithTurns();
                var due = key.RekeyDueSinceVfxHeight;
                for (var window = 0; window < 2 * order.Count; window++)
                {
                    var tip = due + window * BtcVaultKeyService.TurnBlocks + 7;
                    var holders = order.Where(a => BtcVaultKeyService.HoldsTurn(vault, a, tip)).ToList();
                    Assert.Equal(new[] { order[window % order.Count] }, holders);
                }
                Assert.False(BtcVaultKeyService.HoldsTurn(vault, order[0], due - 1));
                Assert.False(BtcVaultKeyService.HoldsTurn(vault, Signers[3].Address, due)); // left: not eligible
                Assert.False(BtcVaultKeyService.HoldsTurn("no-such-vault", order[0], due));
            }
            finally { BtcVaultKeyService.Eligible = priorEligible; }
        }

        [Fact]
        public async Task AFullReKeyRoom_GivesAPlaceToTheLeaderWhoseTurnItIs_AndRefusesAnyOther()
        {
            var priorEligible = BtcVaultKeyService.Eligible;
            var priorSynced = Globals.IsChainSynced;
            var priorValidator = Globals.ValidatorAddress;
            var opened = new List<string>();
            try
            {
                var (vault, key, order) = await DueVaultWithTurns();
                var tip = Globals.LastBlock.Height;
                var turn = order.Single(a => BtcVaultKeyService.HoldsTurn(vault, a, tip));
                var notTurn = order.First(a => a != turn);
                var participant = order.First(a => a != turn && a != notTurn);
                Globals.IsChainSynced = true;
                Globals.ValidatorAddress = participant;
                VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();

                // Every re-key place held by fifty leaders that hold no vault's turn, two each, for the same vault.
                var now = TimeUtil.GetTime();
                var fillers = new List<DKGSession>();
                for (var i = 0; i < FrostSessionStorage.MAX_REKEY_DKG_SESSIONS; i++)
                {
                    var s = new DKGSession
                    {
                        SessionId = Guid.NewGuid().ToString(), SmartContractUID = "rk-" + Guid.NewGuid().ToString("N"), RekeyOf = vault,
                        LeaderAddress = "xFill" + (i / FrostSessionStorage.MAX_REKEY_DKG_SESSIONS_PER_LEADER), LeaderSigned = true,
                        ParticipantAddresses = order.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent,
                        StartTimestamp = now, LastProgressTimestamp = now, Round1SecretPackage = "secret",
                    };
                    Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
                    fillers.Add(s);
                }

                var client = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()).CreateClient();

                // A leader whose turn it is not: refused for room, and nothing is given up.
                var refused = await PostRekeyStart(client, key, vault, Signer(notTurn), order, opened);
                Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
                Assert.Contains(FrostSessionStorage.RekeyRoomFullReason, refused.Body);
                Assert.All(fillers, f => Assert.False(f.IsAborted));

                // The leader whose turn it is: past the room, and one filler's place is given up for it.
                var admitted = await PostRekeyStart(client, key, vault, Signer(turn), order, opened);
                Assert.True(admitted.Status == HttpStatusCode.OK, $"{admitted.Status}: {admitted.Body}");
                Assert.Single(fillers, f => f.IsAborted);
                Assert.Equal(FrostSessionStorage.MAX_REKEY_DKG_SESSIONS,
                    FrostSessionStorage.DKGSessions.Values.Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime()) && !string.IsNullOrEmpty(s.RekeyOf)));
            }
            finally
            {
                BtcVaultKeyService.Eligible = priorEligible;
                Globals.IsChainSynced = priorSynced;
                Globals.ValidatorAddress = priorValidator;
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            }
        }

        [Fact]
        public void TheReKeyPlaceGivenUp_IsOneWhoseLeaderDoesNotHoldItsTurn_AndNoneWhenAllDo()
        {
            var prior = FrostSessionStorage.RekeyLeaderHoldsTurn;
            try
            {
                var now = TimeUtil.GetTime();
                DKGSession Rekey(string leader, int stage, long startedAgo) => new()
                {
                    SessionId = leader + stage + startedAgo, RekeyOf = "vault", LeaderAddress = leader, Stage = stage,
                    StartTimestamp = now - startedAgo, LastProgressTimestamp = now - startedAgo,
                };
                var onTurn = Rekey("xTurn", 0, 1);
                var older = Rekey("xA", 0, 30);
                var newer = Rekey("xB", 0, 5);
                var further = Rekey("xC", 2, 1);
                var creation = new DKGSession { SessionId = "c", LeaderAddress = "xD", StartTimestamp = now, LastProgressTimestamp = now };
                FrostSessionStorage.RekeyLeaderHoldsTurn = s => s.LeaderAddress == "xTurn";

                Assert.Same(newer, FrostSessionStorage.RekeyPlaceToTake(new[] { onTurn, older, newer, further, creation }, now));
                Assert.Same(further, FrostSessionStorage.RekeyPlaceToTake(new[] { onTurn, further, creation }, now));
                Assert.Null(FrostSessionStorage.RekeyPlaceToTake(new[] { onTurn, creation }, now));
            }
            finally { FrostSessionStorage.RekeyLeaderHoldsTurn = prior; }
        }

        private V Signer(string address) => Signers.Single(s => s.Address == address);

        private static async Task<(HttpStatusCode Status, string Body)> PostRekeyStart(HttpClient client, VaultDepositScriptRow key, string vault, V leader, List<string> participants, List<string> opened)
        {
            var timestamp = TimeUtil.GetTime();
            var sessionId = FrostDkgLeaderAuth.NewSessionId(leader.Address);
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = BtcVaultKeys.NewKeyUid(key, leader.Address), LeaderAddress = leader.Address, Timestamp = timestamp,
                LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{sessionId}.{leader.Address}.{timestamp}", leader.Key, leader.Pub),
                ParticipantAddresses = participants.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, RekeyOf = vault,
            };
            start.BodySignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)), leader.Key, leader.Pub);
            var response = await client.PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
            opened.Add(sessionId);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
    }
}
