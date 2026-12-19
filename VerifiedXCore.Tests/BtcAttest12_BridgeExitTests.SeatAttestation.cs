using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Controllers;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-X2: from SeatRolesHeight a Base burn pays out only once two thirds of the seats of P have each signed, from their
    /// own read of Base, what it was (burn, kind, amount, destination, burner, least payout, the seats' change point and the
    /// chain). The signatures ride in a sender-less VBTC_V2_BURN_ATTESTATION; the exit needs a matching one recorded first.
    /// The committee's votes stay, and no longer decide alone.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private sealed class SeatsInForce : IDisposable
        {
            private readonly (long, long, long) _prior = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks);
            public SeatsInForce(IEnumerable<V> seats, long rolesHeight)
            {
                Globals.SeatPopulationHeight = 1;
                Globals.SeatChangePointBlocks = 100_000;                     // one set, taken at block 1, for every height here
                Globals.SeatRolesHeight = rolesHeight;
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
                {
                    ChangePointHeight = 1, Members = seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = seats.Count(),
                });
                if (BlockchainData.GetBlockByHeight(0) == null)
                    BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 0, Hash = "genesis-of-the-exit-tests", Transactions = new List<VfxTx>() });
                ConsensusMessageFormatter.ForgetGenesisForTests();
                BurnAttestations.ResetReadsForTests();
            }
            public void Dispose()
            {
                (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks) = _prior;
                ConsensusMessageFormatter.ForgetGenesisForTests();
                BurnAttestations.AskSeat = BurnAttestationsAskSeatAsReleased;
            }
        }

        private static readonly Func<string, BurnAttestations.Claim, long, Task<(BurnAttestations.SeatSignature? Signature, string? Refusal)>> BurnAttestationsAskSeatAsReleased = BurnAttestations.AskSeat;
        private static readonly string SeatBurner = "0x" + new string('b', 40);

        private static BurnAttestations.SeatSignature SeatSigns(V seat, BurnAttestations.Claim c, long epoch) => new()
        {
            Signer = seat.Address,
            Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BurnAttestations.Message(c, epoch), seat.Key, seat.Pub),
        };

        private static VfxTx Attested(BurnAttestations.Claim c, IEnumerable<V> seats, long epoch = 1) =>
            BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, BurnAttestations.ToData(c, epoch, seats.Select(s => SeatSigns(s, c, epoch))));

        [Fact]
        public async Task FromTheRolesHeight_AnExitNeedsTwoThirdsOfTheSeatsToAttestItsBurn()
        {
            await Start();
            SeatTheCommittee();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);   // four seats: three must sign
            var exit = Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M));
            await RefusedInBlock(exit, "is not attested");

            var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
            await RefusedInBlock(Attested(claim, Signers.Take(2)), "it needs 3 of 4");
            await RefusedInBlock(Attested(claim, Signers.Take(2).Append(Unfunded)), "is not a seat");
            await RefusedInBlock(Attested(claim, Signers.Take(3), epoch: 2), "change point");
            var otherAmount = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_001, Destination = BtcDest, Burner = SeatBurner };
            var forged = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION,
                BurnAttestations.ToData(claim, 1, Signers.Take(2).Select(s => SeatSigns(s, claim, 1)).Append(SeatSigns(Signers[2], otherAmount, 1))));
            await RefusedInBlock(forged, "not over this burn");

            // Attested for another amount: recorded, but it does not match the exit.
            var other = NewBurn();
            await Mine(Attested(new BurnAttestations.Claim { BurnHash = other, BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner }, Signers.Take(3)));
            await RefusedInBlock(Exit(other, BtcDest, (lockId, vault.Uid, 0.004M)), "not 400000");

            // A refund and a pool unlock are held to the same record: the burner a refund pays, the address a pool unlock credits.
            var refundBurn = NewBurn();
            var burner = "0x" + new string('b', 40);
            await Mine(Attested(new BurnAttestations.Claim { BurnHash = refundBurn, BurnType = BurnAttestations.Refund, AmountSats = 5_000, Burner = burner }, Signers.Take(3)));
            Assert.Null(BurnAttestations.ExitRefusal(BurnAttestations.Refund, refundBurn, 5_000, null, null, burner, Tip + 1));
            Assert.Contains("not 0x", BurnAttestations.ExitRefusal(BurnAttestations.Refund, refundBurn, 5_000, null, null, "0x" + new string('c', 40), Tip + 1));
            Assert.Contains("is not attested", BurnAttestations.ExitRefusal(BurnAttestations.PoolExit, refundBurn, 5_000, Minter.Address, null, null, Tip + 1));

            // Nothing but what Base shows can be recorded first: no attestation without the burner, no least payout but on an
            // exit to Bitcoin. Otherwise a wrong record would hold the burn's one row against the right one.
            var noBurner = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest };
            await RefusedInBlock(Attested(noBurner, Signers.Take(3)), "names the burner");
            var poolWithMinimum = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.PoolExit, AmountSats = 400_000, Destination = Minter.Address, Burner = SeatBurner, MinPayoutSats = 1 };
            await RefusedInBlock(Attested(poolWithMinimum, Signers.Take(3)), "least payout");

            // One attestation of a burn waits in the mempool, however it is wrapped.
            Assert.True(await TransactionData.AddToPool(Attested(claim, Signers.Take(3))));
            Assert.False(await TransactionData.AddToPool(Attested(claim, Signers.Skip(1))));
            TransactionData.GetPool().DeleteAll();

            await Mine(Attested(claim, Signers.Take(3)));
            Assert.Equal(3, BurnAttestations.Row(burn, BurnAttestations.BtcExit)!.Signers.Count);
            await RefusedInBlock(Attested(claim, Signers.Skip(1)), "already attested");
            await Mine(exit);
        }

        [Fact]
        public async Task BelowTheRolesHeight_NothingChanges()
        {
            await Start();
            SeatTheCommittee();
            var vault = await CreateVault(Tip + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var burn = NewBurn();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1_000);
            var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
            await RefusedInBlock(Attested(claim, Signers.Take(3)), "roles height");
            await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
        }

        /// <summary>A seat signs only what its own read of Base shows, and only as a seat of the epoch it is asked for.</summary>
        [Fact]
        public async Task ASeat_SignsOnlyWhatItsOwnReadOfBaseShows()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var priorAddress = Globals.ValidatorAddress;
            var priorSeam = BaseBridgeService.BurnEventsForTests;
            Globals.ValidatorAddress = me.Address;
            var burn = NewBurn();
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "")
                : (false, null, "no such burn");
            try
            {
                var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
                var (signature, refusal) = await BurnAttestations.SignAsync(claim, 1, me.Address);
                Assert.True(signature != null, refusal);
                Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(me.Address, BurnAttestations.Message(claim, 1), signature!.Signature));

                Assert.Contains("another destination", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = "bc1qelsewhere", Burner = SeatBurner }, 1, me.Address)).Refusal);
                Assert.Contains("sats burned", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner }, 1, me.Address)).Refusal);
                Assert.Contains("change point", (await BurnAttestations.SignAsync(claim, 2, me.Address)).Refusal);
                Assert.Contains("names the burner", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest }, 1, me.Address)).Refusal);
                Assert.Contains("another burner", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = "0x" + new string('c', 40) }, 1, me.Address)).Refusal);
                Assert.Contains("one spelling", (await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = "not-a-burn", BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, 1, me.Address)).Refusal);

                // A burn Base does not show yet is not asked for again at each request.
                var reads = 0;
                var unknown = NewBurn();
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => { reads++; return (false, null, BaseBridgeService.NotYetOnBase + ": no receipt"); };
                var unknownClaim = new BurnAttestations.Claim { BurnHash = unknown, BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner };
                await BurnAttestations.SignAsync(unknownClaim, 1, me.Address);
                await BurnAttestations.SignAsync(unknownClaim, 1, me.Address);
                Assert.Equal(1, reads);

                Globals.ValidatorAddress = Unfunded.Address;
                Assert.Contains("not a seat", (await BurnAttestations.SignAsync(claim, 1, me.Address)).Refusal);
            }
            finally
            {
                Globals.ValidatorAddress = priorAddress;
                BaseBridgeService.BurnEventsForTests = priorSeam;
            }
        }

        /// <summary>
        /// Every caster that holds a burn asks each seat about it, at about the same time: the seat reads Base once for all of
        /// them, and the read counts to no asker but the one whose ask began it.
        /// </summary>
        [Fact]
        public async Task ASeatAskedAboutABurnByManyAtOnce_ReadsBaseOnce()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var (priorAddress, priorSeam) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests);
            Globals.ValidatorAddress = me.Address;
            var burn = NewBurn();
            var reads = 0;
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) =>
            {
                System.Threading.Interlocked.Increment(ref reads);
                System.Threading.Thread.Sleep(300);                              // a read of Base takes a while
                return hash == burn && !vfxExit ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "")
                    : (false, null, "no such burn");
            };
            BurnAttestations.ResetReadsForTests();
            try
            {
                var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
                var answers = await Task.WhenAll(Signers.Skip(1).Select(asker => Task.Run(() => BurnAttestations.SignAsync(claim, 1, asker.Address))));
                Assert.Equal(1, reads);
                Assert.All(answers, a => Assert.True(a.Signature != null, a.Refusal));

                // An asker whose share of reads is spent reads nothing for another: asking together, the other asker's ask
                // is read, whichever of the two came first.
                BurnAttestations.ResetReadsForTests();
                var spent = Signers[1].Address;
                for (var i = 0; i < BurnAttestations.ReadsPerAskerPerMinute; i++)
                    await BurnAttestations.SignAsync(new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = BtcDest, Burner = SeatBurner }, 1, spent);
                reads = 0;
                var together = await Task.WhenAll(Task.Run(() => BurnAttestations.SignAsync(claim, 1, spent)), Task.Run(() => BurnAttestations.SignAsync(claim, 1, Signers[2].Address)));
                // The spent asker is refused, or shares the other's read when that began first: it costs a read either way.
                Assert.True(together[0].Signature != null || (together[0].Refusal ?? "").Contains("this asker's"), together[0].Refusal); // its share, or its misses
                Assert.True(together[1].Signature != null, together[1].Refusal);
                Assert.Equal(1, reads);
            }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests) = (priorAddress, priorSeam);
                BurnAttestations.ResetReadsForTests();
            }
        }

        /// <summary>
        /// The route answers only a request its asker signed, at a time near this node's clock, from a seat or a caster of the
        /// committee; a refusal bans nobody. Each asker has its own share of the seat's Base reads, so one asker's requests
        /// cannot use up the reads another's burns need.
        /// </summary>
        [Fact]
        public async Task TheRoute_AnswersOnlyASignedRequestFromASeatOrCaster_AndEachAskerHasItsOwnShareOfReads()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var me = Signers[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
            var (priorAddress, priorSeam, priorBans) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, Globals.BannedIPs);
            Globals.ValidatorAddress = me.Address;
            Globals.BannedIPs = new System.Collections.Concurrent.ConcurrentDictionary<string, Peers>();
            var burn = NewBurn();
            var reads = 0;
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) =>
            {
                System.Threading.Interlocked.Increment(ref reads);
                return hash == burn ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "")
                    : (false, null, BaseBridgeService.NotYetOnBase + ": no receipt");
            };
            BurnAttestations.ResetReadsForTests();
            BurnAttestations.Claim ClaimOf(string b) => new() { BurnHash = b, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
            async Task<JObject> Ask(object body)
            {
                var result = await new ValidatorController().SignBurnAttestation(System.Text.Json.JsonDocument.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(body)).RootElement);
                var text = (string?)((result.Result as Microsoft.AspNetCore.Mvc.ObjectResult)?.Value) ?? result.Value ?? "";
                return JObject.Parse(text);
            }
            object Signed(V asker, BurnAttestations.Claim c, long time, V? signer = null, string? forSeat = null) => new
            {
                Claim = c, Epoch = 1L, Asker = asker.Address, Time = time,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(BurnAttestations.AskMessage(c, 1, time, asker.Address, forSeat ?? me.Address), (signer ?? asker).Key, (signer ?? asker).Pub),
            };
            try
            {
                var now = TimeUtil.GetTime();
                var claim = ClaimOf(burn);
                Assert.Contains("names its asker", (string?)(await Ask(new { Claim = claim, Epoch = 1L }))["Message"]);
                Assert.Contains("only a seat or a caster", (string?)(await Ask(Signed(Unfunded, claim, now)))["Message"]);
                Assert.Contains("not signed by its asker", (string?)(await Ask(Signed(Signers[1], claim, now, signer: Signers[2])))["Message"]);
                Assert.Contains("from this node's clock", (string?)(await Ask(Signed(Signers[1], claim, now - BurnAttestations.AskWindowSeconds - 5)))["Message"]);
                Assert.Equal(0, reads);                                          // none of those cost a read
                Assert.Empty(Globals.BannedIPs);

                Assert.Contains("for this seat", (string?)(await Ask(Signed(Signers[1], claim, now, forSeat: Signers[2].Address)))["Message"]);   // sent on by another seat

                var request = Signed(Signers[1], claim, now);
                var answer = await Ask(request);
                Assert.True((bool?)answer["Success"], (string?)answer["Message"]);
                Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(me.Address, BurnAttestations.Message(claim, 1), (string)answer["Signature"]!));
                Assert.Contains("answered already", (string?)(await Ask(request))["Message"]);   // a copy sent again

                // Copies of one request for a burn nobody made, sent together: one read, the asker's share otherwise untouched.
                BurnAttestations.ResetReadsForTests();
                reads = 0;
                var copied = Signed(Signers[1], ClaimOf(NewBurn()), now);
                var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Ask(copied)));
                Assert.Equal(1, reads);
                Assert.Equal(9, answers.Count(a => ((string?)a["Message"] ?? "").Contains("answered already")));

                // An asker's requests are bounded whatever they ask for: past its rate it is refused at once, with no read,
                // and what is kept for it stays bounded; another asker is still answered.
                BurnAttestations.ResetReadsForTests();
                reads = 0;
                for (var i = 0; i < BurnAttestations.RequestsPerAskerPerMinute; i++) await Ask(Signed(Signers[1], ClaimOf(NewBurn()), now));
                Assert.Contains("its requests of this seat", (string?)(await Ask(Signed(Signers[1], ClaimOf(NewBurn()), now)))["Message"]);
                Assert.Equal(BurnAttestations.ReadsPerAskerPerMinute, reads);
                Assert.True((bool?)(await Ask(Signed(Signers[2], claim, now)))["Success"]);

                // One asker's requests for burns nobody made: its share of reads, then nothing more for it this minute.
                BurnAttestations.ResetReadsForTests();                           // a new minute
                reads = 0;
                for (var i = 0; i < BurnAttestations.ReadsPerAskerPerMinute; i++) await Ask(Signed(Signers[1], ClaimOf(NewBurn()), now));
                Assert.Equal(BurnAttestations.ReadsPerAskerPerMinute, reads);
                Assert.Contains("this asker's requests", (string?)(await Ask(Signed(Signers[1], ClaimOf(NewBurn()), now)))["Message"]);
                Assert.Equal(BurnAttestations.ReadsPerAskerPerMinute, reads);
                // Another asker's burn is still read.
                var another = NewBurn();
                await Ask(Signed(Signers[2], ClaimOf(another), now));
                Assert.Equal(BurnAttestations.ReadsPerAskerPerMinute + 1, reads);
            }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, Globals.BannedIPs) = (priorAddress, priorSeam, priorBans);
                BurnAttestations.ResetReadsForTests();
            }
        }

        /// <summary>
        /// A caster's ask reaches another seat's route as it is sent: over HTTP, through the validator API's host and its
        /// binder, and the seat's signature comes back to the asker. The route took a Newtonsoft object, which the host's
        /// binder cannot build: every ask was answered 400 before it ran, and no seat but the asker itself ever signed.
        /// </summary>
        [Fact]
        public async Task AnAsk_ReachesAnotherSeat_ThroughTheValidatorApiHost_AndItsSignatureComesBack()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var (seat, asker) = (Signers[0], Signers[1]);
            AccountData.GetAccounts().InsertSafe(new Account { Address = seat.Address, PublicKey = seat.Pub, PrivateKey = seat.Key.secret.ToString("x"), IsValidating = true });
            AccountData.GetAccounts().InsertSafe(new Account { Address = asker.Address, PublicKey = asker.Pub, PrivateKey = asker.Key.secret.ToString("x") });
            var (priorAddress, priorSeam, priorHandler) = (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, NodeHttp.PeerHandlerForTests);
            Globals.NetworkValidators.TryGetValue(seat.Address, out var priorKnown);
            var burn = NewBurn();
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "")
                : (false, null, "no such burn");
            using var server = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            try
            {
                Globals.ValidatorAddress = asker.Address;
                Globals.NetworkValidators[seat.Address] = new NetworkValidator { Address = seat.Address, IPAddress = "203.0.113.20" };
                NodeHttp.PeerHandlerForTests = new AsNode(seat.Address, server.CreateHandler());
                var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };

                var (signed, refusal) = await BurnAttestationsAskSeatAsReleased(seat.Address, claim, 1);
                Assert.True(signed != null, refusal);
                Assert.Equal(seat.Address, signed!.Signer);
                Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(seat.Address, BurnAttestations.Message(claim, 1), signed.Signature));

                // A seat that does not sign: the asker has its reason, as the seat gave it.
                var unseen = new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
                var (none, why) = await BurnAttestationsAskSeatAsReleased(seat.Address, unseen, 1);
                Assert.Null(none);
                Assert.Equal("the seat refused: this seat's read of Base does not show the burn: no such burn", why);
            }
            finally
            {
                (Globals.ValidatorAddress, BaseBridgeService.BurnEventsForTests, NodeHttp.PeerHandlerForTests) = (priorAddress, priorSeam, priorHandler);
                if (priorKnown != null) Globals.NetworkValidators[seat.Address] = priorKnown; else Globals.NetworkValidators.TryRemove(seat.Address, out _);
                BurnAttestations.ResetReadsForTests();
            }
        }

        /// <summary>Requests that answer as the node whose address <paramref name="address"/> is: this process is the asker and the seat in turn.</summary>
        private sealed class AsNode : System.Net.Http.DelegatingHandler
        {
            private readonly string _address;
            public AsNode(string address, System.Net.Http.HttpMessageHandler inner) : base(inner) => _address = address;
            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancel)
            {
                var asker = Globals.ValidatorAddress;
                Globals.ValidatorAddress = _address;
                try { return await base.SendAsync(request, cancel); }
                finally { Globals.ValidatorAddress = asker; }
            }
        }

        /// <summary>
        /// The committee asks every seat, keeps the signatures that check, and has an attestation once two thirds sign. Short of
        /// that, the wait says how many signed and why each other seat gave none.
        /// </summary>
        [Fact]
        public async Task TheCommittee_CollectsTheSeatsSignatures_IntoAnAttestationTheChainTakes()
        {
            await Start();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip);
            var burn = NewBurn();
            var claim = new BurnAttestations.Claim { BurnHash = burn, BurnType = BurnAttestations.PoolExit, AmountSats = 300_000, Destination = Minter.Address, Burner = SeatBurner };
            BurnAttestations.AskSeat = (seat, c, epoch) =>
            {
                var v = Signers.FirstOrDefault(s => s.Address == seat);
                if (v == null || v == Signers[3]) return Task.FromResult<(BurnAttestations.SeatSignature?, string?)>((null, "no answer within 10 s"));   // one seat does not answer
                if (v == Signers[2]) return Task.FromResult<(BurnAttestations.SeatSignature?, string?)>((SeatSigns(Signers[0], c, epoch), null)); // one answers with another's
                return Task.FromResult<(BurnAttestations.SeatSignature?, string?)>((SeatSigns(v, c, epoch), null));
            };
            var (none, tally) = await BurnAttestations.CollectAsync(claim);                  // two good of four: not enough
            Assert.Null(none);
            Assert.Equal("2 of the 3 signatures needed; 1x a signature not over this burn; 1x no answer within 10 s", tally);
            Assert.Equal("too few seats have attested the burn yet (2 of the 3 signatures needed; 1x a signature not over this burn; 1x no answer within 10 s)",
                await BurnAttestations.EnsureAttestedAsync(claim));
            BurnAttestations.AskSeat = (seat, c, epoch) => Task.FromResult<(BurnAttestations.SeatSignature?, string?)>((SeatSigns(Signers.First(s => s.Address == seat), c, epoch), null));
            var (data, _) = await BurnAttestations.CollectAsync(claim);
            Assert.NotNull(data);
            var tx = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, data!);
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
        }
    }
}
