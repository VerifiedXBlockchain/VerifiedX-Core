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
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Public key ceremonies while blocks carry no heartbeat of most seats (UnlistedSeats, from Globals.KeyHoldersBySeatHeight). The seats, whom
    /// they hear from and their addresses come from applied blocks; the leader is the wallet's own route or the re-key loop; each start goes to a validator's real start route; the
    /// key made is judged by transaction validation and applied.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>The validators of a network as a leader asks them: one FROST server stands for all but those that <see cref="Refuse"/>.</summary>
        private sealed class Validators : IDisposable
        {
            private sealed class Handler : HttpMessageHandler
            {
                public Func<HttpRequestMessage, Task<HttpResponseMessage>> Answer = _ => throw new NotSupportedException();
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken token) => Answer(request);
            }

            private readonly HttpClient _prior = FrostMPCService.SigningHttpForTests;
            private readonly TestServer _server = new(new WebHostBuilder().UseStartup<FrostStartup>());
            private readonly Dictionary<string, Seat> _byAddress;
            private readonly HashSet<string> _refuse;
            /// <summary>Who was asked to take part, attempt by attempt.</summary>
            public readonly List<List<string>> Asked = new();
            /// <summary>What the server said to a start it did not take.</summary>
            public string? Refusal;
            /// <summary>What happens once an attempt has failed, before the next.</summary>
            public Func<Task> Failed = () => Task.CompletedTask;

            public Validators(IEnumerable<Seat> all, IEnumerable<Seat> refuse, string leader, string? rekeyOf)
            {
                _byAddress = all.ToDictionary(s => s.Address, StringComparer.Ordinal);
                _refuse = refuse.Select(s => IpOf(all.ToList().IndexOf(s))).ToHashSet(StringComparer.Ordinal);
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                var client = _server.CreateClient();
                FrostMPCService.SigningHttpForTests = new HttpClient(new Handler
                {
                    Answer = async request =>
                    {
                        if (_refuse.Contains(request.RequestUri!.Host)) return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
                        var sent = new HttpRequestMessage(request.Method, request.RequestUri.PathAndQuery);
                        if (request.Content != null) sent.Content = new StringContent(await request.Content.ReadAsStringAsync(), Encoding.UTF8, "application/json");
                        var answer = await client.SendAsync(sent);
                        if (!answer.IsSuccessStatusCode && request.RequestUri.AbsolutePath == "/frost/dkg/start") Refusal ??= await answer.Content.ReadAsStringAsync();
                        return answer;
                    },
                }) { Timeout = TimeSpan.FromSeconds(30) };
                FrostMPCService.AttemptRunnerForTests = async (uid, session, participants, auth, _) =>
                {
                    Asked.Add(participants.Select(p => p.ValidatorAddress).ToList());
                    var percent = rekeyOf == null ? FrostDkgAttestation.CreationThresholdPercent(Globals.LastBlock.Height + 1, false) : FrostDkgAttestation.RekeyThresholdPercentAt(Globals.LastBlock.Height + 1);
                    var attempt = new FrostMPCService.DkgAttempt();
                    await FrostMPCService.BroadcastDKGStart(session, uid, leader, participants, percent, auth, attempt.Failed, rekeyOf, attempt.Busy, attempt);
                    if (attempt.Failed.Count > 0)
                    {
                        attempt.Error = $"{attempt.Failed.Count} did not join: {attempt.Failed.First().Value} {Refusal}";
                        await FrostMPCService.AbortDkgAttempt(session, leader, participants, auth);
                        await Failed();
                        return attempt;
                    }
                    attempt.Result = KeyOf(uid, leader, participants.Select(p => _byAddress[p.ValidatorAddress]).ToList(), percent, rekeyOf);
                    return attempt;
                };
            }

            /// <summary>What a finished ceremony gives: a key, and every participant's word for it.</summary>
            private static FrostDKGResult KeyOf(string uid, string leader, List<Seat> participants, int percent, string? rekeyOf)
            {
                var threshold = FrostDkgAttestation.CeremonyThreshold(participants.Count, percent, rekeyOf);
                var canonical = FrostDkgAttestation.Canonical(participants.Select(p => p.Address));
                var groupKey = Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
                var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
                var package = FrostDkgAttestation.KeyPackageHash("package of " + uid);
                var message = FrostDkgAttestation.Message(uid, groupKey, address, leader, threshold, canonical, rekeyOf, package);
                return new FrostDKGResult
                {
                    SmartContractUID = uid, GroupPublicKey = groupKey, TaprootAddress = address, Threshold = threshold, ParticipantAddresses = canonical,
                    DKGProof = FrostDkgAttestation.BuildProof(uid, groupKey, address, leader, threshold, canonical,
                        participants.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = SignatureService.CreateSignature(message, p.Key, p.Pub) }), package),
                };
            }

            public void Dispose()
            {
                FrostMPCService.AttemptRunnerForTests = null;
                FrostMPCService.SigningHttpForTests = _prior;
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.UnshownDkgFailures.Clear();
                _server.Dispose();
            }
        }

        private static string IpOf(int seat) => $"45.33.{seat + 1}.7";

        /// <summary>
        /// Seats that hold their stake and answer at an address of their own; from block 602 on, blocks carry the heartbeats of the
        /// <paramref name="carried"/> first alone, up to block 1,750. This node is the last seat, and its own list knows where the carried ones
        /// are. Keys count their holders by the seats' roll call from the start. With <paramref name="lastOfTheOthers"/> one block more has the others'.
        /// </summary>
        private async Task WithHeartbeatsLeftOut(int seats, int carried, Func<Task> test, long? lastOfTheOthers = null)
        {
            var known = Globals.NetworkValidators.ToArray();
            var prior = (Globals.VbtcV2DkgAttestationHeight, Globals.FrostFFIAvailable, Globals.BTCNetwork, Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.KeyHoldersBySeatHeight);
            try
            {
                (Globals.VbtcV2DkgAttestationHeight, Globals.FrostFFIAvailable, Globals.BTCNetwork, Globals.KeyHoldersBySeatHeight) = (1, true, NBitcoin.Network.Main, Start);
                await Network(seats, Start);
                BtcAttestStore.SaveMeta(new AttestationMetaRow());
                await Apply(602, _seats.Select((s, i) => Life(s, ip: IpOf(i))).ToArray());
                for (var h = 750L; h <= 1_650; h += 150)
                {
                    await Through(h - 1);
                    await Apply(h, _seats.Take(carried).Select((s, i) => Life(s, ip: IpOf(i))).ToArray());
                    if (lastOfTheOthers is not { } last || last <= h || last >= h + 150) continue;
                    await Through(last - 1);
                    await Apply(last, _seats.Select((s, i) => (s, i)).Skip(carried).Select(x => Life(x.s, ip: IpOf(x.i))).ToArray());
                }
                await Through(1_750);
                foreach (var s in _seats)
                {
                    StateData.GetAccountStateTrei().DeleteMany(a => a.Key == s.Address);     // its messages made it one without a balance
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = s.Address, Balance = 5_000M, Nonce = 0 });
                }
                Globals.BitcoinAttestationRecordHeight = Start;
                VBTCValidatorRegistry.InvalidateCache();                                       // it is kept by height alone, from test to test
                BaseSignerSetPolicy.ForgetContacts();
                BtcVaultKeyService.ForgetAttempts();
                Globals.ValidatorAddress = InWallet(_seats[^1]);
                Globals.NetworkValidators.Clear();
                for (var i = 0; i < carried; i++) Globals.NetworkValidators.TryAdd(_seats[i].Address, new NetworkValidator { Address = _seats[i].Address, IPAddress = IpOf(i) });
                Assert.All(_seats, s => Assert.NotNull(ValidatorSeats.Row(s.Address)!.LastIPAddress));

                Assert.Equal(_seats.Take(lastOfTheOthers == null ? carried : seats).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal),
                    VBTCValidatorRegistry.GetActiveValidators().Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal));
                Assert.Equal(seats, ValidatorSeats.SetInForceAt(1_751)!.Members.Count);
                await test();
            }
            finally
            {
                VBTCValidatorRegistry.InvalidateCache();
                BaseSignerSetPolicy.ForgetContacts();
                BtcVaultKeyService.ForgetAttempts();
                Globals.NetworkValidators.Clear();
                foreach (var (address, validator) in known) Globals.NetworkValidators.TryAdd(address, validator);
                (Globals.VbtcV2DkgAttestationHeight, Globals.FrostFFIAvailable, Globals.BTCNetwork, Globals.RekeyFloorStepHeight, Globals.SweepAndStepAgreeHeight, Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.KeyHoldersBySeatHeight) = prior;
            }
        }

        private static string InWallet(Seat s)
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = s.Address, PublicKey = s.Pub, PrivateKey = "0" + s.Key.secret.ToString("x"), Balance = 5_000M });
            return s.Address;
        }

        /// <summary>A vault whose key these seats hold, due since the block given.</summary>
        private static VaultDepositScriptRow DueKey(IEnumerable<Seat> holders, long dueSince, int? threshold = null)
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var held = holders.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var groupKey = Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, NBitcoin.Network.Main)!;
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = "xMinter", OwnerAddress = "xMinter", ContractData = VbtcTestContracts.VaultContractData(uid, "xMinter", address, groupKey, snapshot: held),
            });
            var row = new VaultDepositScriptRow
            {
                ScriptHex = NBitcoin.BitcoinAddress.Create(address, NBitcoin.Network.Main).ScriptPubKey.ToHex(), SmartContractUID = uid, DepositAddress = address, KeyUID = uid,
                Holders = held, MinSigners = threshold ?? FrostDkgAttestation.PairThreshold(held.Count), CreatedAtVfxHeight = 1, RekeyDueSinceVfxHeight = dueSince,
            };
            BtcAttestStore.SaveScript(row);
            return row;
        }

        /// <summary>
        /// Forty seats, three of which decide what blocks carry: for more than 1,000 blocks that is their own heartbeats alone, and
        /// they join no ceremony. The owner's wallet makes a vault with the 37 others, and its creation is valid. There its holders are found for a
        /// signature.
        /// </summary>
        [Fact]
        public Task AVaultIsMadeWithTheSeatsThatAnswer_ThoughNoRecentBlockCarriesTheirHeartbeats() => WithHeartbeatsLeftOut(40, 3, async () =>
        {
            var owner = NewSeat();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = owner.Address, Balance = 2_000M, Nonce = 0 });
            InWallet(owner);
            using var reachable = new FrostDkgCreationRoomTests.Reachable();
            using var validators = new Validators(_seats, refuse: _seats.Take(3), owner.Address, rekeyOf: null);

            var begun = JObject.Parse(await new VBTCController().InitiateMPCCeremony(owner.Address));
            Assert.True((bool)begun["Success"]!, begun.ToString());
            var ceremony = VBTCController.HeldCeremony((string)begun["CeremonyId"]!)!;
            for (var until = DateTime.UtcNow.AddSeconds(60); ceremony.Status is not (CeremonyStatus.Completed or CeremonyStatus.Failed) && DateTime.UtcNow < until;) await Task.Delay(20);

            Assert.True(ceremony.Status == CeremonyStatus.Completed, $"{ceremony.Status}: {ceremony.ErrorMessage} {validators.Refusal}");
            var others = _seats.Skip(3).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.Equal(others, ceremony.ValidatorSnapshot!.OrderBy(a => a, StringComparer.Ordinal));
            var body = VbtcTestContracts.VaultContractData(ceremony.ContractUID!, owner.Address, ceremony.DepositAddress!, ceremony.FrostGroupPublicKey, snapshot: ceremony.ValidatorSnapshot, dkgProof: ceremony.DKGProof);
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = owner.Address, ToAddress = owner.Address, Amount = 0.0M, Fee = 0, Nonce = 0, TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = ceremony.ContractUID, Data = body, MD5List = "NA" } }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, 1_751);
            Assert.True(ok, why);

            Assert.Equal(Enumerable.Range(3, 37).Select(i => (_seats[i].Address, IpOf(i))).OrderBy(s => s.Address, StringComparer.Ordinal),
                FrostHolderEndpoints.OfInactive(ceremony.ValidatorSnapshot!, VBTCValidatorRegistry.GetActiveValidators()).Select(v => (v.ValidatorAddress, v.IPAddress)));
        });

        /// <summary>
        /// A block is the tip before its state is applied, and at a change point the seats of the next blocks are not there until then. A start
        /// from anyone that a node judges in between leaves it with all the seats once the block is applied.
        /// </summary>
        [Fact]
        public Task AStartJudgedWhileAChangePointIsApplied_LeavesTheSeatsToBeFound() => WithHeartbeatsLeftOut(10, 3, async () =>
        {
            await Through(1_799);
            var block = new Block { Height = 1_800, Hash = Hex(1_800), PrevHash = Hex(1_799), StateRoot = "root1800", Timestamp = 1_800_001_800L, Transactions = new List<Transaction>() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Globals.LastBlock = block;
            var stranger = NewSeat();
            using (var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>()))
            {
                var start = new FrostDKGStartRequest
                {
                    SessionId = FrostDkgLeaderAuth.NewSessionId(stranger.Address), SmartContractUID = "x", LeaderAddress = stranger.Address, Timestamp = TimeUtil.GetTime(), LeaderSignature = "none",
                    ParticipantAddresses = new List<string> { _seats[5].Address }, RequiredThreshold = 51,
                };
                var answer = await server.CreateClient().PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
                Assert.Contains("is not a registered active vBTC validator", await answer.Content.ReadAsStringAsync());
            }
            Assert.True(await StateData.UpdateTreis(block));
            CacheTip.StateApplied();                                                                 // as BlockValidatorService does then
            Assert.Equal(10, FrostDkgAttestation.PublicAtTip().Count);
            Assert.NotNull(UnlistedSeats.Find(_seats[5].Address));
        });

        /// <summary>The same for a due key: a seat without a recent heartbeat on chain leads, its re-key is valid, and the block with it gives the vault its new key.</summary>
        [Fact]
        public Task ADueKeyIsReplacedByTheSeatsThatAnswer_ThoughNoRecentBlockCarriesTheirHeartbeats() => WithHeartbeatsLeftOut(40, 3, async () =>
        {
            var key = DueKey(_seats, dueSince: 100);
            var me = _seats[^1].Address;
            using var reachable = new FrostDkgCreationRoomTests.Reachable();
            using var validators = new Validators(_seats, refuse: _seats.Take(3), me, rekeyOf: key.SmartContractUID);

            Assert.Contains(me, BtcVaultKeyService.Eligible(1_750));
            Assert.Equal(new[] { key.SmartContractUID }, await BtcVaultKeyService.TickAsync(me, 1_750));

            var rekey = TransactionData.GetPool().FindAll().SingleOrDefault(t => t.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY);
            Assert.True(rekey != null, $"no re-key was sent; asked {string.Join(", ", validators.Asked.Select(a => a.Count))}; {validators.Refusal}");
            await Apply(1_751, rekey!);
            var current = BtcAttestStore.ScriptRowForVault(key.SmartContractUID)!;
            Assert.Equal((1, 37, 0L), (current.Generation, current.Holders.Count, current.RekeyDueSinceVfxHeight));
            Assert.DoesNotContain(current.Holders, _seats.Take(3).Select(s => s.Address).Contains);
        });

        /// <summary>
        /// The last heartbeat of two seats falls out of the recent blocks while a ceremony runs. The seats hear from them, so they count as before and
        /// take part in the next attempt too, though the first was spent on another.
        /// </summary>
        [Fact]
        public Task SeatsWhoseLastHeartbeatIsNoLongerRecent_TakePartInTheNextAttempt() => WithHeartbeatsLeftOut(40, 38, async () =>
        {
            Assert.Empty(UnlistedSeats.At(1_750));
            var owner = NewSeat();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = owner.Address, Balance = 2_000M, Nonce = 0 });
            InWallet(owner);
            using var validators = new Validators(_seats, refuse: _seats.Take(1), owner.Address, rekeyOf: null) { Failed = () => Through(1_760) };
            var run = await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, FrostDkgAttestation.PublicAtTip(), 51,
                participantShortfall: n => FrostDkgAttestation.PreCeremonyShortfall(n, false, 0));

            Assert.Equal(_seats.Skip(38).Select(s => s.Address).ToHashSet(StringComparer.Ordinal), UnlistedSeats.At(1_760).Keys.ToHashSet(StringComparer.Ordinal));
            Assert.True(run.Result != null, run.Error + validators.Refusal);
            Assert.Equal(new[] { 40, 39 }, validators.Asked.Select(a => a.Count));
        }, lastOfTheOthers: 755);

        /// <summary>
        /// Blocks carry the heartbeats of six of ten seats. The six say that they did not hear from two of the others, who answer a leader all the
        /// same: their share would count for no key, so no leader asks the two, nobody takes part with them, and neither has a turn to replace a key.
        /// The other two are only left out of blocks, and take part. One of the silent is back with a heartbeat.
        /// </summary>
        [Fact]
        public Task ASeatTheOthersDoNotHear_IsInNoCeremony_UntilItsNextHeartbeat() => WithHeartbeatsLeftOut(10, 6, async () =>
        {
            var (silent, leftOut) = (_seats.Skip(6).Take(2).Select(s => s.Address).ToList(), _seats.Skip(8).Select(s => s.Address).ToList());
            await Apply(1_751, _seats.Take(6).Select((s, i) => Life(s, rollCall: Naming(_seats.Skip(6).Take(2), 1_800), ip: IpOf(i))).ToArray());
            await Through(1_800);
            Assert.Equal(silent.OrderBy(a => a, StringComparer.Ordinal), SilentAt(1_800).OrderBy(a => a, StringComparer.Ordinal));

            void InCeremonies(params string[] others)
            {
                var expected = _seats.Take(6).Select(s => s.Address).Concat(others).OrderBy(a => a, StringComparer.Ordinal).ToList();
                var tip = Globals.LastBlock.Height;
                Assert.Equal(expected, FrostDkgAttestation.PublicAtTip().Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal));
                Assert.Equal(expected, FrostDkgAttestation.EligibleAtTip().Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal));
                Assert.Equal(expected, BtcVaultKeyService.Eligible(tip));
                Assert.All(_seats, s => Assert.Equal(expected.Contains(s.Address), UnlistedSeats.Find(s.Address) != null));
                Assert.All(_seats, s => Assert.Equal(expected.Contains(s.Address), FrostSessionStorage.RekeyLeaderRefusal(s.Address) == null));
            }
            InCeremonies(leftOut.ToArray());
            await Apply(1_801, Life(_seats[6], ip: IpOf(6)));
            InCeremonies(leftOut.Append(silent[0]).ToArray());
        });

        /// <summary>
        /// The seats a start may name beyond the registry are those the chain counts: not one that is no seat, one that asked to leave, one
        /// without its stake, or one that is slashed; not one the other seats do not hear from; and none below the height from which keys count their
        /// holders by the seats. Each start goes to a validator's own route.
        /// </summary>
        [Theory]
        [InlineData("a seat", true)]
        [InlineData("no seat", false)]
        [InlineData("asked to leave", false)]
        [InlineData("without its stake", false)]
        [InlineData("slashed", false)]
        [InlineData("not heard", false)]
        [InlineData("before the height", false)]
        public Task AStartNamingOneTheRegistryDoesNotList_IsJoinedOnlyForASeatThatCounts(string which, bool joined) => WithHeartbeatsLeftOut(10, 9, async () =>
        {
            var prior = (Globals.MigrateFirstHeight, Globals.SlashBurnHeight);
            try
            {
                Globals.MigrateFirstHeight = 1;
                var named = which == "no seat" ? NewSeat() : _seats[^1];
                var account = new AccountStateTrei { Key = named.Address, Balance = which == "without its stake" ? 4_999M : 5_000M, Nonce = 0 };
                StateData.GetAccountStateTrei().DeleteMany(a => a.Key == named.Address);
                StateData.GetAccountStateTrei().InsertSafe(account);
                if (which == "asked to leave")
                {
                    var row = ValidatorSeats.Row(named.Address)!;
                    row.LeaveRequestedAtHeight = 1_700;
                    SeatRows.Upsert(row);
                }
                if (which == "slashed")
                {
                    Globals.SlashBurnHeight = 1;
                    var bond = ValidatorBond.Row(named.Address)!;
                    bond.SlashedAtHeight = 1_700;
                    DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(bond);
                }
                if (which == "not heard")
                {
                    var set = ValidatorSeats.SetInForceAt(1_751)!;
                    set.SilentMembers = new List<string> { named.Address };
                    DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(set);
                }
                if (which == "before the height") Globals.KeyHoldersBySeatHeight = 1_752;
                Globals.ValidatorAddress = _seats[0].Address;
                Assert.Null(VBTCValidatorRegistry.GetValidator(named.Address));
                Assert.Equal(joined, FrostDkgAttestation.EligibleAtTip().Any(v => v.ValidatorAddress == named.Address));
                Assert.Equal(joined ? named.Pub : null, FrostShareCrypto.VerifiedPublicKey(named.Address));
                Assert.Equal(joined, FrostSessionStorage.RekeyLeaderRefusal(named.Address) == null);

                var owner = NewSeat();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = owner.Address, Balance = 2_000M, Nonce = 0 });
                InWallet(owner);
                using var validators = new Validators(_seats.Append(named).DistinctBy(s => s.Address), refuse: Enumerable.Empty<Seat>(), owner.Address, rekeyOf: null);
                var participants = _seats.Take(9).Append(named).Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = IpOf(i) }).ToList();
                var attempt = new FrostMPCService.DkgAttempt();
                await FrostMPCService.BroadcastDKGStart(FrostDkgLeaderAuth.NewSessionId(owner.Address), FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, participants, 51, null, attempt.Failed, null, attempt.Busy, attempt);

                Assert.True(joined == (attempt.Failed.Count == 0), validators.Refusal ?? "joined");
                if (!joined) Assert.Contains($"Participant {named.Address} is not a registered active vBTC validator", validators.Refusal);
            }
            finally { (Globals.MigrateFirstHeight, Globals.SlashBurnHeight) = prior; }
        });

        /// <summary>
        /// A key these seats made is signed for at the address the chain keeps for each, though this node never saw them in the registry, and
        /// they have a validator's room for connections here, also past the blocks read for the address of a validator no longer listed.
        /// Where the chain keeps no address, the leader of a ceremony asks a seat where this node's list of validators has it.
        /// </summary>
        [Fact]
        public Task ASeatWithoutARecentHeartbeat_IsFoundAtTheAddressTheChainKeeps() => WithHeartbeatsLeftOut(10, 3, async () =>
        {
            var others = _seats.Skip(3).ToList();
            var listed = VBTCValidatorRegistry.GetActiveValidators();
            var found = FrostHolderEndpoints.OfInactive(_seats.Select(s => s.Address), listed);
            Assert.Equal(others.Select(s => (s.Address, ValidatorSeats.Row(s.Address)!.LastIPAddress)).OrderBy(s => s.Address, StringComparer.Ordinal), found.Select(v => (v.ValidatorAddress, (string?)v.IPAddress)));

            await Through(602 + FrostConnectionLimits.BondedAddressBlocks + 1);
            await Apply(Globals.LastBlock.Height + 1, _seats.Take(3).Select((s, i) => Life(s, ip: IpOf(i))).ToArray());
            var room = FrostConnectionLimits.FundedValidatorAddresses()!;
            Assert.All(Enumerable.Range(3, 7), i => Assert.Contains(IpOf(i), room));

            var row = ValidatorSeats.Row(others[0].Address)!;
            row.LastIPAddress = null;
            SeatRows.Upsert(row);
            await Apply(Globals.LastBlock.Height + 1);
            Assert.True(Globals.NetworkValidators.TryAdd(row.Address, new NetworkValidator { Address = row.Address, IPAddress = "45.34.1.1" }));
            try { Assert.Equal("45.34.1.1", FrostDkgAttestation.PublicAtTip().Single(v => v.ValidatorAddress == row.Address).IPAddress); }
            finally { Globals.NetworkValidators.TryRemove(row.Address, out _); }
        });

        /// <summary>
        /// A share of a key such seats hold is backed up as any other: this node sends its own to every holder, listed or not, and keeps one a
        /// seat without a recent heartbeat sends it and gives it back. One that is no seat has nothing kept. Requests go to the real routes.
        /// </summary>
        [Fact]
        public Task AShareIsBackedUpWithSeatsThatHaveNoRecentHeartbeat() => WithHeartbeatsLeftOut(10, 3, async () =>
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var groupKey = "02" + new string('b', 64);
            var holders = _seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToArray();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = "xMinter", OwnerAddress = "xMinter", ContractData = VbtcTestContracts.VaultContractData(uid, "xMinter", "bc1qfixture", groupKey, snapshot: holders),
            });
            var priorHttp = FrostKeyBackupService.BackupHttpForTests;
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            async Task<(HttpStatusCode Status, string Body)> Post(string route, object body)
            {
                var answer = await client.PostAsync(route, new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json"));
                return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
            }
            try
            {
                var sentTo = new System.Collections.Concurrent.ConcurrentBag<string>();
                FrostKeyBackupService.BackupHttpForTests = new HttpClient(new BackupPeers { Asked = sentTo.Add });
                Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
                {
                    SmartContractUID = uid, ValidatorAddress = _seats[^1].Address, KeyPackage = "share", PubkeyPackage = "public", GroupPublicKey = groupKey,
                    ParticipantOrderJson = JsonConvert.SerializeObject(holders), CreatedTimestamp = TimeUtil.GetTime(),
                }));
                for (var until = DateTime.UtcNow.AddSeconds(20); sentTo.Count < 9 && DateTime.UtcNow < until;) await Task.Delay(20);
                Assert.Equal(Enumerable.Range(0, 9).Select(IpOf).OrderBy(a => a, StringComparer.Ordinal), sentTo.OrderBy(a => a, StringComparer.Ordinal));

                async Task<(HttpStatusCode Status, string Body)> Store(Seat from)
                {
                    var (at, hash, blob) = (TimeUtil.GetTime(), new string('a', 64), FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(new byte[200]));
                    return await Post("/frost/backup/store", new
                    {
                        OwnerAddress = from.Address, SmartContractUID = uid, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = groupKey, Version = 1, Timestamp = at,
                        Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildStoreSignMessage(from.Address, uid, at, 1, groupKey, hash, blob), from.Key, from.Pub),
                    });
                }
                async Task<(HttpStatusCode Status, string Body)> Recover(Seat from)
                {
                    var (at, nonce, peer) = (TimeUtil.GetTime(), FrostKeyBackupService.NewRecoveryNonce(), FrostHolderIdentity.Current);
                    return await Post("/frost/backup/recover", new
                    {
                        RequesterAddress = from.Address, PeerAddress = peer, Timestamp = at, Nonce = nonce,
                        Signature = SignatureService.CreateSignature(FrostKeyBackupService.BuildRecoverySignMessage(from.Address, peer, at, nonce), from.Key, from.Pub),
                    });
                }
                Assert.Null(VBTCValidatorRegistry.GetValidator(_seats[5].Address));
                Assert.False(FrostHolderIdentity.HoldsLiveKey(_seats[5].Address));
                var kept = await Store(_seats[5]);
                Assert.True(kept.Status == HttpStatusCode.OK, kept.Body);
                var back = await Recover(_seats[5]);
                Assert.True(back.Status == HttpStatusCode.OK && back.Body.Contains(uid), back.Body);

                var stranger = NewSeat();
                Assert.Equal(HttpStatusCode.Forbidden, (await Store(stranger)).Status);
                Assert.Equal(HttpStatusCode.Forbidden, (await Recover(stranger)).Status);
            }
            finally { FrostKeyBackupService.BackupHttpForTests = priorHttp; }
        });

        /// <summary>Answers each request with what <see cref="Answer"/> gives, and notes them.</summary>
        private sealed class AskedPeers : HttpMessageHandler
        {
            public readonly List<Uri> Asked = new();
            public Func<Uri, string?> Answer = _ => null;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken token)
            {
                lock (Asked) Asked.Add(request.RequestUri!);
                var body = Answer(request.RequestUri!);
                return Task.FromResult(new HttpResponseMessage(body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json") });
            }
        }

        /// <summary>
        /// Of ten holders seven are seats without a recent heartbeat on chain. One of them stopped validating and moved: a node its word did
        /// not reach asks the others where it is, and then has its new address for a signature. What another said before it validated last
        /// is not taken: it is asked at its address on chain.
        /// </summary>
        [Fact]
        public Task ASeatThatStoppedValidatingAndMoved_IsLookedUp() => WithHeartbeatsLeftOut(10, 3, async () =>
        {
            var key = DueKey(_seats, dueSince: 0);
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = new string('a', 64) + ":0", SmartContractUID = key.SmartContractUID, ValueSats = 100_000, Status = VaultCoinStatus.Unspent, FreeOf = key.SmartContractUID, ScriptHex = key.ScriptHex, CreatedInHeight = 1 }, null);
            var (me, moved, at, now) = (_seats[^1].Address, _seats[5], "45.44.5.5", TimeUtil.GetTime());
            var back = _seats[4];
            var lastLife = BlockchainData.GetBlockByHeight(ValidatorSeats.Row(back.Address)!.LastSignOfLifeHeight)!;
            lastLife.Timestamp = now - 100;
            BlockchainData.GetBlocks().DeleteManySafe(b => b.Height == lastLife.Height);
            BlockchainData.GetBlocks().InsertSafe(lastLife);
            string Word(Seat s, long said) => JsonConvert.SerializeObject(new { Success = true, Address = s.Address, IPAddress = at, Timestamp = said, Signature = SignatureService.CreateSignature(FrostHolderEndpoints.Message(s.Address, at, said), s.Key, s.Pub) });
            var words = new Dictionary<string, string> { [moved.Address] = Word(moved, now), [back.Address] = Word(back, now - 101) };
            var peers = new AskedPeers { Answer = url => words.GetValueOrDefault(url.AbsolutePath.Split('/').Last()) };
            FrostHolderIdentity.ForgetForTests();
            FrostHolderEndpoints.ForgetFoundForTests();
            NodeHttp.PeerHandlerForTests = peers;
            try
            {
                await FrostHolderEndpoints.KeepFoundAsync(me);
                Assert.Equal(_seats.Skip(3).Take(6).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal),       // not the listed three, nor itself
                    peers.Asked.Select(url => url.AbsolutePath.Split('/').Last()).Distinct().OrderBy(a => a, StringComparer.Ordinal));
                Assert.Equal(at, Assert.Single(FrostHolderEndpoints.OfInactive(new[] { moved.Address }, VBTCValidatorRegistry.GetActiveValidators())).IPAddress);
                Assert.Equal(IpOf(4), Assert.Single(FrostHolderEndpoints.OfInactive(new[] { back.Address }, VBTCValidatorRegistry.GetActiveValidators())).IPAddress);
            }
            finally
            {
                NodeHttp.PeerHandlerForTests = null;
                FrostHolderEndpoints.ForgetFoundForTests();
                FrostHolderIdentity.ForgetForTests();
            }
        });

        /// <summary>The coins other withdrawals hold are asked of every holder that takes part: also of one without a recent heartbeat on chain, the only one that says so here.</summary>
        [Fact]
        public Task ACoinHeldAtASeatWithoutARecentHeartbeat_IsFound() => WithHeartbeatsLeftOut(10, 3, async () =>
        {
            var key = DueKey(_seats, dueSince: 0);
            var (coin, priorHttp, priorHeight) = (new string('c', 64) + ":1", FrostMPCService.PinsHttpForTests, Globals.VbtcWithdrawalConcurrencyHeight);
            var peers = new AskedPeers { Answer = url => JsonConvert.SerializeObject(new { Success = true, Pins = url.Host != IpOf(5) ? Array.Empty<object>() : new object[] { new { WithdrawalRequestHash = "another", BtcTxId = "t", Outpoints = new[] { coin }, Reclaimable = false } } }) };
            try
            {
                Globals.VbtcWithdrawalConcurrencyHeight = 1;
                FrostMPCService.PinsHttpForTests = new HttpClient(peers);
                Assert.Equal(new[] { coin }, (await VBTCService.GetHeldCoins(key.SmartContractUID, "this one")).Live);
            }
            finally { (FrostMPCService.PinsHttpForTests, Globals.VbtcWithdrawalConcurrencyHeight) = (priorHttp, priorHeight); }
        });

        /// <summary>The other validators' store routes: each answers that it kept what it was sent.</summary>
        private sealed class BackupPeers : HttpMessageHandler
        {
            public Action<string> Asked = _ => { };
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken token)
            {
                var blob = JObject.Parse(await request.Content!.ReadAsStringAsync(token))["EncryptedBlob"]!.ToString();
                Asked(request.RequestUri!.Host);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(blob))).ToLowerInvariant();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, StoredHash = hash }), Encoding.UTF8, "application/json") };
            }
        }
    }
}
