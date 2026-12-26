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
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A re-key's start that its leader ended is not taken later, also where it was refused before anything of it was looked at. And the next attempt of a
    /// leader whose last one still holds a place, as what ended it did not arrive, takes that place in a full room, rather than wait for it to lapse.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static FrostDKGStartRequest RekeyStartOf(VaultDepositScriptRow key, string vault, V leader, IEnumerable<string> participants, int secondsAgo = 0)
        {
            var (at, id) = (TimeUtil.GetTime() - secondsAgo, FrostDkgLeaderAuth.NewSessionId(leader.Address));
            var start = new FrostDKGStartRequest
            {
                SessionId = id, SmartContractUID = BtcVaultKeys.NewKeyUid(key, leader.Address), LeaderAddress = leader.Address, Timestamp = at,
                LeaderSignature = SignatureService.CreateSignature($"{id}.{leader.Address}.{at}", leader.Key, leader.Pub),
                ParticipantAddresses = participants.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, RekeyOf = vault,
            };
            start.BodySignature = SignatureService.CreateSignature(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)), leader.Key, leader.Pub);
            return start;
        }

        private static FrostDKGAbortRequest EndOf(FrostDKGStartRequest start, V leader)
        {
            var at = TimeUtil.GetTime();
            return new FrostDKGAbortRequest
            {
                SessionId = start.SessionId, LeaderAddress = start.LeaderAddress, Timestamp = at,
                LeaderSignature = SignatureService.CreateSignature(FrostDKGAbortRequest.Message(start.SessionId, start.LeaderAddress, at), leader.Key, leader.Pub),
            };
        }

        private static async Task<(HttpStatusCode Status, string Body)> Send(HttpClient client, string step, object body)
        {
            var answer = await client.PostAsync("/frost/dkg/" + step, new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json"));
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        /// <summary>Every place of the re-key room but <paramref name="free"/>, held by leaders with <paramref name="each"/> of them for vaults made up here, or for <paramref name="vault"/>.</summary>
        private static List<DKGSession> OthersHoldTheRekeyPlaces(List<string> participants, string? vault, int free = 0, int each = 1)
        {
            var now = TimeUtil.GetTime();
            var places = Enumerable.Range(0, FrostSessionStorage.DkgPlaces(rekey: true) - free).Select(i => new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "rk-" + Guid.NewGuid().ToString("N"), RekeyOf = vault ?? "ended-fill-" + i / each, LeaderAddress = "xFill" + i / each, LeaderSigned = true,
                ParticipantAddresses = participants.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, StartTimestamp = now, LastProgressTimestamp = now, Round1SecretPackage = "secret",
            }).ToList();
            foreach (var s in places) Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
            return places;
        }

        private static int RekeysUnderWay() => FrostSessionStorage.DKGSessions.Values.Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime()) && !string.IsNullOrEmpty(s.RekeyOf));

        private async Task InAPublicVaultsRekeyRoom(Func<string, VaultDepositScriptRow, List<string>, HttpClient, Task> run)
        {
            var (priorEligible, priorSynced, priorValidator) = (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress);
            try
            {
                var (vault, key, order) = await DueVaultWithTurns();
                // The one whose turn it is first, then the two others: the last of them is this validator.
                order = order.OrderByDescending(a => BtcVaultKeyService.HoldsTurn(vault, a, Globals.LastBlock.Height)).ToList();
                (Globals.IsChainSynced, Globals.ValidatorAddress) = (true, order[2]);
                VBTCValidatorRegistry.InvalidateCache();
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();
                await run(vault, key, order, new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()).CreateClient());
            }
            finally
            {
                (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress) = (priorEligible, priorSynced, priorValidator);
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// A full room, and a leader whose turn it is not: its start is refused before its signature is looked at. It ends each of them. Once a place is free,
        /// a copy that a participant kept is not taken, and the leader's next start is.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ARekeyStartRefusedBeforeItWasLookedAt_AndEnded_IsNotTakenLater(int copies)
        {
            await InAPublicVaultsRekeyRoom(async (vault, key, order, client) =>
            {
                var leader = Signer(order[1]);
                var others = OthersHoldTheRekeyPlaces(order, vault, each: 2);
                var ended = new List<FrostDKGStartRequest>();
                for (var i = 0; i < copies; i++)
                {
                    ended.Add(RekeyStartOf(key, vault, leader, order));
                    Assert.Contains(FrostSessionStorage.RekeyRoomFullReason, (await Send(client, "start", ended[i])).Body);
                    Assert.Equal(HttpStatusCode.OK, (await Send(client, "abort", EndOf(ended[i], leader))).Status);
                }
                foreach (var s in others) FrostSessionStorage.AbortDkg(s);
                foreach (var start in ended)
                {
                    var (status, body) = await Send(client, "start", start);
                    Assert.Equal(HttpStatusCode.TooManyRequests, status);
                    Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
                }
                var next = await Send(client, "start", RekeyStartOf(key, vault, leader, order));
                Assert.True(next.Status == HttpStatusCode.OK, next.Body);
            });
        }

        /// <summary>
        /// An S3C vault's owner starts its move again, and what ended its last attempt, or its last two, did not arrive here: in a full room the next
        /// attempt takes the place of the earliest of them, and nobody else's. Not a copy of an older start, which would end the attempt after it;
        /// nor the place of one that has its shares.
        /// </summary>
        [Theory]
        [InlineData(1, false, false)]
        [InlineData(2, false, false)]
        [InlineData(1, true, false)]
        [InlineData(1, false, true)]
        public async Task AnS3COwnersNextAttempt_TakesThePlaceOfItsLast_InAFullRoom(int last, bool older, bool hasItsShares)
        {
            await InAnS3CMovesRekeyRoom(async (vault, key, pool, client) =>
            {
                var before = Enumerable.Range(0, last).Select(i => RekeyStartOf(key, vault, Minter, pool, secondsAgo: 40 - 10 * i)).ToList();
                foreach (var start in before)
                {
                    var (taken, why) = await Send(client, "start", start);
                    Assert.True(taken == HttpStatusCode.OK, why);
                }
                var others = OthersHoldTheRekeyPlaces(pool, null, free: last);
                var sessions = before.Select(s => FrostSessionStorage.DKGSessions[s.SessionId]).ToList();
                if (hasItsShares) FrostSessionStorage.MarkDkgStage(sessions[0], FrostSessionStorage.DkgStage.SharesIn);
                var places = RekeysUnderWay();
                Assert.Equal(FrostSessionStorage.DkgPlaces(rekey: true), places);

                var next = RekeyStartOf(key, vault, Minter, pool, secondsAgo: older ? 60 : 0);
                var (status, body) = await Send(client, "start", next);
                var takesIt = !older && !hasItsShares;
                Assert.True(status == (takesIt ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests), $"{status}: {body}");
                Assert.Equal(takesIt, FrostSessionStorage.DKGSessions.ContainsKey(next.SessionId));
                Assert.Equal(!takesIt, FrostSessionStorage.DKGSessions.ContainsKey(before[0].SessionId));
                Assert.All(before.Skip(1), s => Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(s.SessionId)));
                Assert.All(others, s => Assert.False(s.IsAborted));
                Assert.Equal(places, RekeysUnderWay());
                if (takesIt) Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client, "start", before[0])).Status); // its start is used all the same
            });
        }

        /// <summary>A move's start signed by a coordinator the owner delegated to, over a session id the owner signed <paramref name="ownerSecondsAgo"/> ago.</summary>
        /// <summary>
        /// What reaches the last attempt while the next one's place is settled. With its last share it finishes at once: it is kept as it is, the next one is
        /// refused, and is taken when it is sent again once the place is free. One that does not have them all is ended, and takes no share any more.
        /// </summary>
        [Theory]
        [InlineData("its last share", false)]
        [InlineData("its key", false)]
        [InlineData("one share of several", true)]
        [InlineData("its end", true)]
        public async Task WhatReachesTheLastAttempt_WhileTheNextIsSettled_DecidesWhichIsKept(string meanwhile, bool takesIt)
        {
            await InAnS3CMovesRekeyRoom(async (vault, key, pool, client) =>
            {
                var before = RekeyStartOf(key, vault, Minter, pool, secondsAgo: 40);
                var (taken, why) = await Send(client, "start", before);
                Assert.True(taken == HttpStatusCode.OK, why);
                var others = OthersHoldTheRekeyPlaces(pool, null, free: 1);
                var last = FrostSessionStorage.DKGSessions[before.SessionId];
                var dealers = pool.Where(p => p != Globals.ValidatorAddress).ToList();
                Assert.True(dealers.Count > 1);

                // The size of the room is read again after the last attempt was chosen to give its place.
                var (size, reached) = (FrostSessionStorage.CeremonyValidatorsForTests!, false);
                FrostSessionStorage.CeremonyValidatorsForTests = () =>
                {
                    if (!reached && !FrostSessionStorage.DKGSessions.ContainsKey(before.SessionId))
                    {
                        reached = true;
                        if (meanwhile == "its end") Assert.True(FrostSessionStorage.AbortDkg(last));
                        else foreach (var dealer in meanwhile == "one share of several" ? dealers.Take(1) : dealers) Assert.True(FrostSessionStorage.TakeDkgShare(last, dealer, "share"));
                        if (meanwhile == "its key") last.IsCompleted = true;
                    }
                    return size();
                };
                var next = RekeyStartOf(key, vault, Minter, pool);
                var (status, body) = await Send(client, "start", next);

                Assert.True(reached);
                Assert.True(status == (takesIt ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests), $"{status}: {body}");
                Assert.Equal((takesIt, !takesIt), (FrostSessionStorage.DKGSessions.ContainsKey(next.SessionId), FrostSessionStorage.DKGSessions.ContainsKey(before.SessionId)));
                Assert.Equal((takesIt, takesIt ? 0 : dealers.Count), (last.IsAborted, last.ReceivedSharesJson.Count));
                Assert.All(others, s => Assert.False(s.IsAborted));
                if (takesIt) Assert.False(FrostSessionStorage.TakeDkgShare(last, dealers[1], "share"));
                else
                {
                    Assert.NotNull(last.Round1SecretPackage);
                    last.IsCompleted = true;
                    var (again, reason) = await Send(client, "start", next);
                    Assert.True(again == HttpStatusCode.OK, reason);
                    Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(before.SessionId));
                }
            });
        }

        private static FrostDKGStartRequest DelegatedMoveStart(VaultDepositScriptRow key, string vault, V owner, List<string> pool, FrostCoordinatorKey coordinator, string uid, int ownerSecondsAgo, int secondsAgo)
        {
            var now = TimeUtil.GetTime();
            var id = FrostDkgLeaderAuth.NewSessionId(owner.Address, coordinator.Address);
            var start = new FrostDKGStartRequest
            {
                SessionId = id, SmartContractUID = uid, LeaderAddress = owner.Address, Timestamp = now - secondsAgo, OwnerTimestamp = now - ownerSecondsAgo,
                LeaderSignature = SignatureService.CreateSignature($"{id}.{owner.Address}.{now - ownerSecondsAgo}", owner.Key, owner.Pub),
                ParticipantAddresses = pool.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, RekeyOf = vault,
                Network = ConsensusMessageFormatter.NetworkName, CoordinatorAddress = coordinator.Address,
            };
            start.DelegationSignature = SignatureService.CreateSignature(FrostDkgLeaderAuth.DelegationMessage(start.Network, uid, coordinator.Address), owner.Key, owner.Pub);
            start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        /// <summary>
        /// A node that the owner had coordinate the move before kept session ids that the owner signed for it, and starts one while the owner's new
        /// attempt runs with another coordinator: it does not end that attempt, however late the time that its own signature names. The new
        /// coordinator's next attempt takes the place of its last one all the same, and that of a former one's too.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AFormerCoordinatorsStart_DoesNotEndTheOwnersAttemptAfterIt(bool fullRoom)
        {
            await InAnS3CMovesRekeyRoom(async (vault, key, pool, client) =>
            {
                var (uid, formersUid) = (BtcVaultKeys.NewKeyUid(key, Minter.Address), BtcVaultKeys.NewKeyUid(key, Minter.Address));
                var (current, former) = (FrostCoordinatorKeys.NewFor(uid)!, FrostCoordinatorKeys.NewFor(formersUid)!);
                FrostDKGStartRequest Its(int secondsAgo) => DelegatedMoveStart(key, vault, Minter, pool, current, uid, 60, secondsAgo);
                FrostDKGStartRequest Formers(int secondsAgo) => DelegatedMoveStart(key, vault, Minter, pool, former, BtcVaultKeys.NewKeyUid(key, Minter.Address) is var u && secondsAgo == 5 ? formersUid : u, 6 * 3_600, secondsAgo);
                var running = Its(20);
                Assert.Equal(HttpStatusCode.OK, (await Send(client, "start", running)).Status);
                var others = OthersHoldTheRekeyPlaces(pool, null, free: fullRoom ? 1 : 10);
                for (var i = 5; i > 3; i--) await Send(client, "start", Formers(i));
                Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(running.SessionId));

                uid = BtcVaultKeys.NewKeyUid(key, Minter.Address);
                current = FrostCoordinatorKeys.NewFor(uid)!;
                var next = await Send(client, "start", Its(0));
                Assert.True(next.Status == HttpStatusCode.OK, next.Body);
                Assert.All(others, s => Assert.False(s.IsAborted));
            });
        }

        /// <summary>
        /// The room holds one more than it has places by now, as it became smaller. The leader whose turn it is has an attempt here whose end did not arrive: its next
        /// takes a place by its turn, as it did where it had none here; the place of its own would leave the room over its size.
        /// </summary>
        [Fact]
        public async Task TheTurnHoldersNextAttempt_IsTaken_WhereTheRoomIsOverItsSize()
        {
            await InAPublicVaultsRekeyRoom(async (vault, key, order, client) =>
            {
                var leader = Signer(order[0]);
                Assert.Equal(HttpStatusCode.OK, (await Send(client, "start", RekeyStartOf(key, vault, leader, order, secondsAgo: 40))).Status);
                OthersHoldTheRekeyPlaces(order, null, free: 0);
                Assert.Equal(FrostSessionStorage.DkgPlaces(rekey: true) + 1, RekeysUnderWay());
                var next = await Send(client, "start", RekeyStartOf(key, vault, leader, order));
                Assert.True(next.Status == HttpStatusCode.OK, next.Body);
                Assert.InRange(RekeysUnderWay(), 1, FrostSessionStorage.DkgPlaces(rekey: true) + 1);
            });
        }

        /// <summary>As many leaders as this validator keeps a record of have started a creation here: a re-key by the one whose turn it is, and an S3C owner's move, are taken all the same.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARekeysStart_IsTaken_HoweverManyLeadersStartedCreations(bool s3c)
        {
            var prior = FrostSessionStorage.MaxSeenDkgStarts;
            async Task IsTaken(string vault, VaultDepositScriptRow key, List<string> participants, V leader, HttpClient client)
            {
                FrostSessionStorage.MaxSeenDkgStarts = 6;
                for (var i = 0; i < 6; i++) Assert.True(FrostSessionStorage.NoteDkgStart("creation" + i, TimeUtil.GetTime(), "xCreator" + i));
                var start = RekeyStartOf(key, vault, leader, participants);
                var (status, body) = await Send(client, "start", start);
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.Equal((6, true), (FrostSessionStorage.SeenDkgStartCount, FrostSessionStorage.DkgStartWasSeen(start.SessionId)));
            }
            try
            {
                if (s3c) await InAnS3CMovesRekeyRoom((vault, key, pool, client) => IsTaken(vault, key, pool, Minter, client));
                else await InAPublicVaultsRekeyRoom((vault, key, order, client) => IsTaken(vault, key, order, Signer(order[0]), client));
            }
            finally { FrostSessionStorage.MaxSeenDkgStarts = prior; }
        }

        /// <summary>
        /// An S3C vault's owner leads its move whatever its account holds. A start of it that did not arrive here, or was refused, and that it ended, is not
        /// taken when a copy comes later; its next start is. Of a leader that has no move of that vault open, and may lead nothing else, nothing is kept.
        /// </summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(0, true)]
        [InlineData(1000, false)]
        public async Task AnS3COwnersEndedStart_IsNotTakenLater_WhateverItsAccountHolds(int balance, bool refusedForRoom)
        {
            await InAnS3CMovesRekeyRoom(async (vault, key, pool, client) =>
            {
                AccountHolds(Minter.Address, balance);
                Assert.Equal(balance == 0, FrostSessionStorage.LeaderBalanceRefusal(Minter.Address) != null);
                var others = refusedForRoom ? OthersHoldTheRekeyPlaces(pool, null) : new List<DKGSession>();
                var ended = RekeyStartOf(key, vault, Minter, pool, secondsAgo: 5);
                if (refusedForRoom) Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client, "start", ended)).Status);
                Assert.Equal(HttpStatusCode.OK, (await Send(client, "abort", End(ended, Minter, vault))).Status);
                foreach (var s in others) FrostSessionStorage.AbortDkg(s);
                var (status, body) = await Send(client, "start", ended);
                Assert.Equal(HttpStatusCode.TooManyRequests, status);
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, body);
                var next = await Send(client, "start", RekeyStartOf(key, vault, Minter, pool));
                Assert.True(next.Status == HttpStatusCode.OK, next.Body);

                // Somebody else, whose account holds nothing: the vault is not its own, or it names none.
                var stranger = NewKey();
                AccountHolds(stranger.Address, 0);
                foreach (var of in new[] { vault, vault.ToUpperInvariant(), "no-such-vault", "", null })
                    Assert.Equal(HttpStatusCode.NotFound, (await Send(client, "abort", End(RekeyStartOf(key, vault, stranger, pool), stranger, of))).Status);
            });
        }

        private static void AccountHolds(string address, decimal balance)
        {
            var states = VerifiedXCore.Data.StateData.GetAccountStateTrei();
            var account = VerifiedXCore.Data.StateData.GetSpecificAccountStateTrei(address);
            if (account == null) states.Insert(new VerifiedXCore.Models.AccountStateTrei { Key = address, Balance = balance });
            else { account.Balance = balance; states.Update(account); }
            FrostSessionStorage.ForgetLeaderBalances();
        }

        private static FrostDKGAbortRequest End(FrostDKGStartRequest start, V leader, string? of) { var end = EndOf(start, leader); end.RekeyOf = of; return end; }

        /// <summary>
        /// A leader's second start under the id of its first: one key is kept here for an id. Where the first has every share, or its key, it is that one's, and
        /// the second is refused and leaves everything as it was. Where it has not, the first is ended, and takes no share after that.
        /// </summary>
        [Theory]
        [InlineData("no share", true)]
        [InlineData("all but one", true)]
        [InlineData("all, not marked yet", false)]
        [InlineData("all", false)]
        [InlineData("its key", false)]
        [InlineData("all, and it could not finish", true)]
        [InlineData("all, and it reported one", true)]
        public async Task ASecondStartUnderOneId_LeavesACeremonyThatHasItsShares(string has, bool isTaken)
        {
            await InAnS3CMovesRekeyRoom(async (vault, key, pool, client) =>
            {
                var (a, b) = TwoStartsUnderOneId(key, vault, pool);
                Assert.Equal(HttpStatusCode.OK, (await Send(client, "start", a)).Status);
                var first = FrostSessionStorage.DKGSessions[a.SessionId];
                var dealers = pool.Where(p => p != Globals.ValidatorAddress).ToList();
                foreach (var d in dealers.Skip(has == "no share" ? dealers.Count : has == "all but one" ? 1 : 0)) Assert.True(FrostSessionStorage.TakeDkgShare(first, d, "share"));
                if (has is "all" or "its key") FrostSessionStorage.MarkDkgStage(first, FrostSessionStorage.DkgStage.SharesIn);
                if (has == "its key") { Assert.True(FrostSessionStorage.FinishDkg(first)); FrostSessionStorage.KeepOnlyTheResult(first, Globals.ValidatorAddress); }
                (first.CouldNotFinish, first.Reported) = (has.EndsWith("finish"), has.EndsWith("one") && has.StartsWith("all, and"));
                var (places, shares) = (RekeysUnderWay(), first.ReceivedSharesJson.Count);

                var (status, body) = await Send(client, "start", b);
                Assert.True(status == (isTaken ? HttpStatusCode.OK : HttpStatusCode.Conflict), body);
                Assert.Equal((!isTaken, isTaken), (FrostSessionStorage.DKGSessions.ContainsKey(a.SessionId), FrostSessionStorage.DKGSessions.ContainsKey(b.SessionId)));
                Assert.Equal((isTaken, isTaken ? 0 : shares), (first.IsAborted, first.ReceivedSharesJson.Count));
                Assert.Equal(places, RekeysUnderWay());
                if (isTaken)
                {
                    Assert.False(FrostSessionStorage.TakeDkgShare(first, "late", "share"));
                    Assert.False(FrostSessionStorage.FinishDkg(first));
                    return;
                }
                Assert.Contains("needs a UID of its own", body);
                Assert.False(FrostSessionStorage.DkgStartWasSeen(b.SessionId));                  // nothing is kept of it
                var other = await Send(client, "start", RekeyStartOf(key, vault, Minter, pool)); // under an id of its own
                Assert.True(other.Status == HttpStatusCode.OK, other.Body);
                Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(a.SessionId));
            });
        }

        private (FrostDKGStartRequest First, FrostDKGStartRequest Second) TwoStartsUnderOneId(VaultDepositScriptRow key, string vault, List<string> pool)
        {
            var (first, second) = (RekeyStartOf(key, vault, Minter, pool, secondsAgo: 40), RekeyStartOf(key, vault, Minter, pool));
            second.SmartContractUID = first.SmartContractUID;
            second.BodySignature = SignatureService.CreateSignature(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(second)), Minter.Key, Minter.Pub);
            return (first, second);
        }

        /// <summary>
        /// The first one's last share comes while the second start is settled: it finishes, and the second is refused. Given up at that moment, it is not put
        /// back. One that a copy without the leader's full signature opened gives way whatever shares it has: they may be of anybody's making.
        /// </summary>
        [Theory]
        [InlineData("its last share comes", true)]
        [InlineData("it is given up", true)]
        [InlineData("it has its shares", false)]
        public async Task ACeremonyThatChanges_WhileAStartUnderItsIdIsSettled_IsJudgedAsItIsThen(string meanwhile, bool signedInFull)
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var now = TimeUtil.GetTime();
                DKGSession Of(bool signed) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = "rk-one", RekeyOf = vault, LeaderAddress = Minter.Address, LeaderSigned = signed, ParticipantAddresses = pool.ToList(),
                    RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, StartTimestamp = now, LastProgressTimestamp = now, Round1SecretPackage = "secret", Round2Secret = "secret",
                };
                var (first, second) = (Of(signedInFull), Of(true));
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(first.SessionId, first));
                var dealers = pool.Where(p => p != Globals.ValidatorAddress).ToList();
                foreach (var d in dealers.Skip(meanwhile == "it has its shares" ? 0 : 1)) Assert.True(FrostSessionStorage.TakeDkgShare(first, d, "share"));
                var outcome = FrostSessionStorage.KeepDkgStart(second, _ =>
                {
                    if (meanwhile == "its last share comes") Assert.True(FrostSessionStorage.TakeDkgShare(first, dealers[0], "share"));
                    if (meanwhile == "it is given up") Assert.True(FrostSessionStorage.AbortDkg(first));
                    return meanwhile != "it is given up";                                          // refused for room then
                }, now, out var superseded);
                var expected = meanwhile switch
                {
                    "its last share comes" => (FrostSessionStorage.DkgKeep.EarlierOneFinishes, true, false, 0),
                    "it is given up" => (FrostSessionStorage.DkgKeep.RoomFull, false, true, 0),
                    _ => (FrostSessionStorage.DkgKeep.Kept, false, true, 1),
                };
                Assert.Equal(expected, (outcome, FrostSessionStorage.DKGSessions.ContainsKey(first.SessionId), first.IsAborted, superseded));
                Assert.Equal(outcome == FrostSessionStorage.DkgKeep.Kept, FrostSessionStorage.DKGSessions.ContainsKey(second.SessionId));
                Assert.Equal(first.IsAborted, !FrostSessionStorage.FinishDkg(first));
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// A ceremony over an hour old is dropped when the next start comes: ended with it, though it has its shares, it cannot finish and keep its key under the
        /// id that the next one runs under.
        /// </summary>
        [Fact]
        public async Task ACeremonyOverAnHourOld_IsEndedWhenItIsDropped()
        {
            await InAnS3CMovesRekeyRoom(async (vault, key, pool, client) =>
            {
                var (a, b) = TwoStartsUnderOneId(key, vault, pool);
                Assert.Equal(HttpStatusCode.OK, (await Send(client, "start", a)).Status);
                var first = FrostSessionStorage.DKGSessions[a.SessionId];
                foreach (var d in pool.Where(p => p != Globals.ValidatorAddress)) Assert.True(FrostSessionStorage.TakeDkgShare(first, d, "share"));
                FrostSessionStorage.MarkDkgStage(first, FrostSessionStorage.DkgStage.SharesIn);
                first.StartTimestamp = TimeUtil.GetTime() - 3601;
                var next = await Send(client, "start", b);
                Assert.True(next.Status == HttpStatusCode.OK, next.Body);
                Assert.Equal((false, true, true), (FrostSessionStorage.DKGSessions.ContainsKey(a.SessionId), FrostSessionStorage.DKGSessions.ContainsKey(b.SessionId), first.IsAborted));
                Assert.False(FrostSessionStorage.FinishDkg(first));
            });
        }

        /// <summary>
        /// A start takes the place of its leader's other attempt at the vault, and its id is that of an earlier one, which holds no place any more and gets its last
        /// share just then. The start is refused, and both are left as they were. Without that share both are ended.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStartRefusedAtTheEnd_LeavesItsLeadersOtherAttempt(bool itsLastShareComes)
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var now = TimeUtil.GetTime();
                DKGSession Of(string uid, int secondsAgo) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = uid, RekeyOf = vault, LeaderAddress = Minter.Address, LeaderSigned = true, LeaderSignedTime = now - secondsAgo, StartNamesTime = now - secondsAgo,
                    ParticipantAddresses = pool.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, StartTimestamp = now - secondsAgo, LastProgressTimestamp = now - secondsAgo,
                    Round1SecretPackage = "secret", Round2Secret = "secret",
                };
                var (ofItsId, other, start) = (Of("rk-one", 300), Of("rk-two", 40), Of("rk-one", 0));
                foreach (var s in new[] { ofItsId, other }) Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
                for (var i = 0; FrostSessionStorage.DkgPlaces(rekey: true) > RekeysUnderWay(); i++)
                {
                    var theirs = Of("theirs-" + i, 5);
                    (theirs.LeaderAddress, theirs.RekeyOf) = ("xFill" + i, "ended-fill-" + i);
                    Assert.True(FrostSessionStorage.DKGSessions.TryAdd(theirs.SessionId, theirs));
                }
                var dealers = pool.Where(p => p != Globals.ValidatorAddress).ToList();
                foreach (var d in dealers.Skip(1)) Assert.True(FrostSessionStorage.TakeDkgShare(ofItsId, d, "share"));
                var outcome = FrostSessionStorage.KeepDkgStart(start, _ => !itsLastShareComes || FrostSessionStorage.TakeDkgShare(ofItsId, dealers[0], "share"), now, out var superseded);
                Assert.Equal(itsLastShareComes ? (FrostSessionStorage.DkgKeep.EarlierOneFinishes, 0) : (FrostSessionStorage.DkgKeep.Kept, 2), (outcome, superseded));
                foreach (var earlier in new[] { ofItsId, other })
                    Assert.Equal((itsLastShareComes, !itsLastShareComes), (FrostSessionStorage.DKGSessions.ContainsKey(earlier.SessionId), earlier.IsAborted));
                Assert.Equal((!itsLastShareComes, itsLastShareComes), (FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId), start.IsAborted));
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// A start takes another leader's place in a full room, and is refused after that: an earlier ceremony of its id gets its last share just then, or a read it is
        /// judged by fails. The other leader's ceremony goes on, and so does the place kept for it. Where the start is kept, both are gone.
        /// </summary>
        [Theory]
        [InlineData("its last share comes")]
        [InlineData("a read fails")]
        [InlineData("")]
        public async Task AStartRefusedAtTheEnd_LeavesTheOtherLeadersPlace(string meanwhile)
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var now = TimeUtil.GetTime();
                DKGSession Of(string leader, string uid, string rekeyOf, int secondsAgo) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = uid, RekeyOf = rekeyOf, LeaderAddress = leader, LeaderSigned = true, LeaderSignedTime = now - secondsAgo, StartNamesTime = now - secondsAgo,
                    ParticipantAddresses = pool.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, StartTimestamp = now - secondsAgo, LastProgressTimestamp = now - secondsAgo,
                    Round1SecretPackage = "secret", Round2Secret = "secret",
                };
                var theirs = Of("xOther", "rk-theirs", "ended-fill-0", 10);
                (theirs.TurnSince, theirs.RekeyFloor) = (1, FrostDkgAttestation.RekeyParticipationShare);
                Assert.Equal(FrostSessionStorage.DkgKeep.Kept, FrostSessionStorage.KeepDkgStart(theirs, _ => true, now, out _));
                KeptDkgPlace? Kept() => FrostSessionStorage.DkgPlaceHolders().OfType<KeptDkgPlace>().SingleOrDefault(p => p.KeptFor == "xOther");
                Assert.Equal(theirs.SessionId, Kept()?.TakenBy);
                var (ofItsId, start) = (Of(Minter.Address, "rk-one", vault, 300), Of(Minter.Address, "rk-one", vault, 0));   // the first holds no place any more
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(ofItsId.SessionId, ofItsId));
                for (var i = 1; FrostSessionStorage.DkgPlaces(rekey: true) > RekeysUnderWay(); i++)
                {
                    var filler = Of("xFill" + i, "theirs-" + i, "ended-fill-" + i, 5);
                    Assert.True(FrostSessionStorage.DKGSessions.TryAdd(filler.SessionId, filler));
                }
                var (places, dealers) = (RekeysUnderWay(), pool.Where(p => p != Globals.ValidatorAddress).ToList());
                foreach (var d in dealers.Skip(1)) Assert.True(FrostSessionStorage.TakeDkgShare(ofItsId, d, "share"));

                DKGSession? gaveUp = null;
                FrostSessionStorage.DkgKeep Keep() => FrostSessionStorage.KeepDkgStart(start, s =>
                {
                    var settled = FrostSessionStorage.SettleDkgPlace(theirs, s, now, out gaveUp);
                    if (meanwhile == "a read fails") throw new InvalidOperationException(meanwhile);
                    if (meanwhile == "its last share comes") Assert.True(FrostSessionStorage.TakeDkgShare(ofItsId, dealers[0], "share"));
                    return settled;
                }, now, out _);
                if (meanwhile == "a read fails") Assert.Throws<InvalidOperationException>(() => Keep());
                else Assert.Equal(meanwhile == "" ? FrostSessionStorage.DkgKeep.Kept : FrostSessionStorage.DkgKeep.EarlierOneFinishes, Keep());

                Assert.Same(theirs, gaveUp);
                var refused = meanwhile != "";
                foreach (var earlier in new[] { theirs, ofItsId })
                    Assert.Equal((refused, !refused), (FrostSessionStorage.DKGSessions.ContainsKey(earlier.SessionId), earlier.IsAborted));
                Assert.Equal((!refused, refused), (FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId), start.IsAborted));
                Assert.Equal(refused ? theirs.SessionId : null, Kept()?.TakenBy);
                Assert.Equal(places, RekeysUnderWay());
                if (refused) Assert.True(FrostSessionStorage.TakeDkgShare(theirs, dealers[0], "share"));
                return Task.CompletedTask;
            });
        }

        /// <summary>The number of validators cannot be read while a start is settled: the start is gone, and its leader's earlier ceremony of the same id goes on.</summary>
        [Fact]
        public async Task AStartWhosePlacesCannotBeCounted_LeavesTheEarlierOneOfItsId()
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var now = TimeUtil.GetTime();
                DKGSession Of(int secondsAgo) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = "rk-one", RekeyOf = vault, LeaderAddress = Minter.Address, LeaderSigned = true, LeaderSignedTime = now - secondsAgo, StartNamesTime = now - secondsAgo,
                    ParticipantAddresses = pool.ToList(), RequiredThreshold = FrostDkgAttestation.RekeyThresholdPercent, StartTimestamp = now - secondsAgo, LastProgressTimestamp = now - secondsAgo,
                };
                var (first, other, start) = (Of(40), Of(20), Of(0));
                other.SmartContractUID = "rk-two";
                foreach (var s in new[] { first, other }) Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
                FrostSessionStorage.CeremonyValidatorsForTests = () => throw new InvalidOperationException("the store is full");
                Assert.Throws<InvalidOperationException>(() => FrostSessionStorage.KeepDkgStart(start, _ => true, now, out _));
                Assert.Equal((true, false), (FrostSessionStorage.DKGSessions.ContainsKey(first.SessionId), first.IsAborted));
                Assert.Equal((false, true), (FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId), start.IsAborted));
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// The clean-up comes to a ceremony over an hour old at the moment that it finishes, or takes its last step without finishing, and a second start under
        /// its id is settled then: the start finds it, and is kept only where it did not finish.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACeremonyThatFinishes_AsTheCleanUpDropsIt_IsNeverLeftBesideALaterStart(bool finishes)
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var now = TimeUtil.GetTime();
                DKGSession Of(long startedAt) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc-one", LeaderAddress = "xLeader", LeaderSigned = true, ParticipantAddresses = pool.ToList(), StartTimestamp = startedAt, LastProgressTimestamp = startedAt,
                };
                var (old, next, outcome) = (Of(now - 3700), Of(now), FrostSessionStorage.DkgKeep.HeldAlready);
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(old.SessionId, old));
                var cleanUp = new System.Threading.Thread(FrostSessionStorage.CleanupOldSessions) { IsBackground = true };
                var start = new System.Threading.Thread(() => outcome = FrostSessionStorage.KeepDkgStart(next, _ => true, now, out _)) { IsBackground = true };
                void RunUntilItWaitsOrEnds(System.Threading.Thread thread)
                {
                    thread.Start();
                    Assert.True(System.Threading.SpinWait.SpinUntil(() => !thread.IsAlive || thread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(10)));
                }
                lock (old.StageGate)                                                                  // its step lock, as while it takes its last step
                {
                    RunUntilItWaitsOrEnds(cleanUp);
                    RunUntilItWaitsOrEnds(start);
                    if (finishes) Assert.True(FrostSessionStorage.FinishDkg(old));
                }
                Assert.True(cleanUp.Join(TimeSpan.FromSeconds(10)) && start.Join(TimeSpan.FromSeconds(10)));
                Assert.Equal(finishes ? FrostSessionStorage.DkgKeep.EarlierOneFinishes : FrostSessionStorage.DkgKeep.Kept, outcome);
                Assert.Equal((finishes, !finishes), (old.IsCompleted, old.IsAborted));
                Assert.Equal((!finishes, finishes), (FrostSessionStorage.DKGSessions.ContainsKey(next.SessionId), next.IsAborted));
                FrostSessionStorage.CleanupOldSessions();
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(old.SessionId));
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// A ceremony finishes at any moment while a second start under its id is settled: the second is never kept beside it, as its key is the one kept for the id.
        /// Many other sessions are held, so that the moment falls between the steps often.
        /// </summary>
        [Fact]
        public async Task ACeremonyThatFinishes_WhileAStartUnderItsIdIsSettled_IsNeverHeldBesideIt()
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var now = TimeUtil.GetTime();
                DKGSession Of(string leader, string uid) => new()
                {
                    SessionId = Guid.NewGuid().ToString(), SmartContractUID = uid, LeaderAddress = leader, LeaderSigned = true, ParticipantAddresses = pool.ToList(), StartTimestamp = now, LastProgressTimestamp = now,
                };
                for (var i = 0; i < 3000; i++)
                {
                    var ended = Of("xEnded" + i, "ended-" + i);
                    ended.IsCompleted = true;
                    Assert.True(FrostSessionStorage.DKGSessions.TryAdd(ended.SessionId, ended));
                }
                var (finished, givenUp, beside, longest, random, time) = (0, 0, 0, 0L, new Random(1), System.Diagnostics.Stopwatch.StartNew());
                while (time.ElapsedMilliseconds < 4000)
                {
                    var (first, second, wait) = (Of("xLeader", "sc-one"), Of("xLeader", "sc-one"), (long)(random.NextDouble() * longest));
                    Assert.True(FrostSessionStorage.DKGSessions.TryAdd(first.SessionId, first));
                    using var go = new System.Threading.Barrier(2);
                    var finishes = Task.Run(() =>
                    {
                        go.SignalAndWait();
                        var since = System.Diagnostics.Stopwatch.GetTimestamp();
                        while (System.Diagnostics.Stopwatch.GetTimestamp() - since < wait) System.Threading.Thread.SpinWait(1);
                        return FrostSessionStorage.FinishDkg(first);
                    });
                    go.SignalAndWait();
                    var began = System.Diagnostics.Stopwatch.GetTimestamp();
                    var kept = FrostSessionStorage.KeepDkgStart(second, _ => true, now, out _) == FrostSessionStorage.DkgKeep.Kept;
                    longest = System.Diagnostics.Stopwatch.GetTimestamp() - began;                // the next one finishes at some moment of as long a time
                    var itsKey = finishes.Result;
                    if (itsKey) finished++; else givenUp++;
                    if (itsKey && kept) beside++;
                    foreach (var s in new[] { first, second }) FrostSessionStorage.DKGSessions.TryRemove(s.SessionId, out _);
                    FrostSessionStorage.ForgetDkgStarts();
                }
                Assert.True(beside == 0, $"{beside} times of {finished + givenUp} a start was kept beside a finished ceremony of its id");
                Assert.True(finished > 0 && givenUp > 0, $"{finished} finished, {givenUp} were ended");
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// The room for ended and refused starts is full, and those of another leader fill it, which holds what a leader needs once for all of them: they are
        /// forgotten first, not the one that an S3C vault's owner ended, though its account holds nothing.
        /// </summary>
        [Fact]
        public async Task AnS3COwnersEndedStart_IsNotForgottenFirst_WhereItsAccountHoldsNothing()
        {
            await InAnS3CMovesRekeyRoom(async (vault, key, pool, client) =>
            {
                var prior = FrostSessionStorage.MaxDkgStartsAskedForFee;
                try
                {
                    FrostSessionStorage.MaxDkgStartsAskedForFee = 3;
                    AccountHolds(Minter.Address, 0);
                    var start = RekeyStartOf(key, vault, Minter, pool);
                    Assert.Equal(HttpStatusCode.OK, (await Send(client, "abort", End(start, Minter, vault))).Status);
                    for (var i = 0; i < 6; i++) FrostSessionStorage.NoteDkgStartAskedForFee("other-" + i, TimeUtil.GetTime() + 1, "xOther", "xOther", holds: FrostSessionStorage.MinDkgLeaderBalance, givenUp: true, unknown: true);
                    Assert.True(FrostSessionStorage.GaveUpDkgStart(start.SessionId, Minter.Address, Minter.Address));
                    Assert.NotEqual(HttpStatusCode.OK, (await Send(client, "start", start)).Status);
                }
                finally { FrostSessionStorage.MaxDkgStartsAskedForFee = prior; }
            });
        }

        /// <summary>
        /// A paid start is given the place of the creation that ranks lowest, which gets its last shares just then and goes on. The next in line gives its place, as
        /// where the shares came a moment sooner; and the one after that, where that one has its shares by then too. Where none is left the start is refused,
        /// and all is as it was: also the finished creation that was to go for the memory it takes.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(int.MaxValue)]
        public async Task AStartWhosePlaceIsKeptByItsShares_TakesTheNextInLine(int getTheirShares)
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var (now, priorFees) = (TimeUtil.GetTime(), FrostSessionStorage.TicketFeesForTests);
                try
                {
                    DKGSession Of(string leader) => new()
                    {
                        SessionId = Guid.NewGuid().ToString(), SmartContractUID = "uid-" + leader, LeaderAddress = leader, LeaderSigned = true, LeaderSignedTime = now, StartNamesTime = now,
                        ParticipantAddresses = pool.ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                    };
                    FrostSessionStorage.TicketFeesForTests = l => l == "xMe" ? 50M : 1M + int.Parse(l[2..]) * 0.01M;           // xF0 ranks lowest, xF1 next
                    var dealers = pool.Where(p => p != Globals.ValidatorAddress).ToList();
                    var others = Enumerable.Range(0, FrostSessionStorage.DkgPlaces(rekey: false)).Select(i => Of("xF" + i)).ToList();
                    var finished = Of("xF999");
                    var large = new string('x', 1_000_000);
                    for (var i = 0; i < 2_000; i++) finished.ReceivedSharesJson["x" + i] = large;                               // one text, counted each time
                    Assert.True(FrostSessionStorage.FinishDkg(finished));
                    foreach (var s in others.Append(finished)) Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
                    int UnderWay() => FrostSessionStorage.DkgPlaceHolders().Count(s => string.IsNullOrEmpty(s.RekeyOf) && FrostSessionStorage.DkgIsUnderWay(s, now));
                    Assert.Equal(others.Count, UnderWay());

                    var (start, chosen, given) = (Of("xMe"), FrostSessionStorage.DkgPlaceToTake(FrostSessionStorage.DkgPlaceHolders(), now, "xMe"), new List<DKGSession>());
                    Assert.Same(others[0], chosen);
                    var outcome = FrostSessionStorage.KeepDkgStart(start, s =>
                    {
                        var settled = FrostSessionStorage.SettleDkgPlace(chosen, s, now, out var gaveUp);
                        if (gaveUp != null) given.Add(gaveUp);
                        if (gaveUp != null && given.Count <= getTheirShares) foreach (var d in dealers) Assert.True(FrostSessionStorage.TakeDkgShare(gaveUp, d, "share"));
                        return settled;
                    }, now, out _);

                    var taken = getTheirShares < others.Count;
                    Assert.Equal(taken ? FrostSessionStorage.DkgKeep.Kept : FrostSessionStorage.DkgKeep.RoomFull, outcome);
                    Assert.Equal(others.Take(taken ? getTheirShares + 1 : others.Count), given);
                    for (var i = 0; i < others.Count; i++)
                    {
                        var ended = taken && i == getTheirShares;
                        Assert.Equal((i, !ended, ended), (i, FrostSessionStorage.DKGSessions.ContainsKey(others[i].SessionId), others[i].IsAborted));
                    }
                    Assert.Equal((taken, !taken), (FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId), start.IsAborted));
                    Assert.Equal(!taken, FrostSessionStorage.DKGSessions.ContainsKey(finished.SessionId));
                    Assert.Equal(others.Count, UnderWay());
                    foreach (var on in given.Where(s => !s.IsAborted)) Assert.True(FrostSessionStorage.FinishDkg(on));
                }
                finally { FrostSessionStorage.TicketFeesForTests = priorFees; }
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// The leader's signed start is to replace what an unsigned copy opened under its id, and is refused. The copy goes on as before, unless it was ended
        /// meanwhile: that one is not put back, as whoever ended it is done with it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACopyEndedWhileItWasToBeReplaced_IsNotPutBack(bool endedMeanwhile)
        {
            await InAnS3CMovesRekeyRoom((vault, key, pool, client) =>
            {
                var now = TimeUtil.GetTime();
                DKGSession Of(bool signed, string id) => new()
                {
                    SessionId = id, SmartContractUID = "uid-o", LeaderAddress = "xOwner", LeaderSigned = signed, LeaderSignedTime = now, StartNamesTime = now, StartBodyHash = signed ? "signed" : "unsigned",
                    ParticipantAddresses = pool.ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                };
                var held = Of(false, Guid.NewGuid().ToString());
                Assert.True(FrostSessionStorage.DKGSessions.TryAdd(held.SessionId, held));
                Assert.False(FrostSessionStorage.ReplaceWithSignedStart(Of(true, held.SessionId), "signed", _ => { if (endedMeanwhile) FrostSessionStorage.AbortDkg(held); return false; }, now, out var outcome));
                Assert.Equal(FrostSessionStorage.DkgKeep.RoomFull, outcome);
                Assert.Equal((endedMeanwhile, !endedMeanwhile), (held.IsAborted, FrostSessionStorage.DKGSessions.TryGetValue(held.SessionId, out var there)));
                if (!endedMeanwhile) Assert.Same(held, there);
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// The start of a re-key whose key has been due for three days is kept with the lower floor it is held to by then: how long its place stays its own goes by it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARekeysStart_IsKeptWithTheFloorOfItsTurn(bool dueForThreeDays)
        {
            await InAPublicVaultsRekeyRoom(async (vault, key, order, client) =>
            {
                var (priorTip, priorStep) = (Globals.LastBlock, Globals.RekeyFloorStepHeight);
                try
                {
                    if (dueForThreeDays)
                    {
                        await Apply(key.RekeyDueSinceVfxHeight + FrostDkgAttestation.RekeyStepAfterBlocks);
                        await ToNextEpoch(Signers.Take(3));
                    }
                    Globals.RekeyFloorStepHeight = key.RekeyDueSinceVfxHeight;
                    var tip = Globals.LastBlock.Height;
                    var leader = order.Single(a => BtcVaultKeyService.HoldsTurn(vault, a, tip));
                    Globals.ValidatorAddress = order.First(a => a != leader);
                    VBTCValidatorRegistry.InvalidateCache();
                    var start = RekeyStartOf(key, vault, Signer(leader), order);
                    var (status, body) = await Send(client, "start", start);
                    Assert.True(status == HttpStatusCode.OK, body);
                    var kept = FrostSessionStorage.DKGSessions[start.SessionId];
                    Assert.Equal((BtcVaultKeyService.TurnHeldSince(vault, leader, tip)?.Since, dueForThreeDays ? 0.80 : FrostDkgAttestation.RekeyParticipation(tip)), (kept.TurnSince, kept.RekeyFloor));
                }
                finally { (Globals.LastBlock, Globals.RekeyFloorStepHeight) = (priorTip, priorStep); }
            });
        }

        private async Task InAnS3CMovesRekeyRoom(Func<string, VaultDepositScriptRow, List<string>, HttpClient, Task> run)
        {
            var (priorMove, priorSynced, priorValidator) = (Globals.S3CVaultMoveHeight, Globals.IsChainSynced, Globals.ValidatorAddress);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var (key, pool) = (BtcAttestStore.ScriptRowForVault(vault)!, _pool.Select(p => p.Address).ToList());
                (Globals.IsChainSynced, Globals.ValidatorAddress) = (true, _pool[0].Address);
                FrostSessionStorage.CeremonyValidatorsForTests = () => 162;
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();
                foreach (var theirs in Enumerable.Range(0, FrostSessionStorage.DkgPlaces(rekey: true)).Select(i => "ended-fill-" + i))
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        ScriptHex = "5120" + theirs, SmartContractUID = theirs, RekeyDueSinceVfxHeight = key.RekeyDueSinceVfxHeight, MoveRequestedAtVfxHeight = key.MoveRequestedAtVfxHeight, MoveTo = key.MoveTo,
                        MoveRequestedBy = "xFill" + theirs.Split('-')[2],
                    });
                FrostSessionStorage.ForgetDueKeys();
                await run(vault, key, pool, new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()).CreateClient());
            }
            finally
            {
                (Globals.S3CVaultMoveHeight, Globals.IsChainSynced, Globals.ValidatorAddress) = (priorMove, priorSynced, priorValidator);
                FrostSessionStorage.CeremonyValidatorsForTests = null;
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.ForgetDueKeys();
            }
        }

        /// <summary>
        /// The same for a public vault's re-key: also where its leader's turn has passed since its last attempt; and where the room has places left but its
        /// leader's own two are held by attempts whose end did not arrive. An attempt at another vault is left alone.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ALeadersNextAttempt_TakesThePlaceOfItsLast_ForAPublicVaultToo(bool fullRoom)
        {
            await InAPublicVaultsRekeyRoom(async (vault, key, order, client) =>
            {
                var leader = Signer(order[1]); // it is not its turn
                var before = Enumerable.Range(0, 2).Select(i => RekeyStartOf(key, vault, leader, order, secondsAgo: 40 - 10 * i)).ToList();
                foreach (var start in before) Assert.Equal(HttpStatusCode.OK, (await Send(client, "start", start)).Status);
                var sessions = before.Select(s => FrostSessionStorage.DKGSessions[s.SessionId]).ToList();
                if (fullRoom) OthersHoldTheRekeyPlaces(order, null, free: 2);
                else sessions[0].RekeyOf = "another-vault";

                var places = RekeysUnderWay();
                var next = await Send(client, "start", RekeyStartOf(key, vault, leader, order));
                Assert.True(next.Status == HttpStatusCode.OK, next.Body);
                Assert.Equal((!fullRoom, fullRoom), (FrostSessionStorage.DKGSessions.ContainsKey(before[0].SessionId), FrostSessionStorage.DKGSessions.ContainsKey(before[1].SessionId)));
                Assert.Equal(places, RekeysUnderWay());
            });
        }
    }
}
