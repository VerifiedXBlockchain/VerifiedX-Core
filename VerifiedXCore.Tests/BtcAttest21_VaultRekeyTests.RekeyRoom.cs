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

        /// <summary>Creations under way from ten networks hold as much memory as their room has: a re-key, which has a room of its own, is started all the same.</summary>
        [Fact]
        public async Task CreationsHoldingAllTheirMemory_LeaveAReKeyItsStart()
        {
            var priorEligible = BtcVaultKeyService.Eligible;
            var priorSynced = Globals.IsChainSynced;
            var priorValidator = Globals.ValidatorAddress;
            try
            {
                var (vault, key, order) = await DueVaultWithTurns();
                var turn = order.Single(a => BtcVaultKeyService.HoldsTurn(vault, a, Globals.LastBlock.Height));
                Globals.IsChainSynced = true;
                Globals.ValidatorAddress = order.First(a => a != turn);
                VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();
                var (now, megabyte) = (TimeUtil.GetTime(), new string('c', 512 * 1024));
                for (var i = 0; i < 10 * FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE; i++)
                {
                    var s = new DKGSession
                    {
                        SessionId = Guid.NewGuid().ToString(), SmartContractUID = FrostDkgAttestation.NewContractUid(), LeaderAddress = "xFill" + i, LeaderSigned = true, SourceIp = $"203.0.{i / 8}.0/24",
                        ParticipantAddresses = order.ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                    };
                    for (var j = 0; j < 4; j++) s.Round1Commitments["xHeld" + j] = megabyte;
                    Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
                }

                var client = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()).CreateClient();
                var (status, body) = await PostRekeyStart(client, key, vault, Signer(turn), order, new List<string>());
                Assert.True(status == HttpStatusCode.OK, $"{status}: {body}");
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
            var prior = FrostSessionStorage.RekeyTurnHolderForTests;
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
                FrostSessionStorage.RekeyTurnHolderForTests = _ => "xTurn";

                Assert.Same(newer, FrostSessionStorage.RekeyPlaceToTake(new[] { onTurn, older, newer, further, creation }, now));
                Assert.Same(further, FrostSessionStorage.RekeyPlaceToTake(new[] { onTurn, further, creation }, now));
                Assert.Null(FrostSessionStorage.RekeyPlaceToTake(new[] { onTurn, creation }, now));
            }
            finally { FrostSessionStorage.RekeyTurnHolderForTests = prior; }
        }

        [Fact]
        public async Task TheAutomaticLoop_LeadsInItsOwnTurnWindow_WhateverItTriedBefore_AndOnceAWindow()
        {
            var priorEligible = BtcVaultKeyService.Eligible;
            var priorLead = BtcVaultKeyService.LeadRekey;
            try
            {
                var (vault, key, order) = await DueVaultWithTurns();
                var led = new List<(string Vault, string Leader, long Tip)>();
                long tipNow = 0;
                BtcVaultKeyService.LeadRekey = (v, k, me) => { led.Add((v, me, tipNow)); return Task.FromResult((false, "the room was full")); };
                BtcVaultKeyService.ForgetAttempts();
                var due = key.RekeyDueSinceVfxHeight;
                var second = order[1];

                // Long after the key fell due every validator's turn has come: the second in line leads off its window and
                // starts its half hour.
                tipNow = due + 3 * BtcVaultKeyService.TurnBlocks + 1;   // window 3: the first in line holds it (three eligible)
                Assert.Equal(new[] { vault }, await BtcVaultKeyService.TickAsync(second, tipNow));
                Assert.Empty(await BtcVaultKeyService.TickAsync(second, tipNow + 5));

                // Minutes later its own window opens: it leads again, once.
                tipNow = due + 4 * BtcVaultKeyService.TurnBlocks + 1;   // window 4: the second in line holds it
                Assert.True(BtcVaultKeyService.HoldsTurn(vault, second, tipNow));
                Assert.Equal(new[] { vault }, await BtcVaultKeyService.TickAsync(second, tipNow));
                Assert.Empty(await BtcVaultKeyService.TickAsync(second, tipNow + 5));
                Assert.Equal(2, led.Count);
            }
            finally
            {
                BtcVaultKeyService.Eligible = priorEligible;
                BtcVaultKeyService.LeadRekey = priorLead;
                BtcVaultKeyService.ForgetAttempts();
            }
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
