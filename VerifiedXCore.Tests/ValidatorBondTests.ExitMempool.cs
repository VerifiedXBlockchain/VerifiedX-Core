using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator exit is free. The mempool holds one exit per validator, takes none larger than an honest one needs,
    /// and a fee-paying transaction displaces free exits, whatever their rating, when the pool is full. An exit and a
    /// registration or heartbeat of the same validator do not hold each other out, and an exit that can no longer be
    /// mined does not hold out the one that can. Driven through a peer's SendTxToMempool, as a relayed transaction
    /// arrives, and through the node's own SendValidatorExit.
    /// </summary>
    public partial class ValidatorBondTests
    {
        private static int _exitPeer;

        private static Task RelayFromAPeer(Transaction tx)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            var n = ++_exitPeer;
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse($"172.29.{n / 250}.{n % 250 + 1}"));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            return new P2PServer { Context = context.Object }.SendTxToMempool(tx);
        }

        /// <summary>An exit as ValidatorService.SendValidatorExit builds it; <paramref name="pad"/> adds a field no rule reads.</summary>
        private static Transaction ExitToRelay(V v, string? pad = null, long secondsAgo = 0)
        {
            var data = JObject.FromObject(new
            {
                ValidatorAddress = v.Address,
                ExitBlockHeight = Globals.LastBlock.Height,
                Signature = SignatureService.CreateSignature(v.Address, v.Key, v.Pub),
            });
            if (pad != null) data["Pad"] = pad;
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime() - secondsAgo,
                FromAddress = v.Address,
                ToAddress = v.Address.ToAddressNormalize(),
                Amount = 0M.ToNormalizeDecimal(),
                Fee = 0M.ToNormalizeDecimal(),
                Nonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce,
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT,
                Data = data.ToString(Formatting.None),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        private static Transaction[] PooledExitsOf(V v) => TransactionData.GetPool().FindAll()
            .Where(x => x.FromAddress == v.Address && x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT).ToArray();

        private static bool IsPooled(Transaction tx) => TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash) != null;

        [Fact]
        public async Task ManyExitVariantsFromOneValidator_LeaveOneInThePool()
        {
            await StartTheRule();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var v = _old[0];
            var variants = Enumerable.Range(0, 12).Select(i => ExitToRelay(v, pad: $"{i}", secondsAgo: i)).ToList();
            foreach (var exit in variants)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(exit);
                Assert.True(ok, why); // each is a valid exit on its own
                await RelayFromAPeer(exit);
            }

            var held = Assert.Single(PooledExitsOf(v));
            Assert.Equal(variants[0].Hash, held.Hash); // the first to arrive is kept

            // The one that waits, delivered again, is still there and still alone.
            await RelayFromAPeer(variants[0]);
            Assert.Single(PooledExitsOf(v));

            // Another validator's exit is still taken.
            var other = ExitToRelay(_old[1]);
            await RelayFromAPeer(other);
            Assert.True(IsPooled(other));
        }

        [Fact]
        public async Task AnExitPaddedPastTheCap_IsRefused_AnHonestOneIsTaken()
        {
            await StartTheRule();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var v = _old[0];
            // Valid by every block rule: the cap is the mempool's, not a block's.
            var padded = ExitToRelay(v, pad: new string('1', 29_000));
            var (ok, why) = await TransactionValidatorService.VerifyTX(padded);
            Assert.True(ok, why);
            Assert.True(MempoolEvictionUtility.CalculateTransactionSize(padded) > MempoolEvictionUtility.MaxValidatorLifecycleBytes);
            await RelayFromAPeer(padded);
            Assert.False(IsPooled(padded));
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(padded, TransactionData.GetPool(), out var refusal));
            Assert.Contains("at most", refusal);

            var honest = ExitToRelay(v);
            var (honestOk, honestWhy) = await TransactionValidatorService.VerifyTX(honest);
            Assert.True(honestOk, honestWhy);
            Assert.InRange(MempoolEvictionUtility.CalculateTransactionSize(honest), 1, MempoolEvictionUtility.MaxValidatorLifecycleBytes / 2);
            await RelayFromAPeer(honest);
            Assert.True(IsPooled(honest));
        }

        [Fact]
        public async Task AnExitAndAHeartbeatOfOneValidator_DoNotHoldEachOtherOut()
        {
            await StartTheRule();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var pool = TransactionData.GetPool();

            // A heartbeat waits: the exit is taken beside it.
            var heartbeat = LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
            heartbeat.TransactionRating = TransactionRating.A;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(heartbeat, pool, out var why), why);
            var exit = ExitToRelay(_old[0]);
            await RelayFromAPeer(exit);
            Assert.True(IsPooled(exit));

            // An exit waits: the heartbeat is taken beside it, and a second heartbeat is refused as before.
            var exitFirst = ExitToRelay(_old[1]);
            await RelayFromAPeer(exitFirst);
            Assert.True(IsPooled(exitFirst));
            var after = LifecycleTx(_old[1], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
            after.TransactionRating = TransactionRating.A;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(after, pool, out why), why);
            var second = LifecycleTx(_old[1], TransactionType.VBTC_V2_VALIDATOR_REGISTER);
            second.TransactionRating = TransactionRating.A;
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(second, pool, out why));
            Assert.Contains("registration or heartbeat waiting", why);
        }

        [Fact]
        public async Task AWaitingExitWhoseNonceWasTaken_DoesNotHoldOutTheNextOne()
        {
            await StartTheRule();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var v = _old[0];
            var first = ExitToRelay(v);
            await RelayFromAPeer(first);
            Assert.True(IsPooled(first));

            // Another of the validator's transactions is mined with that nonce: the waiting exit can never be mined.
            var state = StateData.GetSpecificAccountStateTrei(v.Address)!;
            state.Nonce += 1;
            StateData.GetAccountStateTrei().UpdateSafe(state);

            var next = ExitToRelay(v);
            Assert.Equal(first.Nonce + 1, next.Nonce);
            var (ok, why) = await TransactionValidatorService.VerifyTX(next);
            Assert.True(ok, why);
            await RelayFromAPeer(next);
            Assert.True(IsPooled(next));
            Assert.False(IsPooled(first)); // the stale one is gone, not left beside it
        }

        [Theory]
        [InlineData(0.1, TransactionRating.A)]
        [InlineData(0.05, TransactionRating.B)]
        public async Task APoolFullOfFreeExits_TakesAFeePayingTransfer_ButNotAnotherFreeExit(double amount, TransactionRating rating)
        {
            await StartTheRule();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            foreach (var v in _old.Take(3))
                await RelayFromAPeer(ExitToRelay(v));
            var pool = TransactionData.GetPool();
            Assert.Equal(3, pool.Count());

            // Free exits from other validators, one of each, in every place of the pool: they are rated A and pay nothing.
            pool.InsertBulk(Enumerable.Range(3, Globals.MaxMempoolEntries - 3).Select(i => new Transaction
            {
                Hash = $"free-{i}", FromAddress = $"xFree{i}", ToAddress = $"xFree{i}", Amount = 0M, Fee = 0M, Timestamp = TimeUtil.GetTime(),
                TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, TransactionRating = TransactionRating.A, Signature = "x", Data = "{}",
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Assert.Equal(Globals.MaxMempoolEntries, pool.Count());

            // A free exit does not displace another.
            var late = ExitToRelay(_old[3]);
            await RelayFromAPeer(late);
            Assert.False(IsPooled(late));

            // A transfer paying its fee is taken, rated as the exits are or below them: free exits make room for it.
            var transfer = Send(_owner, _friend, (decimal)amount);
            Assert.Equal(rating, await TransactionRatingService.GetTransactionRating(transfer));
            await RelayFromAPeer(transfer);
            Assert.True(IsPooled(transfer), $"the fee-paying transfer rated {rating} was refused by a pool full of free exits");
            Assert.True(pool.Count() <= Globals.MaxMempoolEntries);
        }

        /// <summary>The node's own second exit, while its first waits, is not pooled, not sent and not reported as sent.</summary>
        [Fact]
        public async Task TheNodesOwnSecondExit_WhileTheFirstWaits_IsNotSent()
        {
            var priorAddress = Globals.ValidatorAddress;
            var priorSent = Globals.ValidatorExitSent;
            try
            {
                await StartTheRule();
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = v.Address;
                Globals.ValidatorExitSent = false;

                var (sent, hash) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.True(sent, hash);
                await Task.Delay(1100); // a later second: the next exit is another transaction, not the same one again
                var (again, why) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.False(again);
                Assert.Contains("waiting to be mined", why);
                var held = Assert.Single(PooledExitsOf(v));
                Assert.Equal(hash, held.Hash);
                Assert.True(Globals.ValidatorExitSent); // the first is still on its way
            }
            finally
            {
                Globals.ValidatorAddress = priorAddress;
                Globals.ValidatorExitSent = priorSent;
            }
        }

        /// <summary>
        /// A validator that sends its exit and is turned on again while that exit still waits announces itself once the exit is out of the way,
        /// in the same run: it stayed silent until the node was restarted, and lost its place. Nobody turning it on again, it stays quiet for
        /// good: an announcement after the exit would undo it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AValidatorTurnedOnAgainWhileItsExitWaits_AnnouncesItselfOnceTheExitIsGone(bool turnedOnAgain)
        {
            var prior = (Globals.ValidatorAddress, Globals.ValidatorPublicKey, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit);
            try
            {
                await StartTheRule();
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = false });
                Validators.Validator.GetAll().InsertSafe(new Validators { Address = v.Address, UniqueName = "v", NodeIP = "SELF", IsActive = true });
                Globals.ValidatorAddress = v.Address;
                (Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit) = (false, true); // it validated until now

                var (sent, hash) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.True(sent, hash);
                Assert.True(ValidatorService.KeepsQuietAfterExit());
                if (turnedOnAgain)
                    Assert.Contains("Success! The requested account has been turned on", await new VerifiedXCore.Controllers.V1Controller().TurnOnValidator(v.Address));

                // The exit waits: an announcement beside it would take its nonce, and mined after it would undo it.
                Assert.True(ValidatorService.KeepsQuietAfterExit());
                var register = (Task)typeof(ValidatorService).GetMethod("SendVBTCV2RegistrationTx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null)!;
                Assert.Same(register, await Task.WhenAny(register, Task.Delay(TimeSpan.FromSeconds(5)))); // at once: nothing is sent
                Assert.Equal(hash, Assert.Single(TransactionData.GetPool().Find(x => x.FromAddress == v.Address)).Hash);

                TransactionData.GetPool().DeleteManySafe(x => x.Hash == hash); // mined
                Assert.Equal(!turnedOnAgain, ValidatorService.KeepsQuietAfterExit());
                Assert.Equal(!turnedOnAgain, Globals.ValidatorExitSent);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorPublicKey, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit) = prior;
            }
        }

        /// <summary>
        /// A node that restarts while its exit waits. Sending the exit switched validating off, before the peers were waited for, so such a node
        /// starts as no validator and announces none. One whose operator had turned validating on again starts as a validator: quiet while the
        /// exit waits, and no longer; it stayed silent until it was restarted once more.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANodeRestartedWhileItsExitWaits_AnnouncesItself_OnlyWhenItWasTurnedOnAgain(bool turnedOnAgain)
        {
            var prior = (Globals.ValidatorAddress, Globals.ValidatorPublicKey, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit, TransactionData.HearPeers);
            try
            {
                await StartTheRule();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Validators.Validator.GetAll().InsertSafe(new Validators { Address = v.Address, UniqueName = "v", NodeIP = "SELF", IsActive = true });
                Globals.ValidatorAddress = v.Address;
                var onWhilePeersWereAsked = true;
                TransactionData.HearPeers = _ =>
                {
                    onWhilePeersWereAsked = AccountData.GetSingleAccount(v.Address)!.IsValidating;
                    return Task.FromResult(new P2PClient.RelayAnswers(0, 0, 0));
                };
                var (sent, hash) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.True(sent, hash);
                Assert.False(onWhilePeersWereAsked);
                if (turnedOnAgain)
                    Assert.Contains("Success! The requested account has been turned on", await new VerifiedXCore.Controllers.V1Controller().TurnOnValidator(v.Address));

                (Globals.ValidatorAddress, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit) = ("", false, false); // as a start finds them
                StartupService.SetValidator();
                Assert.Equal(turnedOnAgain ? v.Address : "", Globals.ValidatorAddress);
                // StartupValidatorProcess does nothing without one. Named in config.txt it is set all the same, with validating off.
                Globals.ValidatorAddress = v.Address;

                CleanAtStart();
                Assert.Equal(hash, Assert.Single(PooledExitsOf(v)).Hash);
                Assert.True(ValidatorService.KeepsQuietAfterExit());
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == hash); // mined
                Assert.Equal(!turnedOnAgain, ValidatorService.KeepsQuietAfterExit());
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorPublicKey, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit, TransactionData.HearPeers) = prior;
            }
        }

        /// <summary>
        /// The operator's last act counts. Turned on while the stop still waits for the peers' answers, the validator stays on and announces
        /// itself once the exit is mined. Turned off once more while that exit waits, it stays off and quiet, though a second exit is not sent.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task AValidatorTurnedOnAndOffAroundItsExit_DoesAsItWasToldLast(bool byTurnOff, bool offOnceMore)
        {
            var prior = (Globals.ValidatorAddress, Globals.ValidatorPublicKey, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit, TransactionData.HearPeers);
            try
            {
                await StartTheRule();
                var v = _old[5];
                var api = new VerifiedXCore.Controllers.V1Controller();
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Validators.Validator.GetAll().InsertSafe(new Validators { Address = v.Address, UniqueName = "v", NodeIP = "SELF", IsActive = true });
                Globals.ValidatorAddress = v.Address;
                string? turnedOn = null;
                TransactionData.HearPeers = async _ =>
                {
                    turnedOn = await api.TurnOnValidator(v.Address);
                    return new P2PClient.RelayAnswers(0, 0, 0);
                };

                var answer = byTurnOff ? await api.TurnOffValidator("now") : await new VerifiedXCore.Bitcoin.Controllers.VBTCController().ExitValidator(v.Address);

                Assert.Contains("Success! The requested account has been turned on", turnedOn);
                var exit = Assert.Single(PooledExitsOf(v));
                Assert.Contains(exit.Hash, answer);
                Assert.DoesNotContain("has stopped validating", answer);
                Assert.True(ValidatorService.IsValidating(v.Address));
                Assert.NotNull(Validators.Validator.GetAll().FindOne(x => x.Address == v.Address)); // what it signs with
                if (offOnceMore)
                {
                    TransactionData.HearPeers = _ => Task.FromResult(new P2PClient.RelayAnswers(0, 0, 0));
                    await Task.Delay(1100); // a later second: another exit, not the same one again
                    Assert.Contains("was NOT sent", await api.TurnOffValidator("now"));
                    Assert.False(ValidatorService.IsValidating(v.Address));
                }

                Assert.True(ValidatorService.KeepsQuietAfterExit()); // while the exit waits
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == exit.Hash); // mined
                Assert.Equal(offOnceMore, ValidatorService.KeepsQuietAfterExit());
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorPublicKey, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit, TransactionData.HearPeers) = prior;
            }
        }

        /// <summary>An exit sent in this run, before the start-up clean-up that waits for the chain to be synced: the node stays quiet for good.</summary>
        [Fact]
        public async Task AnExitSentBeforeTheStartIsThrough_IsNotTakenForAStartAfterIt()
        {
            var prior = (Globals.ValidatorAddress, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit);
            try
            {
                await StartTheRule();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = v.Address;
                var (sent, hash) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.True(sent, hash);

                CleanAtStart();
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == hash); // mined
                Assert.True(ValidatorService.KeepsQuietAfterExit());
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit) = prior;
            }
        }

        private static void CleanAtStart() => typeof(ValidatorService).GetMethod("CleanStaleValidatorTxsFromMempool", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null);

        /// <summary>The route's answer says that the node stopped validating also when no peer took the exit yet.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task TheExitRoute_SaysTheNodeStopped_WhateverThePeersAnswer(int took)
        {
            var prior = (Globals.ValidatorAddress, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit, TransactionData.HearPeers);
            try
            {
                await StartTheRule();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = v.Address;
                TransactionData.HearPeers = _ => Task.FromResult(new P2PClient.RelayAnswers(took, 2 - took, 0));

                var result = await WalletSendPeerAnswerTests.ThroughTheApiFilter("VBTC", "ExitValidator",
                    async () => new Microsoft.AspNetCore.Mvc.ObjectResult(await new VerifiedXCore.Bitcoin.Controllers.VBTCController().ExitValidator(v.Address)));
                var answer = JObject.Parse((string)((Microsoft.AspNetCore.Mvc.ObjectResult)result).Value!);

                Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
                Assert.Contains("This node has stopped validating. The stake unlocks", (string)answer["Message"]!);
                Assert.Equal(took == 1, ((string)answer["Message"]!).StartsWith("Exit transaction sent."));
                Assert.Equal(Assert.Single(PooledExitsOf(v)).Hash, (string?)answer["ExitTxHash"]);
                Assert.False(AccountData.GetSingleAccount(v.Address)!.IsValidating);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit, TransactionData.HearPeers) = prior;
            }
        }
    }
}
