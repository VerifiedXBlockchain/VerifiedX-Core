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
                    // The turn it holds, and in a turn's first and last block also the one next to it: the leader's tip may be one block apart from this node's.
                    var (first, before, after) = (tip - 7, order[(window + order.Count - 1) % order.Count], order[(window + 1) % order.Count]);
                    void Holds(long tipOfIt, string? alsoThis, long since) => Assert.All(order, a =>
                        Assert.Equal(a == holders[0] ? first : a == alsoThis ? since : null, BtcVaultKeyService.TurnHeldSince(vault, a, tipOfIt)?.Since));
                    Holds(first, window == 0 ? null : before, first - BtcVaultKeyService.TurnBlocks);
                    foreach (var tipOfIt in new[] { first + 1, tip, first + 28 }) Holds(tipOfIt, null, 0);
                    Holds(first + 29, after, first + BtcVaultKeyService.TurnBlocks);
                }
                Assert.Equal(due, BtcVaultKeyService.TurnHeldSince(vault, order[0], due - 1)?.Since);
                Assert.Null(BtcVaultKeyService.TurnHeldSince(vault, order[0], due - 2));
                Assert.Null(BtcVaultKeyService.TurnHeldSince(vault, Signers[3].Address, due));
                Assert.Null(BtcVaultKeyService.TurnHeldSince("no-such-vault", order[0], due));
                // With the floor its re-key is held to: lower once the key has been due for three days.
                var priorStep = Globals.RekeyFloorStepHeight;
                Globals.RekeyFloorStepHeight = due;
                try
                {
                    double FloorAt(long tip) => BtcVaultKeyService.TurnHeldSince(vault, order.Single(a => BtcVaultKeyService.HoldsTurn(vault, a, tip)), tip)!.Value.Floor;
                    Assert.Equal(FrostDkgAttestation.RekeyParticipation(due + 1), FloorAt(due));
                    Assert.Equal(0.80, FloorAt(due + FrostDkgAttestation.RekeyStepAfterBlocks));
                }
                finally { Globals.RekeyFloorStepHeight = priorStep; }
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

        /// <summary>
        /// A re-key that its leader began in the vault's turn comes back to its place in a full room, once the turn has passed on, and the new turn
        /// holder's start takes another's. One begun out of turn does not come back. Told that the re-key has its key, this validator keeps the place no more.
        /// </summary>
        [Fact]
        public async Task AReKeyBegunInTurn_ComesBackToItsPlace_OnceTheTurnHasPassedOn()
        {
            var (priorEligible, priorSynced, priorValidator, priorTip) = (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress, Globals.LastBlock);
            try
            {
                var (vault, key, order) = await DueVaultWithTurns();
                string Turn(int ahead) => order.Single(a => BtcVaultKeyService.HoldsTurn(vault, a, Globals.LastBlock.Height + ahead * BtcVaultKeyService.TurnBlocks));
                var (first, next, last) = (Turn(0), Turn(1), Turn(2));
                Globals.IsChainSynced = true;
                Globals.ValidatorAddress = last;
                VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
                FrostSessionStorage.CeremonyValidatorsForTests = () => 512;
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();
                var places = FrostSessionStorage.DkgPlaces(rekey: true);
                Assert.Equal(7, places);
                var opened = new List<string>();
                var client = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()).CreateClient();
                async Task Takes(string leader, bool taken)
                {
                    var (status, body) = await PostRekeyStart(client, key, vault, Signer(leader), order, opened);
                    Assert.True(status == (taken ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests), $"{status}: {body}");
                    if (!taken) Assert.Contains(FrostSessionStorage.RekeyRoomFullReason, body);
                    Assert.InRange(FrostSessionStorage.DkgPlaceHolders().Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime())), 1, places);
                }
                void GiveUpTheLast() => Assert.True(FrostSessionStorage.AbortDkg(FrostSessionStorage.DKGSessions[opened.Last()]));
                void OthersTakeEveryFreePlace()
                {
                    while (FrostSessionStorage.DkgPlaceHolders().Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime())) < places)
                    {
                        var (id, now) = (Guid.NewGuid().ToString(), TimeUtil.GetTime());
                        FrostSessionStorage.DKGSessions[id] = new DKGSession { SessionId = id, RekeyOf = vault, LeaderAddress = "x" + id, LeaderSigned = true, ParticipantAddresses = order, Stage = 1, StartTimestamp = now, LastProgressTimestamp = now };
                    }
                }

                await Takes(last, taken: true);                                      // out of its turn, there being room
                GiveUpTheLast();
                await Takes(first, taken: true);
                GiveUpTheLast();
                OthersTakeEveryFreePlace();
                await Takes(last, taken: false);

                for (var turn = 1; turn < order.Count; turn++)
                {
                    Globals.LastBlock = new VerifiedXCore.Models.Block { Height = Globals.LastBlock.Height + BtcVaultKeyService.TurnBlocks, Hash = "later" + turn };
                    Assert.False(BtcVaultKeyService.HoldsTurn(vault, first, Globals.LastBlock.Height));
                    if (turn == 1) await Takes(next, taken: true);
                    await Takes(first, taken: true);
                    if (turn == 1) await Takes(last, taken: false);
                    Assert.True(FrostSessionStorage.AbortDkg(FrostSessionStorage.DKGSessions.Values.Single(s => s.LeaderAddress == first)));
                    OthersTakeEveryFreePlace();
                }

                Assert.NotNull(FrostSessionStorage.KeptPlaceFor(first, true, vault, TimeUtil.GetTime()));
                var given = FrostSessionStorage.DkgPlaceHolders().OfType<KeptDkgPlace>().Single(p => p.KeptFor == first);
                var word = new FrostDKGAbortRequest { SessionId = given.TakenBy, LeaderAddress = first, Timestamp = TimeUtil.GetTime(), Finished = true };
                word.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDKGAbortRequest.Message(word.SessionId, first, word.Timestamp, last), Signer(first).Key, Signer(first).Pub);
                var told = await client.PostAsync("/frost/dkg/abort", new StringContent(JsonConvert.SerializeObject(word), Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, told.StatusCode);
                OthersTakeEveryFreePlace();
                await Takes(first, taken: false);
            }
            finally
            {
                (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress, Globals.LastBlock) = (priorEligible, priorSynced, priorValidator, priorTip);
                FrostSessionStorage.CeremonyValidatorsForTests = null;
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

        /// <summary>
        /// An S3C vault's move is led by its owner, and the turns go round the public validators: at an S3C validator whose re-key places were
        /// all taken by other owners' moves, a move gave nobody's place up, however long they were kept. Its owner holds its vault's
        /// turn while its move is open: it takes a place of an owner that holds two, and where each holds one, that of the vault that
        /// holds the least Bitcoin, if its own holds more. A move that holds its shares here (<paramref name="finishing"/> of them, or all but
        /// as many) finishes at once and gives none up, not even where its leader does not hold its turn (<paramref name="finishingOutOfTurn"/>): another
        /// is asked for its place, also where the shares came after it was chosen.
        /// </summary>
        [Theory]
        [InlineData(2, 0L, 0, true, false)]
        [InlineData(2, 0L, 2, true, false)]
        [InlineData(2, 200_000L, 2, true, false)]
        [InlineData(2, 0L, -1, true, false)]
        [InlineData(2, 0L, int.MaxValue, false, false)]
        [InlineData(1, 0L, 0, true, false)]
        [InlineData(1, 200_000L, 0, false, false)]
        [InlineData(1, 0L, 5, true, false)]
        [InlineData(1, 0L, int.MaxValue, false, false)]
        [InlineData(1, 0L, 1, true, true)]
        public async Task AnS3CVaultsMove_TakesAPlaceInAFullReKeyRoom(int placesEach, long theirSats, int finishing, bool taken, bool finishingOutOfTurn)
        {
            var (priorMove, priorSynced, priorValidator, priorEligible) = (Globals.S3CVaultMoveHeight, Globals.IsChainSynced, Globals.ValidatorAddress, BtcVaultKeyService.Eligible);
            try
            {
                var vault = await S3CVaultAndANewPool();
                await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 100_000);
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.True(key.RekeyDueSinceVfxHeight > 0);
                Globals.IsChainSynced = true;
                Globals.ValidatorAddress = _pool[0].Address;
                FrostSessionStorage.CeremonyValidatorsForTests = () => 162;
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDueKeys();

                // Every re-key place held by other owners' moves to this validator, each of a vault of its own.
                var now = TimeUtil.GetTime();
                var places = FrostSessionStorage.DkgPlaces(rekey: true);
                if (finishing < 0) finishing += places;
                var fillers = new List<DKGSession>();
                for (var i = 0; i < places; i++)
                {
                    var (owner, theirs) = ($"xFill{i / placesEach}", $"s3c-fill-{i / placesEach}");
                    if (i % placesEach == 0)
                    {
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            ScriptHex = "5120" + theirs, SmartContractUID = theirs, RekeyDueSinceVfxHeight = key.RekeyDueSinceVfxHeight, MoveRequestedAtVfxHeight = key.MoveRequestedAtVfxHeight,
                            MoveTo = key.MoveTo, MoveRequestedBy = owner,
                        });
                        BtcAttestStore.Db.GetCollection<VaultDepositTotalRow>(BtcAttestStore.Totals).Upsert(new VaultDepositTotalRow { SmartContractUID = theirs, UnspentSats = theirSats });
                    }
                    var s = new DKGSession
                    {
                        SessionId = Guid.NewGuid().ToString(), SmartContractUID = "rk-" + Guid.NewGuid().ToString("N"), RekeyOf = theirs, LeaderAddress = finishingOutOfTurn && i < finishing ? "xNotTheOwner" : owner, LeaderSigned = true,
                        ParticipantAddresses = key.MoveTo!.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, StartTimestamp = now, LastProgressTimestamp = now, Round1SecretPackage = "secret",
                    };
                    if (i < finishing) FrostSessionStorage.MarkDkgStage(s, FrostSessionStorage.DkgStage.SharesIn, now);
                    Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
                    fillers.Add(s);
                }
                FrostSessionStorage.ForgetDueKeys();
                Assert.Equal(places, FrostSessionStorage.DkgPlaces(rekey: true)); // no more for all these keys due: the memory gives no more at 162

                var client = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()).CreateClient();
                var (status, body) = await PostRekeyStart(client, key, vault, Minter, _pool.Select(p => p.Address).ToList(), new List<string>());
                Assert.True(status == (taken ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests), $"{status}: {body}");
                Assert.Equal(taken ? 1 : 0, fillers.Count(f => f.IsAborted));
                Assert.DoesNotContain(fillers.Take(finishing), f => f.IsAborted);
                // Its turn is its owner's for as long as the move is open: nothing passes on, and no place is kept by it, also of an owner that is a public validator.
                BtcVaultKeyService.Eligible = _ => new List<string> { Minter.Address };
                Assert.True(BtcVaultKeyService.HoldsTurn(vault, Minter.Address, Tip));
                Assert.Null(BtcVaultKeyService.TurnHeldSince(vault, Minter.Address, Tip));
                Assert.Empty(FrostSessionStorage.DkgPlaceHolders().OfType<KeptDkgPlace>());
                Assert.Equal(places, FrostSessionStorage.DKGSessions.Values.Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime()) && !string.IsNullOrEmpty(s.RekeyOf)));

                // The owner whose place was taken does not take it back.
                var lost = fillers.FirstOrDefault(f => f.IsAborted);
                if (lost != null) Assert.NotEqual(Minter.Address, FrostSessionStorage.RekeyPlaceToTake(FrostSessionStorage.DKGSessions.Values, TimeUtil.GetTime(), lost.LeaderAddress, lost.RekeyOf)?.LeaderAddress);

                // One whose shares come after it was chosen keeps its place, and the next gives its own.
                if (finishing != 0 || !taken) return;
                Assert.True(FrostSessionStorage.DKGSessions.TryRemove(FrostSessionStorage.DKGSessions.Single(s => s.Value.LeaderAddress == Minter.Address)));
                FrostSessionStorage.DKGSessions.TryRemove(lost!.SessionId, out _);
                DKGSession Move(string leader, string of) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), RekeyOf = of, LeaderAddress = leader, LeaderSigned = true, ParticipantAddresses = key.MoveTo!.ToList(),
                    StartTimestamp = now, LastProgressTimestamp = now,
                };
                var back = Move(lost.LeaderAddress, lost.RekeyOf!);
                var mine = Move(Minter.Address, vault);
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(back.SessionId, back));
                var chosen = FrostSessionStorage.RekeyPlaceToTake(FrostSessionStorage.DKGSessions.Values, now, Minter.Address, vault)!;
                Assert.NotNull(chosen);
                FrostSessionStorage.MarkDkgStage(chosen, FrostSessionStorage.DkgStage.SharesIn, now);
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(mine.SessionId, mine));
                Assert.True(FrostSessionStorage.SettleDkgPlace(chosen, mine, now, out var gaveUp));
                Assert.True(gaveUp != null && gaveUp != chosen && gaveUp.IsAborted && !chosen.IsAborted && !mine.IsAborted);
            }
            finally
            {
                (Globals.S3CVaultMoveHeight, Globals.IsChainSynced, Globals.ValidatorAddress, BtcVaultKeyService.Eligible) = (priorMove, priorSynced, priorValidator, priorEligible);
                FrostSessionStorage.CeremonyValidatorsForTests = null;
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.ForgetDueKeys();
                VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            }
        }

        private V Signer(string address) => Signers.Single(s => s.Address == address);

        private static async Task<(HttpStatusCode Status, string Body)> PostRekeyStart(HttpClient client, VaultDepositScriptRow key, string vault, V leader, List<string> participants, List<string> opened, string? uid = null, bool creation = false)
        {
            var timestamp = TimeUtil.GetTime();
            var sessionId = FrostDkgLeaderAuth.NewSessionId(leader.Address);
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = uid ?? BtcVaultKeys.NewKeyUid(key, leader.Address), LeaderAddress = leader.Address, Timestamp = timestamp,
                LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{sessionId}.{leader.Address}.{timestamp}", leader.Key, leader.Pub),
                ParticipantAddresses = participants.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, RekeyOf = creation ? null : vault,
            };
            start.BodySignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)), leader.Key, leader.Pub);
            var response = await client.PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
            opened.Add(sessionId);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
    }
}
