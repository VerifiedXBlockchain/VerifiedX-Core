using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.P2P;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using FeeCalcService = VerifiedXCore.Services.FeeCalcService;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The validator stake is bonded (owner decision, 13 October 2026). A registered validator's 5,000 VFX cannot be
    /// sent while it is registered and for 1,200 blocks after its exit is mined; and a validator counts for a vault's
    /// key ceremony, and among an epoch's Bitcoin report signers, only once that stake has been locked for two days,
    /// and only while it is still active.
    ///
    /// Before this the stake was looked at when a vault's key ceremony was judged and when an epoch's Bitcoin report
    /// signers were listed, and nothing kept it there: it was needed for one block and could leave in the next, while
    /// the key share or the place among the signers stayed.
    ///
    /// Transactions are judged as block validation judges them (VerifyTX at a block height) and applied with UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class ValidatorBondTests : IDisposable
    {
        private const long Rule = 200;
        private const long Grandfather = 180;
        private const long DkgRule = 50;
        private const decimal Stake = 5_000M;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorRule = Globals.ValidatorBondHeight;
        private readonly long _priorGrandfather = Globals.ValidatorBondGrandfatherHeight;
        private readonly long _priorDkgRule = Globals.VbtcV2DkgAttestationHeight;
        private readonly long _priorBurnRule = Globals.VaultBurnRuleHeight;
        private readonly long _priorRecord = Globals.BitcoinAttestationRecordHeight;

        private sealed record V(PrivateKey Key, string Pub, string Address);
        private readonly List<V> _old = Enumerable.Range(0, 10).Select(_ => NewKey()).ToList();   // validators from before the rule
        private readonly V _poor = NewKey();     // registered before the rule, no longer holding the stake
        private readonly V _owner = NewKey();
        private readonly V _friend = NewKey();
        private readonly string _groupKey;
        private readonly string _address;

        /// <summary>A peer takes what this node sends: what it relays is not what these tests check.</summary>
        private readonly PeersTakeEverySend _peers = new();

        public ValidatorBondTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"valbond_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorBondHeight = Rule;
            Globals.ValidatorBondGrandfatherHeight = Grandfather;   // the validators registered at blocks 150-160 were validators then
            Globals.VbtcV2DkgAttestationHeight = DkgRule;
            Globals.VaultBurnRuleHeight = long.MaxValue;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;
            Globals.LastBlock = new Block { Height = 198 };

            long h = 150;
            foreach (var v in _old.Append(_poor)) Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER, h++);
            foreach (var v in _old) Fund(v, Stake + 10M);
            Fund(_poor, 100M);
            Fund(_owner, 100M);
            Fund(_friend, 1M);

            var xOnly = new NBitcoin.Key().PubKey.ToBytes()[1..];
            _groupKey = Convert.ToHexString(xOnly).ToLowerInvariant();
            _address = FrostDkgAttestation.DeriveTaprootAddress(_groupKey, NBitcoin.Network.Main)!;
        }

        public void Dispose()
        {
            _peers.Dispose();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.ValidatorBondHeight = _priorRule;
            Globals.ValidatorBondGrandfatherHeight = _priorGrandfather;
            Globals.VbtcV2DkgAttestationHeight = _priorDkgRule;
            Globals.VaultBurnRuleHeight = _priorBurnRule;
            Globals.BitcoinAttestationRecordHeight = _priorRecord;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static V NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new V(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static long Tip => Globals.LastBlock.Height;

        private static void Fund(V who, decimal balance)
        {
            var accounts = StateData.GetAccountStateTrei();
            var existing = StateData.GetSpecificAccountStateTrei(who.Address);
            if (existing == null) accounts.InsertSafe(new AccountStateTrei { Key = who.Address, Balance = balance, Nonce = 0 });
            else { existing.Balance = balance; accounts.UpdateSafe(existing); }
        }

        private static decimal Balance(V who) => StateData.GetSpecificAccountStateTrei(who.Address)!.Balance;

        private static Transaction LifecycleTx(V v, TransactionType type)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0, TransactionType = type,
                Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "8.8.8.8", FrostPublicKey = v.Pub, IsS3C = false }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        /// <summary>A registration, heartbeat or exit as a block of the chain holds it (what the validator registry reads), without applying it.</summary>
        private static void Lifecycle(V v, TransactionType type, long height) =>
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = height, Hash = $"h{height}-{Guid.NewGuid():N}", Transactions = new List<Transaction> { LifecycleTx(v, type) } });

        private static Transaction Send(V from, V to, decimal amount)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = to.Address, Amount = amount, Fee = 0, Nonce = 0, TransactionType = TransactionType.TX,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        private static async Task<(bool Ok, string Why)> Verify(Transaction tx, long height)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);
            return (ok, why);
        }

        /// <summary>Mines a block: it joins the chain's blocks (the registry reads those) and is applied to state.</summary>
        private static async Task Apply(long height, params Transaction[] txs)
        {
            var block = new Block { Height = height, Hash = $"b{height}-{Guid.NewGuid():N}", StateRoot = "root" + height, Timestamp = TimeUtil.GetTime(), Transactions = txs.ToList() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        /// <summary>The rule starts at block 200 and the stakes are looked at in block 201.</summary>
        private static async Task StartTheRule()
        {
            await Apply(Rule);
            await Apply(Rule + 1);
        }

        /// <summary>Every validator given sends a heartbeat shortly before <paramref name="height"/> (they count as active for 1,000 blocks).</summary>
        private static void KeepActive(long height, IEnumerable<V> validators)
        {
            var h = height - 40;
            foreach (var v in validators) Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
        }

        // ── The lock ────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ValidatorsActiveWhenTheRuleStarts_AreBonded_AndCannotSendTheirStake()
        {
            var v = _old[0];
            // Before the rule: nothing is bonded, and a validator can send everything it has, stake included.
            await Apply(199);
            Assert.Null(ValidatorBond.Row(v.Address));
            Assert.True((await Verify(Send(v, _friend, 5_000M), 199)).Ok);
            Assert.Equal(0M, ValidatorBond.LockedAmount(v.Address, 199));

            await Apply(Rule);
            foreach (var each in _old.Append(_poor))
            {
                var row = ValidatorBond.Row(each.Address)!;
                Assert.Equal(Rule, row.BondedAtHeight);
                Assert.Equal(0, row.ExitHeight);
                Assert.Equal(Rule, row.LastModifiedHeight);              // stamped: snapshots and the rollback guard see it
            }
            Assert.Null(ValidatorBond.Row(_owner.Address));              // not a validator: no bond
            Assert.True(BtcAttestStore.ChangedAbove(Rule - 1));
            Assert.Equal(Stake, ValidatorBond.LockedAmount(v.Address, Rule + 1));

            // It holds 5,010. What is above the stake can be sent; the stake cannot, in a block or at admission.
            var (ok, why) = await Verify(Send(v, _friend, 5M), Rule + 1);
            Assert.True(ok, why);
            (ok, why) = await Verify(Send(v, _friend, 20M), Rule + 1);
            Assert.False(ok);
            Assert.Contains("is a registered validator", why);
            Assert.Contains("bonded and cannot be sent", why);
            var admitted = await TransactionValidatorService.VerifyTX(Send(v, _friend, 5_000.0M)); // spelled as a block carries it: admission judges the hash first
            Assert.False(admitted.Item1);
            Assert.Contains("bonded and cannot be sent", admitted.Item2);
            // Exactly what is above the stake: 10 VFX, and the fee comes out of that too.
            var nearlyAll = Send(v, _friend, 9.99M);
            Assert.True(nearlyAll.Fee > 0M && nearlyAll.Amount + nearlyAll.Fee < 10M);
            (ok, why) = await Verify(nearlyAll, Rule + 1);
            Assert.True(ok, why);
            Assert.False((await Verify(Send(v, _friend, 10M), Rule + 1)).Ok);   // 10 and its fee would dip into the stake

            // Two sends that each leave the stake alone, and together do not: refused as a block's transactions together.
            var state = new SameBlockDebitGuard.State { BlockHeight = Rule + 1 };
            Assert.True(SameBlockDebitGuard.TryRegister(Send(v, _friend, 6M), state).Ok);
            var (both, bothWhy) = SameBlockDebitGuard.TryRegister(Send(v, _owner, 6M), state);
            Assert.False(both);
            Assert.StartsWith(SameBlockDebitGuard.ReasonPrefix, bothWhy);

            // Somebody who is not a validator is not touched.
            Assert.True((await Verify(Send(_owner, _friend, 99M), Rule + 1)).Ok);
            // A validator that no longer held its stake when the rule started can send nothing; it can still exit.
            Assert.False((await Verify(Send(_poor, _friend, 1M), Rule + 1)).Ok);
            Assert.True(ValidatorBond.SpendRefusal(LifecycleTx(_poor, TransactionType.VBTC_V2_VALIDATOR_EXIT), Rule + 1) == null);

            // And the send that is allowed goes through.
            await Apply(Rule + 1, Send(v, _friend, 5M));
            Assert.True(Balance(v) >= Stake);
        }

        [Fact]
        public async Task AnExitStartsTheWait_AndTheStakeUnlocksTwelveHundredBlocksAfterIt()
        {
            await StartTheRule();
            var v = _old[0];
            var exit = LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT);
            const long exitedAt = 300;
            await Apply(exitedAt, exit);
            var row = ValidatorBond.Row(v.Address)!;
            Assert.Equal(exitedAt, row.ExitHeight);
            Assert.Equal(exitedAt + ValidatorBond.ExitWaitBlocks, ValidatorBond.UnlockHeight(row));

            // Exited, and still bonded for the wait.
            var (ok, why) = await Verify(Send(v, _friend, 5_000M), exitedAt + 1);
            Assert.False(ok);
            Assert.Contains($"stays bonded until block {exitedAt + 1_200}", why);
            Assert.False((await Verify(Send(v, _friend, 5_000M), exitedAt + 1_199)).Ok);
            // From the 1,200th block after the exit it is its owner's again.
            Assert.True((await Verify(Send(v, _friend, 5_000M), exitedAt + 1_200)).Ok);
            Assert.Equal(0M, ValidatorBond.LockedAmount(v.Address, exitedAt + 1_200));

            // It is no longer an active validator, so it counts for no key ceremony either.
            Assert.DoesNotContain(ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(exitedAt), exitedAt + 1), e => e.ValidatorAddress == v.Address);
            Assert.False(ValidatorBond.IsAged(v.Address, exitedAt + 1));

            // A second exit changes nothing (the wait is counted from the first).
            await Apply(exitedAt + 10, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            Assert.Equal(exitedAt, ValidatorBond.Row(v.Address)!.ExitHeight);
        }

        /// <summary>
        /// A validator could exit in the middle of a key ceremony (failing it) and send a heartbeat within the wait to come
        /// back aged at once, run after run (fifth review, round 14). From the path-audit rules an exit costs the age: a
        /// heartbeat during the wait resumes the bond, and the two days start again from the next look.
        /// </summary>
        [Fact]
        public async Task AHeartbeatDuringTheWait_FromThePathAuditRules_StartsTheAgeAgain()
        {
            await StartTheRule();
            var prior = Globals.PathAuditRulesHeight;
            Globals.PathAuditRulesHeight = 250;
            try
            {
                var back = _old[1];
                Assert.True(ValidatorBond.IsAged(back.Address, 299));
                await Apply(300, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_EXIT));
                await Apply(350, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                var resumed = ValidatorBond.Row(back.Address)!;
                Assert.Equal(0, resumed.ExitHeight);
                Assert.Equal(0, resumed.FundedSinceHeight);
                Assert.False(ValidatorBond.IsAged(back.Address, 351));
                Assert.False((await Verify(Send(back, _friend, 5_000M), 300 + 1_200)).Ok); // still bonded

                // Seen funded at the next look, and aged two days after it.
                await Apply(400);
                Assert.Equal(400, ValidatorBond.Row(back.Address)!.FundedSinceHeight);
                Assert.False(ValidatorBond.IsAged(back.Address, 400 + ValidatorBond.CeremonyAgeBlocks - 1));
                Assert.True(ValidatorBond.IsAged(back.Address, 400 + ValidatorBond.CeremonyAgeBlocks));
            }
            finally
            {
                Globals.PathAuditRulesHeight = prior;
            }
        }

        [Fact]
        public async Task AHeartbeatDuringTheWait_ResumesTheBond_AndRegisteringAfterAFullExit_StartsANewOne()
        {
            await StartTheRule();
            var (back, gone) = (_old[1], _old[2]);
            var lockedSince = ValidatorBond.Row(back.Address)!.FundedSinceHeight;
            await Apply(300, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_EXIT), LifecycleTx(gone, TransactionType.VBTC_V2_VALIDATOR_EXIT));

            // One changes its mind inside the wait: the stake never left, so the bond and its age carry on.
            await Apply(900, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            var resumed = ValidatorBond.Row(back.Address)!;
            Assert.Equal(0, resumed.ExitHeight);
            Assert.Equal(Rule, resumed.BondedAtHeight);
            Assert.Equal(lockedSince, resumed.FundedSinceHeight);
            Assert.False((await Verify(Send(back, _friend, 5_000M), 300 + 1_200)).Ok);   // past the old unlock height: still bonded

            // The other waits it out, takes the stake back, and later registers again: a new bond, with no age.
            Assert.True((await Verify(Send(gone, _friend, 5_000M), 1_500)).Ok);
            await Apply(1_600, LifecycleTx(gone, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            var again = ValidatorBond.Row(gone.Address)!;
            Assert.Equal(1_600, again.BondedAtHeight);
            Assert.Equal(0, again.ExitHeight);
            Assert.Equal(0, again.FundedSinceHeight);
            Assert.False((await Verify(Send(gone, _friend, 5_000M), 1_601)).Ok);
        }

        /// <summary>
        /// An election is judged at the height of the stall it answers, by whoever judges it and whenever: from fork choice at
        /// a divergence below the tip, or from a record pulled after a restart. A stake that was aged at that height must
        /// still read as aged there after the row has moved on: an exit and a heartbeat inside the wait (the age starts
        /// again), or an exit, the wait and a new registration (a new bond). The row keeps the spans it closed.
        /// </summary>
        [Fact]
        public async Task AStakeAgedAtAnEarlierHeight_StillReadsAsAgedThere_AfterItsBondResumedOrStartedAgain()
        {
            await StartTheRule();
            var prior = Globals.PathAuditRulesHeight;
            Globals.PathAuditRulesHeight = 250;
            try
            {
                var (back, gone, stays) = (_old[1], _old[2], _old[3]);
                const long election = 20_000;
                await Apply(election);
                foreach (var v in new[] { back, gone, stays }) Assert.True(ValidatorBond.AgedAt(ValidatorBond.Row(v.Address), election));

                // After the election: both exit; one heartbeats inside the wait, the other waits it out and registers again.
                await Apply(20_300, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_EXIT), LifecycleTx(gone, TransactionType.VBTC_V2_VALIDATOR_EXIT));
                await Apply(20_350, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                await Apply(20_400);  // the next funded look: the resumed bond's age starts here
                await Apply(21_600, LifecycleTx(gone, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
                Assert.Equal(20_400, ValidatorBond.Row(back.Address)!.FundedSinceHeight);
                Assert.Equal(21_600, ValidatorBond.Row(gone.Address)!.BondedAtHeight);
                Assert.False(ValidatorBond.IsAged(back.Address, 21_601));
                Assert.False(ValidatorBond.IsAged(gone.Address, 21_601));

                // Judged again at the election's height, from the rows as they are now: the same electorate.
                foreach (var v in new[] { back, gone, stays }) Assert.True(ValidatorBond.AgedAt(ValidatorBond.Row(v.Address), election));
                // Not between its exit and its return, and not under the new age before it is reached.
                Assert.False(ValidatorBond.AgedAt(ValidatorBond.Row(back.Address), 20_320));
                Assert.False(ValidatorBond.AgedAt(ValidatorBond.Row(gone.Address), 21_000));
                Assert.False(ValidatorBond.AgedAt(ValidatorBond.Row(back.Address), 20_400 + ValidatorBond.CeremonyAgeBlocks - 1));
                Assert.True(ValidatorBond.AgedAt(ValidatorBond.Row(back.Address), 20_400 + ValidatorBond.CeremonyAgeBlocks));

                // A second round of the same keeps both spans.
                await Apply(40_000, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_EXIT));
                await Apply(40_100, LifecycleTx(back, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
                Assert.Equal(2, ValidatorBond.Row(back.Address)!.ClosedSpans.Count);
                Assert.True(ValidatorBond.AgedAt(ValidatorBond.Row(back.Address), election));
                Assert.True(ValidatorBond.AgedAt(ValidatorBond.Row(back.Address), 39_000));
                Assert.False(ValidatorBond.AgedAt(ValidatorBond.Row(back.Address), 40_050));
            }
            finally
            {
                Globals.PathAuditRulesHeight = prior;
            }
        }

        [Fact]
        public async Task GoingQuiet_UnlocksNothing_OnlyTheExitDoes()
        {
            await StartTheRule();
            var v = _old[3];
            // Thousands of blocks without a heartbeat: the registry no longer lists it as active...
            await Apply(5_000);
            Assert.DoesNotContain(VBTCValidatorRegistry.GetActiveValidatorsAt(5_000), a => a.ValidatorAddress == v.Address);
            // ...and its stake is still bonded.
            Assert.False((await Verify(Send(v, _friend, 5_000M), 5_001)).Ok);
            Assert.Equal(Stake, ValidatorBond.LockedAmount(v.Address, 5_001));
            // The exit is free, and is what starts the clock. It is open to a validator that went quiet long ago: it
            // is judged from the bond in state, not from who was heard from lately.
            var exit = LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT);
            var (ok, why) = await Verify(exit, 5_001);
            Assert.True(ok, why);
            await Apply(5_001, exit);
            Assert.True((await Verify(Send(v, _friend, 5_000M), 5_001 + 1_200)).Ok);
            // Once exited there is nothing more to exit; and an address with no bond has nothing to exit at all.
            (ok, why) = await Verify(LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT), 5_002);
            Assert.False(ok);
            Assert.Contains("exited at block 5001", why);
            (ok, why) = await Verify(LifecycleTx(_owner, TransactionType.VBTC_V2_VALIDATOR_EXIT), 5_002);
            Assert.False(ok);
            Assert.Contains("has no validator bond", why);
        }

        // ── Minimum age for a vault's key ceremony ──────────────────────────────────────────────────────────

        private Transaction CreateVault(IReadOnlyList<V> ceremony)
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var participants = ceremony.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var threshold = FrostDkgAttestation.ThresholdFor(participants.Count, 51);
            var proof = FrostDkgAttestation.BuildProof(uid, _groupKey, _address, _owner.Address, threshold, participants, ceremony.Select(v => new FrostDkgAttestation.Attestation
            {
                ValidatorAddress = v.Address,
                Signature = SignatureService.CreateSignature(FrostDkgAttestation.Message(uid, _groupKey, _address, _owner.Address, threshold, participants), v.Key, v.Pub),
            }));
            var body = VbtcTestContracts.BuildContractData(uid, _owner.Address, new List<SmartContractFeatures>
            {
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.TokenizationV2,
                    FeatureFeatures = new TokenizationV2Feature
                    {
                        AssetName = "vBTC", AssetTicker = "vBTC", DepositAddress = _address, Version = 2, ValidatorAddressesSnapshot = participants,
                        FrostGroupPublicKey = _groupKey, RequiredThreshold = 51, DKGProof = proof, ProofBlockHeight = 1, CeremonyId = uid, ImageBase = "default",
                    },
                },
            }, name: "vBTC");
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = _owner.Address, ToAddress = _owner.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _owner.Key, _owner.Pub);
            return tx;
        }

        [Fact]
        public async Task ValidatorsFromBeforeTheRule_ThatHoldTheirStake_CountForAKeyCeremonyAtOnce()
        {
            await Apply(Rule);
            // In the rule's own block nobody has been seen holding a stake yet.
            Assert.Empty(ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(Rule), Rule + 1));
            await Apply(Rule + 1);
            var eligible = ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(Rule + 1), Rule + 2).Select(v => v.ValidatorAddress).ToList();
            Assert.Equal(_old.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal), eligible.OrderBy(a => a, StringComparer.Ordinal));
            Assert.DoesNotContain(_poor.Address, eligible);                       // bonded, but it holds no stake
            Assert.Equal(0, ValidatorBond.Row(_poor.Address)!.FundedSinceHeight);

            var (ok, why) = await Verify(CreateVault(_old), Rule + 2);
            Assert.True(ok, why);
            // One that holds no stake is not a participant consensus accepts.
            (ok, why) = await Verify(CreateVault(_old.Append(_poor).ToList()), Rule + 2);
            Assert.False(ok);
            Assert.Contains($"participant {_poor.Address} is not an eligible validator", why);
        }

        [Fact]
        public async Task ANewValidator_CountsForAKeyCeremony_OnlyAfterItsStakeHasBeenLockedForTwoDays_AndWhileItIsActive()
        {
            await StartTheRule();
            var fresh = NewKey();
            Fund(fresh, Stake);

            // It registers after the rule started. Its registration is judged and mined like any transaction.
            var register = LifecycleTx(fresh, TransactionType.VBTC_V2_VALIDATOR_REGISTER);
            var (ok, why) = await Verify(register, 250);
            Assert.True(ok, why);
            await Apply(250, register);
            var row = ValidatorBond.Row(fresh.Address)!;
            Assert.Equal(250, row.BondedAtHeight);
            Assert.Equal(0, row.FundedSinceHeight);
            Assert.False((await Verify(Send(fresh, _friend, 1_000M), 251)).Ok);     // bonded from its registration

            // Its stake is seen at the next look (every hundredth block), and its two days count from there.
            await Apply(300);
            const long lockedSince = 300;
            Assert.Equal(lockedSince, ValidatorBond.Row(fresh.Address)!.FundedSinceHeight);
            Assert.False(ValidatorBond.IsAged(fresh.Address, 301));

            // Active and funded, but too young: a ceremony that includes it is refused; without it, accepted.
            var everyone = _old.Append(fresh).ToList();
            (ok, why) = await Verify(CreateVault(everyone), 301);
            Assert.False(ok);
            Assert.Contains($"participant {fresh.Address} is not an eligible validator", why);
            (ok, why) = await Verify(CreateVault(_old), 301);
            Assert.True(ok, why);

            // One block short of two days: still too young. (Everyone has kept sending heartbeats.)
            var aged = lockedSince + ValidatorBond.CeremonyAgeBlocks;
            KeepActive(aged - 1, everyone);
            await Apply(aged - 2);
            Assert.False(ValidatorBond.IsAged(fresh.Address, aged - 1));
            Assert.False((await Verify(CreateVault(everyone), aged - 1)).Ok);

            // Two days: it counts.
            await Apply(aged - 1);
            Assert.True(ValidatorBond.IsAged(fresh.Address, aged));
            (ok, why) = await Verify(CreateVault(everyone), aged);
            Assert.True(ok, why);

            // The age is not enough by itself: the list is of validators that are still active. Much later, with
            // only the new one still sending heartbeats, the old ones are no longer on it, however long their bond.
            var later = aged + 3_000;
            KeepActive(later, new[] { fresh });
            await Apply(later - 1);
            var stillActive = ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(later - 1), later).Select(v => v.ValidatorAddress).ToList();
            Assert.Equal(new[] { fresh.Address }, stillActive);
            Assert.True(ValidatorBond.Row(_old[0].Address)!.FundedSinceHeight != 0);   // bonded and aged, but silent
            (ok, why) = await Verify(CreateVault(everyone), later);
            Assert.False(ok);
            Assert.Contains("is not an eligible validator", why);
        }

        [Fact]
        public async Task AStakeThatArrivesLate_AgesFromWhenItArrived_NotFromTheRegistration()
        {
            await StartTheRule();
            // Registered and bonded with almost nothing in the address (the registration in a block is applied as mined).
            var late = NewKey();
            Fund(late, 1M);
            await Apply(250, LifecycleTx(late, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            await Apply(300);
            await Apply(10_000);
            Assert.Equal(0, ValidatorBond.Row(late.Address)!.FundedSinceHeight);       // bonded for 9,750 blocks, never funded
            Assert.False((await Verify(Send(late, _friend, 0.5M), 10_001)).Ok);         // and it can send nothing meanwhile

            // The stake arrives just before a key ceremony would need it.
            Fund(late, Stake);
            KeepActive(14_700, new[] { late });
            await Apply(14_700);
            Assert.Equal(14_700, ValidatorBond.Row(late.Address)!.FundedSinceHeight);
            // Two days after it registered, it is still not counted: its stake has been locked for no time at all.
            Assert.False(ValidatorBond.IsAged(late.Address, 250 + ValidatorBond.CeremonyAgeBlocks + 100));
            Assert.True(ValidatorBond.IsAged(late.Address, 14_700 + ValidatorBond.CeremonyAgeBlocks));
            // And having arrived, it stays.
            Assert.False((await Verify(Send(late, _friend, 1M), 14_701)).Ok);
        }

        /// <summary>
        /// Whether a bond held the stake at a height (what evidence of a validator's conflicting signatures is judged
        /// against), read from the row long after: from the block that started the bond to the end of its exit wait, whether
        /// or not the stake was seen funded by then, through the wait and after it, and after the address registers again.
        /// </summary>
        [Fact]
        public async Task ABondHeldTheStake_FromItsBlockToTheEndOfItsWait_AfterItRegistersAgain()
        {
            await StartTheRule();
            // Two new validators register in one block. One exits before its stake is first looked at (block 300), so it is
            // never seen funded; the other is seen funded at that look and exits after it.
            var (brief, seen) = (NewKey(), NewKey());
            Fund(brief, Stake);
            Fund(seen, Stake);
            await Apply(250, LifecycleTx(brief, TransactionType.VBTC_V2_VALIDATOR_REGISTER), LifecycleTx(seen, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            await Apply(260, LifecycleTx(brief, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            await Apply(300);
            await Apply(350, LifecycleTx(seen, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            Assert.Equal(0, ValidatorBond.Row(brief.Address)!.FundedSinceHeight);
            Assert.Equal(300, ValidatorBond.Row(seen.Address)!.FundedSinceHeight);

            void Held(V v, long from, long until)
            {
                var row = ValidatorBond.Row(v.Address);
                Assert.False(ValidatorBond.HeldAt(row, from - 1));
                Assert.True(ValidatorBond.HeldAt(row, from));
                Assert.True(ValidatorBond.HeldAt(row, until - 1));
                Assert.False(ValidatorBond.HeldAt(row, until));
            }

            // During the wait, and after it.
            Held(brief, 250, 260 + ValidatorBond.ExitWaitBlocks);
            Held(seen, 250, 350 + ValidatorBond.ExitWaitBlocks);
            await Apply(2_000);
            Held(brief, 250, 260 + ValidatorBond.ExitWaitBlocks);
            Held(seen, 250, 350 + ValidatorBond.ExitWaitBlocks);

            // Both register again: each old bond is a span from its own block, and the new bond holds from its block.
            await Apply(2_100, LifecycleTx(brief, TransactionType.VBTC_V2_VALIDATOR_REGISTER), LifecycleTx(seen, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            Held(brief, 250, 260 + ValidatorBond.ExitWaitBlocks);
            Held(seen, 250, 350 + ValidatorBond.ExitWaitBlocks);
            foreach (var v in new[] { brief, seen })
            {
                var row = ValidatorBond.Row(v.Address)!;
                Assert.False(ValidatorBond.HeldAt(row, 2_099));
                Assert.True(ValidatorBond.HeldAt(row, 2_100));
                Assert.Single(row.ClosedSpans);
            }
            // The span never seen funded counts for no age.
            Assert.False(ValidatorBond.AgedAt(ValidatorBond.Row(brief.Address), 259));
        }

        // ── Minimum age for the Bitcoin report signers ──────────────────────────────────────────────────────

        private static List<string> SignerSet(long vfxHeight) => BtcAttestStore.SignerSet(BtcAttestRules.EpochOf(vfxHeight))!.Addresses;
        private static List<string> Sorted(IEnumerable<V> validators) => validators.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();

        /// <summary>
        /// As released: recording starts at the bond height, so the first signer set is taken in the block where the
        /// bonds start. That set is the funded validators, as before the bond. Every later set takes only validators
        /// whose stake has been locked for two days: one that registers today signs no report for two days.
        /// </summary>
        [Fact]
        public async Task TheReportSigners_AreTheFundedValidatorsAtTheStart_AndFromThenOnlyThoseWithAStakeLockedForTwoDays()
        {
            Globals.BitcoinAttestationRecordHeight = Rule;     // epochs start at 200, 800, 1400, ...
            await StartTheRule();
            Assert.Equal(Sorted(_old), SignerSet(Rule));       // not empty in the bond's own block; the unfunded one is not in it

            var fresh = NewKey();
            Fund(fresh, Stake);
            await Apply(250, LifecycleTx(fresh, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            await Apply(300);
            const long lockedSince = 300;
            Assert.Equal(lockedSince, ValidatorBond.Row(fresh.Address)!.FundedSinceHeight);

            // The next epoch: it is active and holds the stake (what used to be enough), and it is not a signer.
            var everyone = _old.Append(fresh).ToList();
            KeepActive(800, everyone);
            await Apply(800);
            Assert.Contains(VBTCValidatorRegistry.FundedOnly(VBTCValidatorRegistry.GetActiveValidatorsAt(799)), a => a.ValidatorAddress == fresh.Address);
            Assert.Equal(Sorted(_old), SignerSet(800));

            // The last epoch that starts before its two days are up (14,700): still not.
            var aged = lockedSince + ValidatorBond.CeremonyAgeBlocks;
            Assert.Equal(14_700, aged);
            KeepActive(14_600, everyone);
            await Apply(14_600);
            Assert.True(BtcAttestRules.IsEpochStart(14_600));
            Assert.Equal(Sorted(_old), SignerSet(14_600));

            // The first epoch that starts after them: it signs.
            KeepActive(15_200, everyone);
            await Apply(15_200);
            Assert.Equal(Sorted(everyone), SignerSet(15_200));

            // Age is not enough by itself: three epochs later only the new one is still heard from, and the set is
            // of validators that are still active.
            KeepActive(17_000, new[] { fresh });
            await Apply(17_000);
            Assert.True(BtcAttestRules.IsEpochStart(17_000));
            Assert.Equal(new List<string> { fresh.Address }, SignerSet(17_000));

            // One that exits is out of the next set, while its stake waits out the sets it was in.
            KeepActive(17_600, everyone);
            await Apply(17_590, LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_EXIT));
            await Apply(17_600);
            Assert.Equal(Sorted(everyone.Where(v => v != _old[0])), SignerSet(17_600));
            Assert.False((await Verify(Send(_old[0], _friend, 5_000M), 17_601)).Ok);
        }

        /// <summary>
        /// If recording starts one block after the bonds do, the first set is taken in the block where the stakes are
        /// first looked at, before that look. It is the funded validators there too, not an empty set.
        /// </summary>
        [Fact]
        public async Task TheFirstSignerSet_TakenBeforeAnyStakeWasLookedAt_IsTheFundedValidators()
        {
            Globals.BitcoinAttestationRecordHeight = Rule + 1;
            await StartTheRule();
            Assert.Equal(Sorted(_old), SignerSet(Rule + 1));
            // And before the bond there is no age to ask for: the funded validators, as always.
            Assert.Equal(Sorted(_old), ValidatorBond.SignerEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(Rule - 1), Rule - 1).Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToList());
        }

        /// <summary>
        /// From SignerAgeFromEpochZeroHeight the first signer set, taken before the first look at the stakes, holds only
        /// the grandfathered bonds: a validator that registered after the grandfather height waits its age like any other.
        /// </summary>
        [Fact]
        public async Task TheFirstSignerSet_HoldsOnlyGrandfatheredBonds_FromTheRule()
        {
            var prior = Globals.SignerAgeFromEpochZeroHeight;
            try
            {
                Globals.SignerAgeFromEpochZeroHeight = Rule + 1;
                var late = NewKey();
                Fund(late, Stake + 1M);
                Lifecycle(late, TransactionType.VBTC_V2_VALIDATOR_REGISTER, Grandfather + 5);
                Globals.BitcoinAttestationRecordHeight = Rule + 1;
                await StartTheRule();

                Assert.Equal(Sorted(_old), SignerSet(Rule + 1));
                Assert.DoesNotContain(late.Address, SignerSet(Rule + 1));
            }
            finally { Globals.SignerAgeFromEpochZeroHeight = prior; }
        }

        // ── How the bonds start (second path audit, 14 October 2026) ────────────────────────────────────────

        /// <summary>
        /// A validator counts as aged at the start only if it was a validator already at a height fixed in the release,
        /// below the tip when the release was cut. Every validator active one block before the start used to count,
        /// so a registration made once the bond was public bought the two days for nothing.
        /// </summary>
        [Fact]
        public async Task AValidatorThatRegisteredOnceTheBondWasKnown_IsBondedAtTheStart_AndWaitsItsTwoDays()
        {
            var late = NewKey();
            Fund(late, Stake + 1M);
            Lifecycle(late, TransactionType.VBTC_V2_VALIDATOR_REGISTER, Grandfather + 5);
            await StartTheRule();

            var row = ValidatorBond.Row(late.Address)!;
            Assert.Equal(Rule, row.BondedAtHeight);
            Assert.False(row.Grandfathered);
            Assert.Equal(Rule + 1, row.FundedSinceHeight);                         // locked from the first look, like anybody new
            Assert.False(ValidatorBond.IsAged(late.Address, Rule + 2));
            Assert.True(ValidatorBond.Row(_old[0].Address)!.Grandfathered);
            Assert.True(ValidatorBond.IsAged(_old[0].Address, Rule + 2));
            Assert.False((await Verify(Send(late, _friend, 100M), Rule + 2)).Ok);   // its stake is held all the same

            var eligible = ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(Rule + 1), Rule + 2).Select(v => v.ValidatorAddress).ToList();
            Assert.DoesNotContain(late.Address, eligible);
            Assert.Equal(_old.Count, eligible.Count);
            Assert.True(ValidatorBond.IsAged(late.Address, Rule + 1 + ValidatorBond.CeremonyAgeBlocks));
        }

        /// <summary>
        /// A validator bonded by the start alone that does not hold its stake is not held beyond the wait an exit has:
        /// what it has left used to be locked until it sent an exit of its own.
        /// </summary>
        [Fact]
        public async Task AValidatorSeededWithoutItsStake_IsTreatedAsExitedAtTheStart()
        {
            await StartTheRule();
            var row = ValidatorBond.Row(_poor.Address)!;
            Assert.Equal(Rule, row.ExitHeight);
            Assert.True(row.Released);
            Assert.Equal(0, row.FundedSinceHeight);
            // Nothing of it is held: it was in no signer set under the bond, and what it has left is its own.
            Assert.Equal(0M, ValidatorBond.LockedAmount(_poor.Address, Rule + 2));
            var (free, freeWhy) = await Verify(Send(_poor, _friend, 1M), Rule + 2);
            Assert.True(free, freeWhy);
            // A heartbeat (which needs the balance) bonds it again, with no age.
            Fund(_poor, Stake);
            await Apply(Rule + 50, LifecycleTx(_poor, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT));
            Assert.Equal(0, ValidatorBond.Row(_poor.Address)!.ExitHeight);
            Assert.Equal(0, ValidatorBond.Row(_poor.Address)!.FundedSinceHeight);
            await Apply(Rule + 100);
            Assert.Equal(Rule + 100, ValidatorBond.Row(_poor.Address)!.FundedSinceHeight);
        }

        /// <summary>
        /// The bonds start at one block, the same on every node. A state that reaches a later block without them (built
        /// by a release that did not have them) used to start them there, with other validators and another height
        /// than the network's, and said nothing.
        /// </summary>
        [Fact]
        public async Task AStateThatHasNoBondsPastTheStart_IsNotSeededThere_AndTheBlockCountsAsNotApplied()
        {
            var block = new Block { Height = Rule + 5, Hash = "late-seed", StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.False(await StateData.UpdateTreis(block));
            Assert.Null(ValidatorBond.Row(_old[0].Address));
            Assert.Throws<NodeStateFaultException>(() => ValidatorBond.OnBlockStart(Rule + 6));
            Assert.Equal(Rule + 5, StateData.BlockStartFailedAtHeight);
        }

        /// <summary>
        /// A full rebuild of the state from the chain counted only the blocks that threw. A block whose block-start
        /// step failed returns false without throwing, so a rebuild that could not start the bonds ended "0 failures"
        /// and marked the state good (third pass, 14 October 2026).
        /// </summary>
        [Fact]
        public async Task AFullRebuild_ThatCannotStartTheBonds_IsNotASuccess()
        {
            var statusBefore = StateTreiStatusService.GetStatus();
            try
            {
                // The chain as this node holds it has no block at the height the bonds start at (a database that lost
                // it, or one built by a release that started them elsewhere): the block after cannot seed them.
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = Rule + 5, Hash = "after-the-start", StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() });
                Assert.False(await BlockRollbackUtility.ResetTreis());
                Assert.False(StateTreiStatusService.IsSynced());

                // With the blocks there, the same rebuild succeeds.
                BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == Rule + 5);
                foreach (var h in new[] { Rule, Rule + 1 })
                    BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = $"b{h}", StateRoot = "root" + h, Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() });
                Assert.True(await BlockRollbackUtility.ResetTreis());
                Assert.NotNull(ValidatorBond.Row(_old[0].Address));
            }
            finally
            {
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
            }
        }

        /// <summary>
        /// A state whose bonds were started at another height than this release starts them at is flagged when the node
        /// starts, and can only be rebuilt from the chain. A snapshot slot taken from that state holds the same bonds;
        /// restoring it marked the state good again.
        /// </summary>
        [Fact]
        public async Task ASnapshotOfAStateStartedAtOtherHeights_IsNotRestoredAsGood()
        {
            try
            {
                await StartTheRule();
                await Apply(Rule + 2);
                await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
                Assert.NotNull(StateSnapshotService.PickSlotForRestore(Tip));

                // The same slot, under a release that starts the bonds elsewhere.
                Globals.ValidatorBondHeight = Rule - 20;
                Assert.NotNull(BtcAttestStore.BuiltUnderOtherSettings(Tip));
                Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(Tip));
                Assert.False(StateTreiStatusService.IsSynced());

                // Under the release it was built by, it restores.
                Globals.ValidatorBondHeight = Rule;
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(Tip));
                Assert.True(StateTreiStatusService.IsSynced());
            }
            finally
            {
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
            }
        }

        /// <summary>
        /// A database error is not "this validator does not hold the stake". Read that way it gave this node another
        /// signer set than the network's and nothing said so.
        /// </summary>
        [Fact]
        public void TheStakeRead_Throws_WhenTheDatabaseCannotBeRead()
        {
            Assert.True(VBTCValidatorRegistry.HoldsValidatorBalance(_old[0].Address));
            Assert.False(VBTCValidatorRegistry.HoldsValidatorBalance(_poor.Address));
            DbContext.CloseDB();
            Assert.ThrowsAny<Exception>(() => VBTCValidatorRegistry.HoldsValidatorBalance(_old[0].Address));
        }

        /// <summary>
        /// A heartbeat and a send of the stake do not share a block. Each was valid alone against the balances before the
        /// block, so the bond started on an address the stake had just left, and the stake went on to do the same from
        /// the next address: one bond row a block, for ever, and never a locked coin.
        /// </summary>
        [Fact]
        public async Task ABondThatStartsInABlock_HoldsTheStakeFromThatBlocksStart()
        {
            await StartTheRule();
            var fresh = NewKey();
            Fund(fresh, Stake + 2M);
            var heartbeat = LifecycleTx(fresh, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
            Assert.True(ValidatorBond.StartsBond(heartbeat, Rule + 10));
            Assert.False(ValidatorBond.StartsBond(LifecycleTx(_old[0], TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT), Rule + 10)); // bonded already

            // The heartbeat first, then the stake: refused. What is above the stake still goes.
            var state = new SameBlockDebitGuard.State { BlockHeight = Rule + 10 };
            Assert.True(SameBlockDebitGuard.TryRegister(heartbeat, state).Ok);
            var (ok, why) = SameBlockDebitGuard.TryRegister(Send(fresh, _friend, 5_000M), state);
            Assert.False(ok);
            Assert.StartsWith(SameBlockDebitGuard.ReasonPrefix, why);
            Assert.True(SameBlockDebitGuard.TryRegister(Send(fresh, _friend, 1M), state).Ok);

            // The stake first, then the heartbeat: the heartbeat is refused.
            state = new SameBlockDebitGuard.State { BlockHeight = Rule + 10 };
            Assert.True(SameBlockDebitGuard.TryRegister(Send(fresh, _friend, 5_000M), state).Ok);
            (ok, why) = SameBlockDebitGuard.TryRegister(heartbeat, state);
            Assert.False(ok);
            Assert.Contains("starts a validator bond in this block", why);

            // Before the bonds: as it always was.
            state = new SameBlockDebitGuard.State { BlockHeight = Rule - 5 };
            Assert.True(SameBlockDebitGuard.TryRegister(heartbeat, state).Ok);
            Assert.True(SameBlockDebitGuard.TryRegister(Send(fresh, _friend, 5_000M), state).Ok);
        }

        /// <summary>
        /// A validator that changes its mind during the exit wait sends a heartbeat. Its stake is already held, so the
        /// heartbeat needs no second hold: the same-block rule used to take the stake off twice and refuse it unless the
        /// address held 10,000 VFX, and the validator fell out for two days once the wait ended.
        /// </summary>
        [Fact]
        public async Task AHeartbeatDuringTheExitWait_IsAccepted_WithTheStakeAlone()
        {
            await StartTheRule();
            var v = _old[1];
            Fund(v, Stake);                                                   // exactly the stake
            await Apply(300, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            var heartbeat = LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
            Assert.False(ValidatorBond.StartsBond(heartbeat, 400));           // the bond still holds its stake
            var state = new SameBlockDebitGuard.State { BlockHeight = 400 };
            var (ok, why) = SameBlockDebitGuard.TryRegister(heartbeat, state);
            Assert.True(ok, why);
            (ok, why) = await Verify(heartbeat, 400);
            Assert.True(ok, why);
            await Apply(400, heartbeat);
            Assert.Equal(0, ValidatorBond.Row(v.Address)!.ExitHeight);
        }

        /// <summary>
        /// The bonds are seeded while their first block is applied, so that block's own transactions were judged against
        /// no bonds: an exit in it was refused ("no validator bond") and a heartbeat with a send was held to the stake,
        /// which builds without the bond accept: a split one block before the recording height (fourth review, round 6).
        /// That block's transactions are judged as before the bond; the bond's rules apply from the next.
        /// </summary>
        [Fact]
        public async Task TheBlockThatSeedsTheBonds_JudgesItsTransactionsAsBefore()
        {
            await Apply(Rule - 1);
            var exit = LifecycleTx(_old[2], TransactionType.VBTC_V2_VALIDATOR_EXIT);
            var (ok, why) = await Verify(exit, Rule);
            Assert.True(ok, why);
            var fresh = NewKey();
            Fund(fresh, Stake + 2M);
            var heartbeat = LifecycleTx(fresh, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);
            Assert.False(ValidatorBond.StartsBond(heartbeat, Rule));
            var state = new SameBlockDebitGuard.State { BlockHeight = Rule };
            Assert.True(SameBlockDebitGuard.TryRegister(heartbeat, state).Ok);
            Assert.True(SameBlockDebitGuard.TryRegister(Send(fresh, _friend, 5_000M), state).Ok);

            // Mined there, the exit starts the wait of the bond seeded at the start of the same block.
            await Apply(Rule, exit);
            Assert.Equal(Rule, ValidatorBond.Row(_old[2].Address)!.ExitHeight);
            // From the next block the bond's rules apply.
            Assert.True(ValidatorBond.StartsBond(heartbeat, Rule + 1));
            (ok, why) = await Verify(LifecycleTx(_owner, TransactionType.VBTC_V2_VALIDATOR_EXIT), Rule + 1);
            Assert.False(ok);
            Assert.Contains("no validator bond", why);
        }

        /// <summary>
        /// Before the bonds an exit is judged from the validators on chain at the block before, also on a node that is
        /// still catching up. Such a node used to know of no validators at all, refused the block carrying the exit and
        /// could not pass that height.
        /// </summary>
        [Fact]
        public async Task BeforeTheBonds_AnExitInABlock_IsJudgedTheSameByANodeThatIsStillCatchingUp()
        {
            var priorSynced = Globals.IsChainSynced;
            try
            {
                var exit = LifecycleTx(_old[2], TransactionType.VBTC_V2_VALIDATOR_EXIT);
                var stranger = LifecycleTx(_owner, TransactionType.VBTC_V2_VALIDATOR_EXIT);
                foreach (var synced in new[] { true, false })
                {
                    Globals.IsChainSynced = synced;
                    var (ok, why) = await Verify(exit, Rule - 10);
                    Assert.True(ok, $"synced={synced}: {why}");
                    (ok, why) = await Verify(stranger, Rule - 10);
                    Assert.False(ok);
                    Assert.Contains("does not have an active registration", why);
                }
            }
            finally { Globals.IsChainSynced = priorSynced; }
        }

        /// <summary>
        /// As released, the bonds start one block before Bitcoin recording does, so the first signer set (taken at the
        /// recording block) counts stakes that are already locked. Started together, a stake could be counted for that
        /// set and leave in the same block.
        /// </summary>
        [Fact]
        public async Task TheFirstSignerSet_CountsStakesThatAreAlreadyLocked()
        {
            Globals.BitcoinAttestationRecordHeight = Rule + 1;
            // In the bonds' own block a transaction is still judged without them: this validator's stake leaves.
            var leaver = _old[7];
            var leaving = Send(leaver, _friend, 5_000M);
            var (ok, why) = await Verify(leaving, Rule);
            Assert.True(ok, why);
            await Apply(Rule, leaving);
            // From the next block (where the first set is taken) nobody's stake can leave.
            Assert.False((await Verify(Send(_old[0], _friend, 5_000M), Rule + 1)).Ok);
            await Apply(Rule + 1);

            var set = BtcAttestStore.SignerSet(BtcAttestRules.EpochOf(Rule + 1))!.Addresses;
            Assert.DoesNotContain(leaver.Address, set);
            Assert.Equal(Sorted(_old.Where(v => v != leaver)), set);
            Assert.All(_old.Where(v => v != leaver), v => Assert.Equal(Stake, ValidatorBond.LockedAmount(v.Address, Rule + 2)));
        }

        [Fact]
        public async Task BeforeTheBondsStart_NoExitTransactionIsSent()
        {
            var priorAddress = Globals.ValidatorAddress;
            try
            {
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = v.Address;
                Globals.LastBlock = new Block { Height = Rule - 10 };
                var (sent, why) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.False(sent);
                Assert.Contains($"starts at block {Rule}", why);
                Assert.Empty(TransactionData.GetPool().FindAll());
                Assert.False(Globals.ValidatorExitSent);
            }
            finally { Globals.ValidatorAddress = priorAddress; }
        }

        /// <summary>
        /// A node that ran a release with earlier heights past them holds bonds, signer sets and vault scripts written
        /// under those heights. While its chain is below the heights of this release it holds nothing that belongs
        /// there: at start the tables are emptied, so that it starts them where every other node does.
        /// </summary>
        [Fact]
        public async Task TablesLeftByAReleaseWithEarlierHeights_AreEmptiedAtStart_WhileTheChainIsBelowThisReleasesHeights()
        {
            // As that release left them: seeded at its (earlier) height, with a signer set.
            Globals.ValidatorBondHeight = 170;
            Globals.BitcoinAttestationRecordHeight = 171;
            Globals.ValidatorBondGrandfatherHeight = 165;
            await Apply(170);
            await Apply(171);
            Globals.ValidatorBondGrandfatherHeight = Grandfather;
            Assert.NotNull(ValidatorBond.Row(_old[0].Address));
            Assert.NotNull(BtcAttestStore.SignerSet(0));

            // This release: the heights are ahead of the tip again.
            Globals.ValidatorBondHeight = Rule;
            Globals.BitcoinAttestationRecordHeight = Rule + 1;
            Assert.True(BtcAttestStore.ClearIfBeforeItsStart(Tip) > 0);
            Assert.Null(ValidatorBond.Row(_old[0].Address));
            Assert.Null(BtcAttestStore.SignerSet(0));
            Assert.Null(BtcAttestStore.BuiltUnderOtherSettings(Tip));
            Assert.Equal(0, BtcAttestStore.ClearIfBeforeItsStart(Tip));

            // And it then starts them at this release's height like everybody else.
            await StartTheRule();
            Assert.Equal(Rule, ValidatorBond.Row(_old[0].Address)!.BondedAtHeight);
            Assert.Equal(0, BtcAttestStore.ClearIfBeforeItsStart(Tip));           // past the start: nothing is touched
            Assert.Null(BtcAttestStore.BuiltUnderOtherSettings(Tip));
            // A state past the start that was started somewhere else is named, not repaired.
            Globals.ValidatorBondHeight = Rule - 20;
            Assert.Contains("were started at block 200", BtcAttestStore.BuiltUnderOtherSettings(Tip));
            Globals.ValidatorBondHeight = Rule;
        }

        // ── The graceful exit from the node itself ──────────────────────────────────────────────────────────

        /// <summary>
        /// The node's own exit: built, signed with the wallet's key, judged like any transaction and put in the pool.
        /// From then on the node does not announce the validator again (its heartbeat loop would otherwise "heal" the
        /// exit away and the stake would never unlock).
        /// </summary>
        [Fact]
        public async Task TheNodesOwnExit_IsSentAndMined_AndTheNodeStopsAnnouncingItself()
        {
            var priorAddress = Globals.ValidatorAddress;
            var priorSent = Globals.ValidatorExitSent;
            try
            {
                await StartTheRule();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = v.Address;
                Globals.ValidatorExitSent = false;

                var (sent, hash) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.True(sent, hash);
                Assert.True(Globals.ValidatorExitSent);
                var pooled = TransactionData.GetPool().FindOne(x => x.Hash == hash);
                Assert.NotNull(pooled);
                Assert.Equal(TransactionType.VBTC_V2_VALIDATOR_EXIT, pooled!.TransactionType);

                await Apply(Tip + 1, pooled);
                Assert.Equal(Tip, ValidatorBond.Row(v.Address)!.ExitHeight);
                // A second one has nothing to do, and says when the stake unlocks.
                var (again, why) = await ValidatorService.SendValidatorExit(v.Address);
                Assert.False(again);
                Assert.Contains($"unlocks at block {Tip + ValidatorBond.ExitWaitBlocks}", why);
                // A wallet that does not hold the key cannot exit somebody else's validator.
                Assert.False((await ValidatorService.SendValidatorExit(_old[6].Address)).Ok);
            }
            finally
            {
                Globals.ValidatorAddress = priorAddress;
                Globals.ValidatorExitSent = priorSent;
            }
        }

        /// <summary>
        /// The node's own exit that no peer answered in time waits in the pool and counts as sent, as before the relay
        /// waited for answers: the node stops announcing the validator (ExitValidator then stops it). One that every peer
        /// refused is out of the pool, is not sent, and leaves the node announcing as before.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheNodesOwnExit_IsSentWhenItWaitsForAPeer_AndNotWhenEveryPeerRefusedIt(bool everyPeerRefused)
        {
            var priorAddress = Globals.ValidatorAddress;
            var priorSent = Globals.ValidatorExitSent;
            var priorHear = TransactionData.HearPeers;
            try
            {
                await StartTheRule();
                var v = _old[5];
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x"), IsValidating = true });
                Globals.ValidatorAddress = v.Address;
                Globals.ValidatorExitSent = false;
                TransactionData.HearPeers = _ => Task.FromResult(everyPeerRefused ? new P2PClient.RelayAnswers(0, 2, 0) : new P2PClient.RelayAnswers(0, 0, 2));

                var (sent, hashOrWhy) = await ValidatorService.SendValidatorExit(v.Address);

                var pooledExits = TransactionData.GetPool().Find(x => x.FromAddress == v.Address && x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT).ToList();
                if (everyPeerRefused)
                {
                    Assert.False(sent);
                    Assert.Contains("Every peer that answered refused it", hashOrWhy);
                    Assert.Empty(pooledExits);
                    Assert.False(Globals.ValidatorExitSent);
                }
                else
                {
                    Assert.True(sent, hashOrWhy);
                    Assert.Equal(hashOrWhy, Assert.Single(pooledExits).Hash);
                    Assert.True(Globals.ValidatorExitSent);
                }
            }
            finally
            {
                TransactionData.HearPeers = priorHear;
                Globals.ValidatorAddress = priorAddress;
                Globals.ValidatorExitSent = priorSent;
            }
        }

        // ── What the API says ───────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task TheApi_ShowsABond_WhatCanBeSent_AndWhenItUnlocks()
        {
            await StartTheRule();
            var v = _old[4];
            var api = new VBTCController();
            var bond = JObject.Parse(await api.GetValidatorBond(v.Address))["Bond"]!;
            Assert.True((bool)bond["Bonded"]!);
            Assert.Equal(5_000M, (decimal)bond["BondedAmount"]!);
            Assert.Equal(10M, (decimal)bond["Spendable"]!);
            Assert.True((bool)bond["CountsForKeyCeremoniesNow"]!);
            Assert.Equal(JTokenType.Null, bond["UnlocksAtHeight"]!.Type);

            await Apply(400, LifecycleTx(v, TransactionType.VBTC_V2_VALIDATOR_EXIT));
            bond = JObject.Parse(await api.GetValidatorBond(v.Address))["Bond"]!;
            Assert.True((bool)bond["Bonded"]!);
            Assert.Equal(400, (long)bond["ExitHeight"]!);
            Assert.Equal(1_600, (long)bond["UnlocksAtHeight"]!);
            Assert.False((bool)bond["CountsForKeyCeremoniesNow"]!);

            var none = JObject.Parse(await api.GetValidatorBond(_owner.Address))["Bond"]!;
            Assert.False((bool)none["Bonded"]!);
            Assert.Equal(100M, (decimal)none["Spendable"]!);
        }
    

        /// <summary>
        /// Shares are sealed to a validator's registered FrostPublicKey. One that was not the validator's own could be sent
        /// no share, and every honest dealer of each ceremony refused Round 2 and was dropped (fifth review, round 13). From
        /// the path-audit rules, a registration names the validator's own key, and a heartbeat names it or none.
        /// </summary>
        [Fact]
        public async Task AValidatorsRegisteredKey_MustBeItsOwn_FromThePathAuditRules()
        {
            var prior = Globals.PathAuditRulesHeight;
            Globals.PathAuditRulesHeight = 200;
            try
            {
                var fresh = NewKey();
                Fund(fresh, Stake);
                var other = NewKey();
                Transaction WithKey(TransactionType type, object? key)
                {
                    var tx = new Transaction
                    {
                        Timestamp = TimeUtil.GetTime(), FromAddress = fresh.Address, ToAddress = fresh.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0, TransactionType = type,
                        Data = key == null
                            ? JsonConvert.SerializeObject(new { ValidatorAddress = fresh.Address, IPAddress = "8.8.8.8", IsS3C = false })
                            : JsonConvert.SerializeObject(new { ValidatorAddress = fresh.Address, IPAddress = "8.8.8.8", FrostPublicKey = key, IsS3C = false }),
                    };
                    tx.Build();
                    tx.Signature = SignatureService.CreateSignature(tx.Hash, fresh.Key, fresh.Pub);
                    return tx;
                }

                foreach (var type in new[] { TransactionType.VBTC_V2_VALIDATOR_REGISTER, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT })
                {
                    var (foreignOk, foreignWhy) = await Verify(WithKey(type, other.Pub), 250);
                    Assert.False(foreignOk);
                    Assert.Contains("own public key", foreignWhy);
                    Assert.False((await Verify(WithKey(type, "PLACEHOLDER_FROST_PUBLIC_KEY"), 250)).Ok);
                    // Its own key's bytes in another spelling: the address check parsed " 4..." as "04...", sealing did
                    // not, and every honest dealer failed (round 14). One spelling only.
                    foreach (var spelling in new[] { " 4" + fresh.Pub[2..], "4 " + fresh.Pub[2..], fresh.Pub + " ", "0x" + fresh.Pub })
                    {
                        var (spelledOk, spelledWhy) = await Verify(WithKey(type, spelling), 250);
                        Assert.False(spelledOk, spelling);
                        Assert.Contains("own public key", spelledWhy);
                    }
                }
                // Before the rules, as before.
                var (beforeOk, beforeWhy) = await Verify(WithKey(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, other.Pub), 150);
                Assert.True(beforeOk, beforeWhy);
                Assert.False((await Verify(WithKey(TransactionType.VBTC_V2_VALIDATOR_REGISTER, null), 250)).Ok);
                Assert.True((await Verify(WithKey(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, null), 250)).Ok);
                var (ownOk, ownWhy) = await Verify(WithKey(TransactionType.VBTC_V2_VALIDATOR_REGISTER, fresh.Pub), 250);
                Assert.True(ownOk, ownWhy);
            }
            finally
            {
                Globals.PathAuditRulesHeight = prior;
            }
        }
    }
}
