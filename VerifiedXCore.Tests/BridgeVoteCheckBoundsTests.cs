using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A bridge transaction's vote list costs a bounded number of signature checks: none for a caster already counted,
    /// none once enough are counted, and at admission a list in which a caster has more than one vote to check is
    /// refused. In a block the same lists count exactly as before. An unlock naming no lock is refused before its votes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeVoteCheckBoundsTests : IDisposable
    {
        private const string Burn = "0x1111111111111111111111111111111111111111111111111111111111111111";
        private const string Destination = "xDestinationAddressForTheUnlock000";
        private const long Sats = 100_000;
        private const long Height = 5001;
        /// <summary>With this network's own seed casters they form the committee; these are a majority of it.</summary>
        private const int Casters = 5;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorIsTestNet;
        private readonly Block _priorLastBlock;
        private readonly long _priorBindingHeight;
        private readonly long _priorOncePerCasterHeight;
        private readonly List<(PrivateKey Key, string Pub, string Address)> _casters = new();

        public BridgeVoteCheckBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"bridge_vote_bounds_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorIsTestNet = Globals.IsTestNet;
            Globals.IsTestNet = false; // the keys made here have mainnet addresses, and the fallback committee is this network's
            _priorLastBlock = Globals.LastBlock;
            _priorBindingHeight = Globals.BridgeBurnBindingHeight;
            _priorOncePerCasterHeight = Globals.BridgeVoteOncePerCasterHeight;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Height - 1 };
            for (var i = 0; i < Casters; i++)
            {
                (PrivateKey Key, string Pub, string Address) caster = NewKey();
                _casters.Add(caster);
                Globals.BootstrapCasterAddresses.Add(caster.Address);
            }
        }

        public void Dispose()
        {
            foreach (var caster in _casters) Globals.BootstrapCasterAddresses.Remove(caster.Address);
            try { DbContext.CloseDB(); } catch { }
            Globals.BridgeBurnBindingHeight = _priorBindingHeight;
            Globals.BridgeVoteOncePerCasterHeight = _priorOncePerCasterHeight;
            Globals.LastBlock = _priorLastBlock;
            Globals.IsTestNet = _priorIsTestNet;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey, string, string) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private CasterConsensusVote BoundVote(int caster, bool valid = true)
        {
            var timestamp = TimeUtil.GetTime();
            var message = BridgeCasterConsensus.BuildBoundVoteMessage(Burn, "POOL_EXIT", valid ? Sats : Sats + 1, Destination, timestamp);
            return new CasterConsensusVote { CasterAddress = _casters[caster].Address, BaseBurnTxHash = Burn, BurnType = "POOL_EXIT", Timestamp = timestamp,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, _casters[caster].Key, _casters[caster].Pub) };
        }

        private CasterConsensusVote LegacyVote(int caster, bool valid = true)
        {
            var timestamp = TimeUtil.GetTime();
            var message = BridgeCasterConsensus.BuildVoteMessage(valid ? Burn : Burn + "0", "EXIT", timestamp);
            return new CasterConsensusVote { CasterAddress = _casters[caster].Address, BaseBurnTxHash = Burn, BurnType = "EXIT", Timestamp = timestamp,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, _casters[caster].Key, _casters[caster].Pub) };
        }

        private (bool Ok, string Reason) Bound(List<CasterConsensusVote> votes, bool admission) =>
            BridgeCasterConsensus.VerifyBoundVotes(votes, Burn, "POOL_EXIT", Sats, Destination, Height, eachCasterOnce: admission);

        private (bool Ok, string Reason) Legacy(List<CasterConsensusVote> votes, bool admission) =>
            BridgeCasterConsensus.TryVerifyVotesFromCommittee(votes, Burn, "EXIT", Height, eachCasterOnce: admission);

        [Fact]
        public void TheCastersMadeHere_AreAMajorityOfTheCommittee()
        {
            var committee = BridgeCasterConsensus.GetCommitteeForHeight(Height);
            Assert.All(_casters, c => Assert.Contains(c.Address, committee));
            Assert.True(BridgeCasterConsensus.RequiredVotesFor(committee) <= Casters);
        }

        /// <summary>
        /// From the burn height a caster slashed by a block below the one judged counts for nothing on the bridge: its vote is
        /// not counted while the votes required stay the whole committee's, it submits no bridge transaction, and it is not of
        /// the committee an exit elects, verifies or leads. In the block that slashed it, and below the gate, it counts as before.
        /// </summary>
        [Fact]
        public void ASlashedCaster_CountsForNothingOnTheBridge_AndTheRequiredVotesStay()
        {
            var priorBurn = Globals.SlashBurnHeight;
            try
            {
                var committee = BridgeCasterConsensus.GetCommitteeForHeight(Height);
                var required = BridgeCasterConsensus.RequiredVotesFor(committee);
                var slashed = _casters[0].Address;
                BondTheCommittee(committee);
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = slashed, BondedAtHeight = 1, SlashedAtHeight = Height - 1 });
                var bound = Enumerable.Range(0, required).Select(i => BoundVote(i)).ToList();
                var legacy = Enumerable.Range(0, required).Select(i => LegacyVote(i)).ToList();

                Globals.SlashBurnHeight = long.MaxValue;
                Assert.True(Bound(bound, admission: false).Ok);
                Assert.True(Legacy(legacy, admission: false).Ok);
                Assert.True(BridgeTxRules.CheckSubmitter(slashed, BridgeCasterConsensus.CountingCommitteeForHeight(Height)).Ok);

                Globals.SlashBurnHeight = Height - 10;
                Assert.Contains($"{required - 1}/{required}", Bound(bound, admission: false).Reason);
                Assert.Contains($"{required - 1}/{required}", Legacy(legacy, admission: false).Reason);
                Assert.True(BridgeCasterConsensus.VerifyBoundVotes(bound, Burn, "POOL_EXIT", Sats, Destination, Height - 1).Ok);   // the block that slashed it
                var counting = BridgeCasterConsensus.CountingCommitteeForHeight(Height);
                Assert.DoesNotContain(slashed, counting);
                Assert.Equal(committee.Count - 1, counting.Count);
                Assert.Equal((false, BridgeTxRules.SubmitterNotInCommitteeReason), BridgeTxRules.CheckSubmitter(slashed, counting));
                Assert.True(BridgeTxRules.CheckSubmitter(_casters[1].Address, counting).Ok);
                Assert.DoesNotContain(slashed, BurnExitConsensusService.ExitCommittee());                  // the next block's: Height
                Assert.Equal(required, BurnExitConsensusService.RequiredCasterSignatures);

                // With one more honest vote the required count is met without it.
                if (required < Casters)
                    Assert.True(Bound(Enumerable.Range(0, required + 1).Select(i => BoundVote(i)).ToList(), admission: false).Ok);
            }
            finally { Globals.SlashBurnHeight = priorBurn; }
        }

        /// <summary>From the burn height every member of the committee holds a bond (as the gate requires), here from block 1.</summary>
        private static void BondTheCommittee(IEnumerable<string> committee)
        {
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            foreach (var member in committee) bonds.Upsert(new ValidatorBondRow { Address = member, BondedAtHeight = 1 });
        }

        /// <summary>
        /// From the burn height a caster whose bond's exit was recorded below the block judged, or that held no bond as of its
        /// parent, counts for nothing on the bridge, as a slashed one does: its vote is not counted while the votes required
        /// stay the whole committee's, it submits nothing and it is not of the exit committee. In the block that recorded the
        /// exit, and below the gate, it counts as before.
        /// </summary>
        [Theory]
        [InlineData("exited")]
        [InlineData("no bond row")]
        [InlineData("released")]
        public void AnExitedOrUnbondedCaster_CountsForNothingOnTheBridge_AndTheRequiredVotesStay(string how)
        {
            var priorBurn = Globals.SlashBurnHeight;
            try
            {
                var committee = BridgeCasterConsensus.GetCommitteeForHeight(Height);
                var required = BridgeCasterConsensus.RequiredVotesFor(committee);
                var departed = _casters[0].Address;
                BondTheCommittee(committee);
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                switch (how)
                {
                    case "exited": bonds.Upsert(new ValidatorBondRow { Address = departed, BondedAtHeight = 1, ExitHeight = Height - 1 }); break;
                    case "no bond row": bonds.Delete(departed); break;
                    default: bonds.Upsert(new ValidatorBondRow { Address = departed, BondedAtHeight = 1, Released = true }); break;
                }
                var bound = Enumerable.Range(0, required).Select(i => BoundVote(i)).ToList();
                var legacy = Enumerable.Range(0, required).Select(i => LegacyVote(i)).ToList();

                Globals.SlashBurnHeight = long.MaxValue;
                Assert.True(Bound(bound, admission: false).Ok);
                Assert.True(Legacy(legacy, admission: false).Ok);
                Assert.Contains(departed, BridgeCasterConsensus.CountingCommitteeForHeight(Height));

                Globals.SlashBurnHeight = Height - 10;
                Assert.Contains($"{required - 1}/{required}", Bound(bound, admission: false).Reason);
                Assert.Contains($"{required - 1}/{required}", Legacy(legacy, admission: false).Reason);
                if (how == "exited")
                    Assert.True(BridgeCasterConsensus.VerifyBoundVotes(bound, Burn, "POOL_EXIT", Sats, Destination, Height - 1).Ok);   // the block that recorded the exit
                var counting = BridgeCasterConsensus.CountingCommitteeForHeight(Height);
                Assert.DoesNotContain(departed, counting);
                Assert.Equal(committee.Count - 1, counting.Count);
                Assert.Equal((false, BridgeTxRules.SubmitterNotInCommitteeReason), BridgeTxRules.CheckSubmitter(departed, counting));
                Assert.DoesNotContain(departed, BurnExitConsensusService.ExitCommittee());
                Assert.False(VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.IsCommitteeCaster(departed));
                Assert.True(VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.IsCommitteeCaster(_casters[1].Address));
                Assert.Equal(required, BurnExitConsensusService.RequiredCasterSignatures);
                if (required < Casters)
                    Assert.True(Bound(Enumerable.Range(0, required + 1).Select(i => BoundVote(i)).ToList(), admission: false).Ok);
            }
            finally { Globals.SlashBurnHeight = priorBurn; }
        }

        [Fact]
        public void OneVoteACaster_IsAcceptedAtAdmissionAndInABlock()
        {
            var bound = Enumerable.Range(0, Casters).Select(i => BoundVote(i)).ToList();
            var legacy = Enumerable.Range(0, Casters).Select(i => LegacyVote(i)).ToList();

            Assert.True(Bound(bound, admission: true).Ok);
            Assert.True(Bound(bound, admission: false).Ok);
            Assert.True(Legacy(legacy, admission: true).Ok);
            Assert.True(Legacy(legacy, admission: false).Ok);
        }

        [Fact]
        public void ACasterWithSeveralVotesToCheck_IsRefusedAtAdmission_AndCountedAsBeforeInABlock()
        {
            // Votes of one caster that do not verify, then the list's real votes.
            var bound = Enumerable.Repeat(0, 20).Select(_ => BoundVote(0, valid: false)).Concat(Enumerable.Range(0, Casters).Select(i => BoundVote(i))).ToList();
            var legacy = Enumerable.Repeat(0, 20).Select(_ => LegacyVote(0, valid: false)).Concat(Enumerable.Range(0, Casters).Select(i => LegacyVote(i))).ToList();

            Assert.Equal((false, BridgeCasterConsensus.VoteListedTwiceReason), Bound(bound, admission: true));
            Assert.Equal((false, BridgeCasterConsensus.VoteListedTwiceReason), Legacy(legacy, admission: true));
            Assert.True(Bound(bound, admission: false).Ok);
            Assert.True(Legacy(legacy, admission: false).Ok);
        }

        [Fact]
        public void VotesThatDoNotVerify_NeverMakeAMajority_InEitherMode()
        {
            var bound = Enumerable.Range(0, Casters).Select(i => BoundVote(i, valid: false)).ToList();
            var legacy = Enumerable.Range(0, Casters).Select(i => LegacyVote(i, valid: false)).ToList();

            Assert.False(Bound(bound, admission: true).Ok);
            Assert.False(Bound(bound, admission: false).Ok);
            Assert.False(Legacy(legacy, admission: true).Ok);
            Assert.False(Legacy(legacy, admission: false).Ok);
        }

        [Fact]
        public void AtAdmission_RepeatsAfterTheListIsDecided_AreNotRead()
        {
            // Every caster's vote, then repeats: the list is decided before the repeats are reached, so at admission
            // they are not met as a second vote to check.
            var bound = Enumerable.Range(0, Casters).Select(i => BoundVote(i)).Concat(Enumerable.Repeat(0, 50).Select(_ => BoundVote(0, valid: false))).ToList();

            Assert.True(Bound(bound, admission: true).Ok);
            Assert.True(Bound(bound, admission: false).Ok);
        }

        /// <summary>An unlock of a lock the sender holds, carrying the given votes.</summary>
        private Transaction UnlockOfAHeldLock(List<CasterConsensusVote> votes)
        {
            Globals.BridgeBurnBindingHeight = 1;
            (PrivateKey Key, string Pub, string Address) sender = NewKey();
            const string vault = "0123456789abcdef0123456789abcdef:1790600000";
            var lockId = "lock-" + Guid.NewGuid().ToString("N");
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 10M, Nonce = 0 });
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = lockId, SmartContractUID = vault, OwnerAddress = sender.Address,
                Amount = 0.001M, AmountSats = 100_000, EvmDestination = "0x00000000000000000000000000000000000000aa" });
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_UNLOCK,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCBridgeUnlock()", ContractUID = vault, LockId = lockId,
                    Amount = 0.001M, AmountSats = 100_000L, ExitBurnTxHash = Burn, CasterConsensusVotes = votes }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        [Fact]
        public async Task AListWithACasterTwice_IsRefusedByVerifyTxAtAdmission_AndAcceptedInABlockAsBefore()
        {
            var votes = Enumerable.Repeat(0, 3).Select(_ => LegacyVote(0, valid: false)).Concat(Enumerable.Range(0, Casters).Select(i => LegacyVote(i))).ToList();
            var tx = UnlockOfAHeldLock(votes);

            var (admitted, admissionReason) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(admitted);
            Assert.Contains(BridgeCasterConsensus.VoteListedTwiceReason, admissionReason);

            var (inBlock, blockReason) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, Height);
            Assert.True(inBlock, blockReason);
        }

        [Fact]
        public async Task InABlock_AListWithACasterTwice_IsAcceptedBelowTheHeight_AndRefusedFromIt()
        {
            Globals.BridgeVoteOncePerCasterHeight = Height + 10;
            var votes = Enumerable.Repeat(0, 3).Select(_ => LegacyVote(0, valid: false)).Concat(Enumerable.Range(0, Casters).Select(i => LegacyVote(i))).ToList();
            var tx = UnlockOfAHeldLock(votes);

            var below = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, Height + 9);
            Assert.True(below.Item1, below.Item2);

            foreach (var height in new[] { Height + 10, Height + 500 })
            {
                var (ok, reason) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);
                Assert.False(ok);
                Assert.Contains(BridgeCasterConsensus.VoteListedTwiceReason, reason);
            }
        }

        [Fact]
        public async Task InABlock_OneVoteACaster_IsAcceptedOnBothSidesOfTheHeight()
        {
            Globals.BridgeVoteOncePerCasterHeight = Height + 10;
            var tx = UnlockOfAHeldLock(Enumerable.Range(0, Casters).Select(i => LegacyVote(i)).ToList());

            foreach (var height in new[] { Height + 9, Height + 10 })
            {
                var (ok, reason) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);
                Assert.True(ok, reason);
            }
        }

        private static long ChecksDuring(Action act)
        {
            var before = Interlocked.Read(ref BridgeCasterConsensus.VoteSignatureChecksForTests);
            act();
            return Interlocked.Read(ref BridgeCasterConsensus.VoteSignatureChecksForTests) - before;
        }

        [Fact]
        public void NoSignatureIsChecked_ForACasterAlreadyCounted_OrOnceEnoughAreCounted()
        {
            var required = BridgeCasterConsensus.RequiredVotesFor(BridgeCasterConsensus.GetCommitteeForHeight(Height));

            // Each caster's vote five times over: one check a caster, and none after the list is decided.
            var boundRepeats = Enumerable.Range(0, Casters).SelectMany(i => Enumerable.Repeat(i, 5).Select(c => BoundVote(c))).ToList();
            var legacyRepeats = Enumerable.Range(0, Casters).SelectMany(i => Enumerable.Repeat(i, 5).Select(c => LegacyVote(c))).ToList();
            Assert.Equal(required, ChecksDuring(() => Assert.True(Bound(boundRepeats, admission: false).Ok)));
            Assert.Equal(required, ChecksDuring(() => Assert.True(Legacy(legacyRepeats, admission: false).Ok)));

            // Every caster once, then fifty more entries: the fifty are never checked.
            var boundTail = Enumerable.Range(0, Casters).Select(i => BoundVote(i)).Concat(Enumerable.Repeat(0, 50).Select(_ => BoundVote(0, valid: false))).ToList();
            var legacyTail = Enumerable.Range(0, Casters).Select(i => LegacyVote(i)).Concat(Enumerable.Repeat(0, 50).Select(_ => LegacyVote(0, valid: false))).ToList();
            Assert.Equal(required, ChecksDuring(() => Assert.True(Bound(boundTail, admission: false).Ok)));
            Assert.Equal(required, ChecksDuring(() => Assert.True(Legacy(legacyTail, admission: false).Ok)));

            // Where each caster is taken once, a list of repeats that do not verify costs one check.
            var boundFailing = Enumerable.Repeat(0, 50).Select(_ => BoundVote(0, valid: false)).ToList();
            var legacyFailing = Enumerable.Repeat(0, 50).Select(_ => LegacyVote(0, valid: false)).ToList();
            Assert.Equal(1, ChecksDuring(() => Assert.False(Bound(boundFailing, admission: true).Ok)));
            Assert.Equal(1, ChecksDuring(() => Assert.False(Legacy(legacyFailing, admission: true).Ok)));
        }

        [Fact]
        public async Task ALegacyUnlock_UsesALateReceiptOnce_ButTheBlockStillAsksBase()
        {
            var tx = UnlockOfAHeldLock(Enumerable.Range(0, Casters).Select(i => LegacyVote(i)).ToList());
            Globals.BridgeBurnBindingHeight = Height + 1;
            var contract = (BaseBridgeService.ContractAddress, Globals.VBTCbContractAddress);
            var prior = (BaseBridgeService.BaseRpcUrl, BaseBridgeService.BaseRpcUrl2, BaseBridgeService.BaseRpcUrl3);
            using var provider = new FakeBaseRpc();
            using var release = new ManualResetEventSlim();
            var reads = 0;
            try
            {
                (BaseBridgeService.BaseRpcUrl, BaseBridgeService.BaseRpcUrl2, BaseBridgeService.BaseRpcUrl3) = (provider.Url, "", "");
                BaseBridgeService.ContractAddress = "0x" + new string('a', 40);
                Assert.True(BaseBridgeService.IsBridgeConfigured);
                provider.On = (method, args) =>
                {
                    if (method != "eth_getTransactionReceipt") return null;
                    if (Interlocked.Increment(ref reads) == 1 && !release.Wait(TimeSpan.FromSeconds(10))) return null;
                    return FakeBaseRpc.Receipt(args[0]!.ToString(), true);
                };
                tx.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(tx);
                Assert.DoesNotContain(await TransactionData.ProcessTxPool(), x => x.Hash == tx.Hash);
                Assert.True(TransactionData.GetPool().Exists(x => x.Hash == tx.Hash));
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) == 1, TimeSpan.FromSeconds(3)));
                release.Set();

                // A block asks for its own receipt even when a proposal's request is outstanding or done.
                var (ok, reason) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, Height);
                Assert.True(ok, reason);
                Assert.Equal(2, Volatile.Read(ref reads));

                // The first response can finish on either side of the block check.
                var timeout = System.Diagnostics.Stopwatch.StartNew();
                while (!(await TransactionData.ProcessTxPool()).Any(x => x.Hash == tx.Hash))
                {
                    Assert.True(timeout.Elapsed < TimeSpan.FromSeconds(5), "the next proposal did not take the unlock");
                    await Task.Delay(10);
                }
                Assert.Equal(2, Volatile.Read(ref reads));
                Assert.Null(await ProposalReceipts.Legacy(new ProposalReceipts(0), Burn));
            }
            finally
            {
                release.Set();
                (BaseBridgeService.ContractAddress, Globals.VBTCbContractAddress) = contract;
                (BaseBridgeService.BaseRpcUrl, BaseBridgeService.BaseRpcUrl2, BaseBridgeService.BaseRpcUrl3) = prior;
            }
        }

        [Fact]
        public async Task AFinalReceiptForASingleUnlock_ThatFinishesAfterTheProposal_IsUsedByTheNextOne()
        {
            var tx = UnlockOfAHeldLock(Enumerable.Range(0, Casters).Select(i => LegacyVote(i)).ToList());
            var prior = (BaseBridgeService.ContractAddress, BaseBridgeService.ContractReceiptForTests);
            var reads = 0;
            try
            {
                BaseBridgeService.ContractAddress = "0x" + new string('a', 40);
                BaseBridgeService.ContractReceiptForTests = async _ =>
                {
                    Interlocked.Increment(ref reads);
                    await Task.Delay(700);
                    return (true, "");
                };
                tx.TransactionRating = TransactionRating.A;
                TransactionData.GetPool().InsertSafe(tx);
                Assert.DoesNotContain(await TransactionData.ProcessTxPool(), x => x.Hash == tx.Hash);
                Assert.True(TransactionData.GetPool().Exists(x => x.Hash == tx.Hash));
                Assert.Equal(1, reads);
                await Task.Delay(500);
                Assert.Contains(await TransactionData.ProcessTxPool(), x => x.Hash == tx.Hash);
                Assert.Equal(1, reads);
            }
            finally { (BaseBridgeService.ContractAddress, BaseBridgeService.ContractReceiptForTests) = prior; }
        }

        [Fact]
        public async Task AnUnlockWithOneVoteACaster_IsAcceptedAtAdmission()
        {
            var tx = UnlockOfAHeldLock(Enumerable.Range(0, Casters).Select(i => LegacyVote(i)).ToList());

            var (ok, reason) = await TransactionValidatorService.VerifyTX(tx);

            Assert.True(ok, reason);
        }

        [Fact]
        public async Task AnUnlockNamingNoLock_IsRefusedForTheLock_NotForItsVotes()
        {
            Globals.BridgeBurnBindingHeight = 1;
            (PrivateKey Key, string Pub, string Address) sender = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender.Address, Balance = 10M, Nonce = 0 });
            var votes = Enumerable.Repeat(0, 40).Select(_ => LegacyVote(0, valid: false)).ToList();
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_BRIDGE_UNLOCK,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCBridgeUnlock()", ContractUID = "0123456789abcdef0123456789abcdef:1790600000", LockId = "no-such-lock",
                    Amount = 0.001M, AmountSats = 100_000L, ExitBurnTxHash = Burn, CasterConsensusVotes = votes }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);

            var (ok, reason) = await TransactionValidatorService.VerifyTX(tx);

            Assert.False(ok);
            Assert.Contains("Unknown bridge LockId", reason);
        }
    }
}
