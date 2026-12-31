using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How far what is held of a removed exit reaches: over a rewind at a node's start, until each payment is accounted for, on Base as well;
    /// and no further than those payments do. And of equal payments, who may sign another.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>As <see cref="ARestoreRemoves"/>, by a node that is started to go back: its last block is not loaded yet then.</summary>
        private static Task ARevertAtStartRemoves(Func<Task> mined) => ARestoreRemoves(async () =>
        {
            await mined();
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            AppliedBlocks.Clear();
            Globals.LastBlock = new VerifiedXCore.Models.Block { Height = -1 };
        });

        /// <summary>The requester asks for a higher rate of its withdrawal's Bitcoin fee.</summary>
        private VfxTx Raise(VfxTx request, string vault, long feeRate) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_COIN_PIN,
            new { Function = BtcWithdrawals.FeeBumpFunction, ContractUID = vault, WithdrawalRequestHash = request.Hash, FeeRate = feeRate, Nonce = Guid.NewGuid().ToString("N") });

        private ProcessedBurnRecord ToBePaid(string burn, decimal amount) =>
            new() { BaseBurnTxHash = burn, ExitType = BurnExitType.BtcExit, Amount = amount, BtcDestination = BtcDest, BurnerAddress = HolderAddress };

        [Fact]
        public async Task AnExitIsHeld_WhereTheNodeIsStartedToGoBack()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var other = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(other.Script, 1_000_000);
            var elsewhere = await Lock(other.Uid, 0.004M);
            VaultPin? signed = null;
            await ARevertAtStartRemoves(async () =>
            {
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                await AdvanceTo(Tip + 50);
                signed = Part(burn, vault).Pins.Single();
            });
            Assert.Equal(signed!.Txid, HeldExits().Single().ExitParts.Single().Payments.Single().Txid);
            var second = HoldersExit(burn, (elsewhere, other.Uid, 0.004M));
            Assert.NotNull(MempoolEvictionUtility.SenderLimitRefusal(second));
            await Mine(second);                                                                     // another node's block has it all the same
            Assert.Contains(signed.Txid, SignedRequestCarry.PaidElsewhereRefusal(Record(burn)));
        }

        /// <summary>
        /// Two equal payments, each signed by three of five holders of whom one signed both. The first settled the other's, and the other is not confirmed yet. The one
        /// that is owed gets a new transaction on other coins: fewer than three sign it, or the vault pays three times for two.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OfTwoEqualPayments_NoThirdIsSigned_WhateverEachHolderSigned(bool theExitIsOwed)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, feeRate: theExitIsOwed ? 12 : 8);
            VaultPin? exits = null, withdrawals = null;
            var reference = BtcWithdrawals.ExitSigningReference(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitVfxHeight = Tip }, vault);
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(request);
                (exits, withdrawals) = (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault, reference, exits.Txid, exits.Inputs));
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault, request.Hash, withdrawals.Txid, withdrawals.Inputs));
            });
            var records = FrostSignedWithdrawalEvidence.GetAll();
            var (first, second) = theExitIsOwed ? (exits!, withdrawals!) : (withdrawals!, exits!);
            var (owed, other) = theExitIsOwed ? (reference, request.Hash) : (request.Hash, reference);
            await holders.Answer();
            await Deposit(script, 5_000_000);
            await Mine(theExitIsOwed ? request : exit);
            await SignAndConfirm(first);
            await Mine(theExitIsOwed ? exit : request);
            Assert.Equal(first.Txid, (theExitIsOwed ? WithdrawalRow(request, vault) : Part(burn, vault)).SettledTxid);
            var pin = (theExitIsOwed ? Part(burn, vault) : WithdrawalRow(request, vault)).Pins.Last();
            Assert.Empty(pin.Inputs.Intersect(first.Inputs.Concat(second.Inputs)));                  // all three can confirm

            async Task<List<int>> Sign()
            {
                var signs = new List<int>();
                for (var holder = 0; holder < 5; holder++)
                {
                    var store = DbContext.DB_vBTC.GetCollection<FrostSignedWithdrawalEvidence>(FrostSignedWithdrawalEvidence.CollectionName);
                    store.DeleteAll();
                    store.InsertBulk(records.Where(r => holder <= 2 && r.WithdrawalRequestHash == owed || holder >= 2 && r.WithdrawalRequestHash == other));
                    if ((await FrostStartup.CheckPriorSignedTransactionAsync(vault, owed, pin.Txid, pin.Inputs)).Ok) signs.Add(holder);
                }
                return signs;
            }
            Assert.Equal(new[] { 0, 1 }, await Sign());
            await SpentElsewhere(vault, second.Inputs);                                              // the other can confirm no more
            Assert.Equal(new[] { 0, 1, 2, 3, 4 }, await Sign());
        }

        /// <summary>
        /// Three equal withdrawals were signed for, and a rewind has them back on other coins one after another. The second one's payment settles the first, the third's the
        /// second. The third is owed the first one's, two steps away, and who signed that signs nothing else for it.
        /// </summary>
        [Fact]
        public async Task OfThreeEqualPayments_NoFourthIsSigned()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, script, requests, pins) = await EqualWithdrawalsRemoved(3, holders);
            await Mine(requests[0]);
            await SignAndConfirm(pins[1]);
            await Mine(requests[1]);
            await SignAndConfirm(pins[2]);
            Assert.Equal(new[] { pins[1].Txid, pins[2].Txid }, requests.Take(2).Select(r => WithdrawalRow(r, vault).SettledTxid));
            await Mine(requests[2]);
            var pin = WithdrawalRow(requests[2], vault).Pins.Single();
            Assert.Empty(pin.Inputs.Intersect(pins.SelectMany(p => p.Inputs)));
            var (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, requests[2].Hash, pin.Txid, pin.Inputs);
            Assert.False(signs);
            Assert.Contains(pins[0].Txid, why);
            await SignAndConfirm(pins[0]);
            if (WithdrawalRow(requests[2], vault).State != VaultWithdrawalState.Settled) await TheCarryBooks();
            Assert.Equal((VaultWithdrawalState.Settled, pins[0].Txid), (WithdrawalRow(requests[2], vault).State, WithdrawalRow(requests[2], vault).SettledTxid));
        }

        /// <summary>
        /// Two equal withdrawals were signed for; only the first is back, the second one's payment settles it, and its own confirms with nothing open. For as long as the chain
        /// takes that for a withdrawal like them who signed it signs no other for one, and takes no cancellation of one; after that it does again.
        /// </summary>
        [Fact]
        public async Task APaymentTheChainTakesForNothingAnyMore_StopsNoEqualOne()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, script, requests, pins) = await EqualWithdrawalsRemoved(2, holders);
            await Mine(requests[0]);
            await SignAndConfirm(pins[1]);
            Assert.Equal(pins[1].Txid, WithdrawalRow(requests[0], vault).SettledTxid);
            var later = Request(vault, 0.004M, feeRate: 9);
            await Mine(later);
            var pin = WithdrawalRow(later, vault).Pins.Single();
            async Task<bool> Signs() => (await FrostStartup.CheckPriorSignedTransactionAsync(vault, later.Hash, pin.Txid, pin.Inputs)).Ok;
            Assert.False(await Signs());
            Assert.True(SignedRequestCarry.MayStillPay(later.Hash, vault));

            await Apply(Tip + 1);
            BtcAttestStore.SavePayment(new VaultPaymentRow { Txid = pins[0].Txid, SmartContractUID = vault, Inputs = pins[0].Inputs, SeenAtVfxHeight = Tip, BitcoinHeight = 1 });
            Assert.False(await Signs());
            var kept = BtcAttestStore.Payment(pins[0].Txid, vault)!;
            kept.SeenAtVfxHeight = Tip - BtcAttestRules.RememberedPaymentBlocks - 1;                 // long ago
            BtcAttestStore.SavePayment(kept);
            Assert.True(await Signs());
            Assert.False(SignedRequestCarry.MayStillPay(later.Hash, vault));
        }

        /// <summary>
        /// The settled one of two may ask for more than the open one, by its share of what its vault lacked: a payment made for it pays the open one all the same, so who
        /// signed it signs no other. Of one whose amount no payment for the other reaches, nothing is asked.
        /// </summary>
        [Theory]
        [InlineData(20_000, 20_000, false)]
        [InlineData(20_000, 21_000, true)]
        public async Task AnEqualOne_IsOneTheSamePaymentCouldSettle(long share, long more, bool signs)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, script, requests, pins) = await EqualWithdrawalsRemoved(2, holders);
            await Mine(requests[0]);
            await SignAndConfirm(pins[1]);
            var settled = WithdrawalRow(requests[0], vault);
            (settled.AmountSats, settled.ShortfallShareSats) = (settled.AmountSats + more, share);
            BtcAttestStore.SaveWithdrawal(settled);
            await Mine(requests[1]);
            var pin = WithdrawalRow(requests[1], vault).Pins.Single();
            foreach (var own in FrostSignedWithdrawalEvidence.AllFor(requests[1].Hash)) FrostSignedWithdrawalEvidence.DeleteRecord(own.Id);
            Assert.Equal(signs, (await FrostStartup.CheckPriorSignedTransactionAsync(vault, requests[1].Hash, pin.Txid, pin.Inputs)).Ok);
        }

        /// <summary>
        /// Below the heights that mark what a payment settled which the chain never fixed for it: the first of two equal withdrawals was fixed and signed for before the
        /// block the node goes back to, the second after it. The second one's payment settles the first, whose own may confirm still: its signers sign no other for the second.
        /// Nor do they once Bitcoin dropped that payment's block and has it in another.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnEqualOneFixedBelowTheRewind_IsAskedFor_WhereNothingMarksTheSettledRow(bool confirmedAgain)
        {
            using var rules = new Heights().At(long.MaxValue, nameof(Globals.SignedPaymentSettlesHeight), nameof(Globals.SignedExitPaymentSettlesHeight), nameof(Globals.VaultAccountingV3Height));
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            var (one, two) = (Request(vault, 0.004M, feeRate: 20), Request(vault, 0.004M, feeRate: 17));
            await Mine(one);
            var first = WithdrawalRow(one, vault).Pins.Single();
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, one.Hash, first.Txid, first.Inputs));
            VaultPin? second = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(two);
                second = WithdrawalRow(two, vault).Pins.Single();
            });
            Assert.Empty(FrostSignedWithdrawalEvidence.LeftBehindOf(vault));
            await Deposit(script, 5_000_000);
            var before = _btc.Tip;
            await SignAndConfirm(second!);
            if (confirmedAgain)
            {
                await Reorganise(before);
                Assert.Equal(VaultWithdrawalState.Pinned, WithdrawalRow(one, vault).State);
                await SignAndConfirm(second!);
            }
            var settled = WithdrawalRow(one, vault);
            Assert.Equal(confirmedAgain, settled.Pins.Single(p => p.Txid == second!.Txid).PinnedAtVfxHeight != settled.ClosedAtVfxHeight);
            Assert.Equal((VaultWithdrawalState.Settled, second!.Txid), (settled.State, settled.SettledTxid));
            Assert.All(settled.Pins, p => Assert.Null(p.ByUnfixedPayment));
            await Mine(two);
            var pin = WithdrawalRow(two, vault).Pins.Single();
            Assert.Empty(pin.Inputs.Intersect(first.Inputs.Concat(second.Inputs)));
            var (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, two.Hash, pin.Txid, pin.Inputs);
            Assert.False(signs);
            Assert.Contains(first.Txid, why);
        }

        /// <summary>
        /// An exit from before they are signed for under their whole burn id is found by the part of it that its records name, also where it is back at a height from
        /// which the whole id names it: who signed its payment signs no other for the withdrawal whose payment settled it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnExitSignedForUnderAPartOfItsBurnsId_IsAskedForAsWell(bool backAboveTheHeight)
        {
            using var rules = new ExitRules();
            using var whole = new Heights().At(long.MaxValue, nameof(Globals.BridgeExitFullReferenceHeight));
            using var node = new Carrying(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, feeRate: 8);
            VaultPin? exits = null, withdrawals = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(request);
                (exits, withdrawals) = (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
                var reference = BtcWithdrawals.ExitSigningReference(Record(burn), vault);
                Assert.DoesNotContain(VBTCBridgeBtcExitState.NormalizeBurn(burn), reference);
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault, reference, exits.Txid, exits.Inputs));
            });
            await Deposit(script, 5_000_000);
            if (backAboveTheHeight)
            {
                for (var i = 0; i < 5; i++) await Apply(Tip + 1);
                Globals.BridgeExitFullReferenceHeight = Tip + 1;
            }
            await Mine(exit);
            Assert.Equal(backAboveTheHeight, BtcWithdrawals.NamedByWholeBurn(Record(burn)));
            await SignAndConfirm(withdrawals!);
            Assert.Equal(withdrawals!.Txid, Part(burn, vault).SettledTxid);
            await Mine(request);
            var pin = WithdrawalRow(request, vault).Pins.Last();
            Assert.Empty(pin.Inputs.Intersect(exits!.Inputs.Concat(withdrawals.Inputs)));
            var (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, request.Hash, pin.Txid, pin.Inputs);
            Assert.False(signs);
            Assert.Contains(exits.Txid, why);
        }

        /// <summary>A restore at the node's last block takes nothing away: no record is marked, not even one whose transaction the state knows nothing of, as after a restore that stopped half way.</summary>
        [Fact]
        public async Task ARestoreAtTheTip_MarksNoRecord()
        {
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            AppliedBlocks.Clear();
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, new string('a', 64), new string('b', 64), new[] { new string('c', 64) + ":0" }));
            var record = FrostSignedWithdrawalEvidence.GetAll().Single();
            record.Timestamp -= 90 * 24 * 3_600;
            Assert.True(DbContext.DB_vBTC.GetCollection<FrostSignedWithdrawalEvidence>(FrostSignedWithdrawalEvidence.CollectionName).Update(record));
            SignedRequestCarry.HoldAbove(Tip);
            Assert.Empty(FrostSignedWithdrawalEvidence.LeftBehindOf(vault));
        }

        /// <summary>One signing record that does not read stops no rewind, and the others are marked; so they are where the store lacks the first block the rewind takes away.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARewindMarksWhatItCan(bool oneDoesNotRead)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var request = Request(vault, 0.004M);
            await ARestoreRemoves(async () =>
            {
                var first = Tip + 1;
                await Mine(request);
                var pin = WithdrawalRow(request, vault).Pins.Single();
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault, request.Hash, pin.Txid, pin.Inputs));
                if (oneDoesNotRead)
                    DbContext.DB_vBTC.GetCollection(FrostSignedWithdrawalEvidence.CollectionName).Insert(new LiteDB.BsonDocument { ["ScUID"] = vault, ["Timestamp"] = "torn", ["BtcTxId"] = new LiteDB.BsonArray() });
                else
                {
                    await Apply(Tip + 1);
                    AppliedBlocks.RemoveAll(b => b.Height == first);
                }
            });
            Assert.Equal(request.Hash, Assert.Single(FrostSignedWithdrawalEvidence.LeftBehindOf(vault)).WithdrawalRequestHash);
        }

        /// <summary>
        /// A rewind marks this validator's records of the transactions it takes away, and no others: not one that was fixed below it, though it was signed for after. Asked before
        /// each signing, they are read through an index of their own; on a node that was never rewound there are none, however many payments of one address and amount it signed.
        /// </summary>
        [Fact]
        public async Task ARewindMarksTheRecords_OfWhatItTakesAway()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 1_000_000);
            var (kept, removed) = (Request(vault, 0.004M), Request(vault, 0.004M));
            await Mine(kept);
            var stays = WithdrawalRow(kept, vault).Pins.Single();
            VaultPin? goes = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(removed);
                goes = WithdrawalRow(removed, vault).Pins.Single();
                foreach (var (request, pin) in new[] { (kept, stays), (removed, goes) }) Assert.True(FrostSignedWithdrawalEvidence.Record(vault, request.Hash, pin.Txid, pin.Inputs));
                Assert.Empty(FrostSignedWithdrawalEvidence.LeftBehindOf(vault));
            });
            Assert.Equal(goes!.Txid, Assert.Single(FrostSignedWithdrawalEvidence.LeftBehindOf(vault)).BtcTxId);
            Assert.Equal(2, FrostSignedWithdrawalEvidence.GetAll().Count);
            await Mine(removed);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, removed.Hash, goes.Txid, goes.Inputs));
            Assert.Single(FrostSignedWithdrawalEvidence.LeftBehindOf(vault));                       // signed again, it is one record still
            var plan = DbContext.DB_vBTC.GetCollection(FrostSignedWithdrawalEvidence.CollectionName).Query().Where(DbQuery.EQ(FrostSignedWithdrawalEvidence.LeftChainIndexExpression, vault)).GetPlan();
            Assert.Equal("LeftChain", plan["index"]["name"].AsString);
        }

        /// <summary>
        /// What a validator signed is looked through once after each start, as an earlier version may have gone back before it, and not while the state is not whole: the record of a transaction
        /// the chain has not fixed for what it was signed for is marked, also where the chain fixed that for another. One that the chain has as it was signed is not, nor a sweep's.
        /// </summary>
        [Fact]
        public async Task WhatWasSignedBeforeAStart_IsLookedThroughOnce()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 1_000_000);
            var (request, exit) = (Request(vault, 0.004M), HoldersExit(burn, (lockId, vault, 0.004M)));
            await Mine(request);
            await Mine(exit);
            var (pin, exits, reference) = (WithdrawalRow(request, vault).Pins.Single(), Part(burn, vault).Pins.Single(), BtcWithdrawals.ExitSigningReference(Record(burn), vault));
            var (left, sweep) = (new string('a', 64), BtcWithdrawals.SweepPrefix + vault + "|g0");
            void Signed(string signedFor, string txid) => Assert.True(FrostSignedWithdrawalEvidence.Record(vault, signedFor, txid, pin.Inputs));
            foreach (var (signedFor, txid) in new[] { (request.Hash, pin.Txid), (reference, exits.Txid), (sweep, left), (request.Hash, left), (reference, pin.Txid), (left, left) }) Signed(signedFor, txid);
            IEnumerable<(string, string)> Marked() => FrostSignedWithdrawalEvidence.LeftBehindOf(vault).Select(e => (e.WithdrawalRequestHash, e.BtcTxId)).OrderBy(e => e);
            async Task<(bool Ok, string Reason)> Asked() => await FrostStartup.CheckPriorSignedTransactionAsync(vault, new string('e', 64), pin.Txid, pin.Inputs);

            SnapshotRestoreUtility.SetRestoreRunningForTests(true);
            try { Assert.Contains("not whole", Assert.Throws<InvalidOperationException>(SignedRequestCarry.NoteSignedBeforeMarks).Message); Assert.False((await Asked()).Ok); }
            finally { SnapshotRestoreUtility.SetRestoreRunningForTests(false); }
            Assert.Empty(Marked());
            Assert.True((await Asked()).Ok);
            var expected = new[] { (request.Hash, left), (reference, pin.Txid), (left, left) }.OrderBy(e => e);
            Assert.Equal(expected, Marked());
            var later = new string('d', 64);
            Signed(later, later);
            Assert.True((await Asked()).Ok);
            Assert.Equal(expected, Marked());
            SignedRequestCarry.StartedAgainForTests();
            Assert.True((await Asked()).Ok);
            Assert.Equal(expected.Append((later, later)).OrderBy(e => e), Marked());
        }

        /// <summary>
        /// A restore begins while the records are looked through, and wipes the state: what the chain had fixed is not marked for being gone from it, and the look is made again once the state is whole.
        /// </summary>
        [Fact]
        public async Task ARestoreThatBeginsDuringTheLook_EndsIt_AndMarksNothingTheChainHas()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var request = Request(vault, 0.004M);
            await Mine(request);
            var (row, left) = (WithdrawalRow(request, vault), new string('a', 64));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, left, left, new[] { left + ":0" }));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, request.Hash, row.Pins.Single().Txid, row.Pins.Single().Inputs));
            Exception? ended = null;
            var look = new System.Threading.Thread(() => { try { SignedRequestCarry.NoteSignedBeforeMarks(); } catch (Exception ex) { ended = ex; } });
            FrostSignedWithdrawalEvidence.BeforeRecordForTests = () =>                              // a record is being written, so the look waits with the first one it marks
            {
                look.Start();
                Assert.True(System.Threading.SpinWait.SpinUntil(() => look.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), 10_000));
                System.Threading.Thread.Sleep(300);
                SnapshotRestoreUtility.SetRestoreRunningForTests(true);
                Assert.True(BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Delete(row.Ref));
            };
            try { Assert.True(FrostSignedWithdrawalEvidence.Record(vault, left, left, new[] { left + ":0" })); look.Join(); }
            finally
            {
                FrostSignedWithdrawalEvidence.BeforeRecordForTests = null;
                SnapshotRestoreUtility.SetRestoreRunningForTests(false);
            }
            Assert.Equal(left, Assert.Single(FrostSignedWithdrawalEvidence.LeftBehindOf(vault)).WithdrawalRequestHash);
            Assert.Contains("not whole", Assert.IsType<InvalidOperationException>(ended).Message);
            BtcAttestStore.SaveWithdrawal(row);                                                      // the restore put it back
            var (once, twice) = (new string('b', 64), new string('c', 64));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, once, once, new[] { once + ":0" }));
            SignedRequestCarry.NoteSignedBeforeMarks();
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, twice, twice, new[] { twice + ":0" }));
            SignedRequestCarry.NoteSignedBeforeMarks();
            Assert.Equal(new[] { left, once }, FrostSignedWithdrawalEvidence.LeftBehindOf(vault).Select(e => e.WithdrawalRequestHash).OrderBy(h => h));
        }

        /// <summary>
        /// With many records the look takes seconds. The validator's start does not wait for it, nor does the mempool, whose lock a cancellation is judged under: only
        /// what goes by the marks waits, that cancellation among it, and is judged once they are made. By each way it comes in.
        /// </summary>
        [Theory]
        [InlineData("a peer's")]
        [InlineData("submitted here, signed")]
        [InlineData("this wallet's")]
        [InlineData("in any other way")]
        public async Task OnlyWhatGoesByTheMarks_WaitsForTheLook(string cancellationIs)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            await Mine(Request(vault, 0.002M));
            var request = Request(vault, 0.002M);                                                   // waits for the change of the first, so it can be cancelled
            await Mine(request);
            var cancellation = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                new { Function = "VBTCWithdrawalCancel()", ContractUID = vault, WithdrawalRequestHash = request.Hash });
            Assert.Equal(VaultWithdrawalState.Waiting, BtcWithdrawals.CancelledBy(cancellation)!.State);
            var left = new string('a', 64);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, left, left, new[] { left + ":0" }));
            var pool = TransactionData.GetPool();
            var (look, admitted, lockIsFree) = (Task.CompletedTask, false, false);
            async Task<bool> Admitted() => cancellationIs switch
            {
                "a peer's" => (await TransactionData.AdmitReceived(cancellation, pool)).Admitted,
                "submitted here, signed" => (await TransactionData.AdmitSubmitted(cancellation, async () => await TransactionValidatorService.VerifyTX(cancellation) is (false, var why) ? why : null)).Added,
                "this wallet's" => await TransactionData.AddToPool(cancellation),
                _ => MempoolEvictionUtility.TryAdmitAndInsert(cancellation, pool, out _),
            };
            var admission = new System.Threading.Thread(() => admitted = Admitted().GetAwaiter().GetResult());
            FrostSignedWithdrawalEvidence.BeforeRecordForTests = () =>                              // a record is being written, so the look waits with the first one it marks
            {
                look = FrostServer.LookThroughSigningRecords();
                admission.Start();
                Assert.True(System.Threading.SpinWait.SpinUntil(() => admission.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), 10_000));
                System.Threading.Thread.Sleep(1_000);
                lockIsFree = System.Threading.Monitor.TryEnter(MempoolEvictionUtility.AdmitLock, 5_000);
                if (lockIsFree) System.Threading.Monitor.Exit(MempoolEvictionUtility.AdmitLock);
                Assert.Equal((false, true, false), (look.IsCompleted, admission.IsAlive, admitted));
            };
            try { Assert.True(FrostSignedWithdrawalEvidence.Record(vault, left, left, new[] { left + ":0" })); }
            finally { FrostSignedWithdrawalEvidence.BeforeRecordForTests = null; admission.Join(); await look; }
            Assert.True(lockIsFree, "a cancellation waited for the look under the mempool's lock");
            Assert.True(admitted);
            Assert.Equal(left, Assert.Single(FrostSignedWithdrawalEvidence.LeftBehindOf(vault)).WithdrawalRequestHash);
        }

        /// <summary>
        /// An exit and an equal withdrawal were signed for, an earlier version went back, and the chain fixed both on the same transactions again, long after. A rewind passes over records that
        /// much older than what it takes away. So the look after a start marks them, and after the next rewind their signers sign no third, however late that was.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(7_200)]
        public async Task WhatWasFixedAgainLongAfterItWasSigned_IsMarkedBeforeTheNextRewind(int secondsAfter)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_200_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, feeRate: (int)BtcWithdrawals.ExitFeeRate);
            var raise = Raise(request, vault, 30);
            async Task<(VaultPin Exits, VaultPin Withdrawals)> Both()
            {
                foreach (var tx in new[] { exit, request, raise }) await Mine(tx);
                return (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
            }
            (VaultPin Exits, VaultPin Withdrawals) signed = default;
            await ARestoreRemoves(async () => signed = await Both());
            var reference = BtcWithdrawals.ExitSigningReference(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitVfxHeight = Tip }, vault);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, request.Hash, signed.Withdrawals.Txid, signed.Withdrawals.Inputs));
            var record = FrostSignedWithdrawalEvidence.GetAll().Single();
            (record.Timestamp, record.FirstSignedAt) = (record.Timestamp - secondsAfter, record.FirstSignedAt - secondsAfter);
            Assert.True(DbContext.DB_vBTC.GetCollection<FrostSignedWithdrawalEvidence>(FrostSignedWithdrawalEvidence.CollectionName).Update(record));

            await ARestoreRemoves(async () =>
            {
                var again = await Both();
                Assert.Equal((signed.Exits.Txid, signed.Withdrawals.Txid), (again.Exits.Txid, again.Withdrawals.Txid));
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                AppliedBlocks.Clear();
                SignedRequestCarry.StartedAgainForTests();
                SignedRequestCarry.NoteSignedBeforeMarks();
            });
            await Mine(request);
            await SignAndConfirm(signed.Exits);
            Assert.Equal(signed.Exits.Txid, WithdrawalRow(request, vault).SettledTxid);
            await Deposit(script, 450_000);
            await Mine(exit);
            var pin = Part(burn, vault).Pins.Single();
            Assert.Empty(pin.Inputs.Intersect(signed.Exits.Inputs.Concat(signed.Withdrawals.Inputs)));
            var (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, reference, pin.Txid, pin.Inputs);
            Assert.False(signs);
            Assert.Contains(signed.Withdrawals.Txid, why);
        }

        [Fact]
        public async Task ASigningRecordThatCouldNotBeUpdatedDoesNotReportSuccess()
        {
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var reference = new string('a', 64);
            var txid = new string('b', 64);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, reference, txid, null));
            FrostSignedWithdrawalEvidence.BeforeRecordForTests = () => FrostSignedWithdrawalEvidence.Delete(vault, reference);
            try { Assert.False(FrostSignedWithdrawalEvidence.Record(vault, reference, txid, null)); }
            finally { FrostSignedWithdrawalEvidence.BeforeRecordForTests = null; }
            Assert.Empty(FrostSignedWithdrawalEvidence.GetAll());
        }

        [Theory]
        [InlineData("record")]
        [InlineData("mark")]
        [InlineData("pin")]
        [InlineData("operator")]
        public async Task SigningEvidenceChangesWaitForTheLog(string write)
        {
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var reference = new string('a', 64);
            var txid = new string('b', 64);
            var coins = new[] { new string('c', 64) + ":0" };
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, reference, txid, coins));
            bool Write()
            {
                switch (write)
                {
                    case "record": return FrostSignedWithdrawalEvidence.Record(vault, reference, txid, coins.Append("other:0"));
                    case "pin": return FrostSignedWithdrawalEvidence.NotePinReleased(vault, reference, txid) == 1;
                    case "operator": return FrostSignedWithdrawalEvidence.ReleaseByOperator(vault, reference) == 1;
                    case "mark":
                        FrostSignedWithdrawalEvidence.NoteLeftBehind(0, row => row.BtcTxId == txid);
                        return true;
                    default: throw new ArgumentOutOfRangeException(nameof(write));
                }
            }
            Assert.True(await NodeShutdownTests.WaitForCommit(DbContext.DB_vBTC, () => Task.FromResult(Write())));
            var saved = Assert.Single(FrostSignedWithdrawalEvidence.GetAll());
            if (write == "record") Assert.Contains("other:0", saved.Outpoints);
            if (write == "pin") Assert.True(saved.PinReleasedAt > 0);
            if (write == "operator") Assert.True(saved.OperatorReleased);
            if (write == "mark") Assert.True(saved.LeftBehind);
        }

        [Fact]
        public async Task HoldingAnExitWaitsForTheLogBeforeRewind()
        {
            using var node = new Carrying(this);
            var (vault, lockId, burn) = await AHoldersBurn();
            await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
            var removed = AppliedBlocks.Where(b => b.Height == Tip).ToList();
            Assert.Equal(1, await NodeShutdownTests.WaitForCommit(DbContext.DB_vBTC,
                () => Task.FromResult(SignedRequestCarry.Hold(removed))));
            Assert.Single(HeldExits());
        }

        /// <summary>A share for a transaction signed before is recorded again while a rewind marks the record of the first: the mark stays, and so does what else is noted on it meanwhile.</summary>
        [Fact]
        public async Task ARecordWrittenAgainWhileARewindMarksIt_KeepsTheMark()
        {
            using var node = new Carrying(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var (signedFor, coins) = (new string('a', 64), new[] { new string('b', 64) + ":0" });
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, signedFor, signedFor, coins));
            Task? meanwhile = null;
            FrostSignedWithdrawalEvidence.BeforeRecordForTests = () =>
            {
                meanwhile = Task.Run(() =>
                {
                    FrostSignedWithdrawalEvidence.NoteLeftBehind(0, _ => true);
                    Assert.Equal(1, FrostSignedWithdrawalEvidence.NotePinReleased(vault, signedFor, signedFor));
                });
                meanwhile.Wait(500);
            };
            try { Assert.True(FrostSignedWithdrawalEvidence.Record(vault, signedFor, signedFor, coins)); }
            finally { FrostSignedWithdrawalEvidence.BeforeRecordForTests = null; }
            await meanwhile!;
            var record = Assert.Single(FrostSignedWithdrawalEvidence.GetAll());
            Assert.True(record.LeftBehind);
            Assert.True(record.PinReleasedAt > 0);
        }

        /// <summary>
        /// Withdrawals of 0.004 BTC to one address on one vault, each fixed on a coin of its own at a lower fee than the one before and signed for by this node, all removed by one rewind. The vault then
        /// gets coins that sort before theirs, so that each is fixed on others when it is back.
        /// </summary>
        private async Task<(string Vault, NBitcoin.Script Script, List<VfxTx> Requests, List<VaultPin> Signed)> EqualWithdrawalsRemoved(int count, KeyHolders holders)
        {
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            for (var i = 1; i < count; i++) await Deposit(script, 1_000_000);
            var requests = Enumerable.Range(0, count).Select(i => Request(vault, 0.004M, feeRate: 20 - 3 * i)).ToList();
            var signed = new List<VaultPin>();
            await ARestoreRemoves(async () =>
            {
                foreach (var request in requests)
                {
                    await Mine(request);
                    signed.Add(WithdrawalRow(request, vault).Pins.Single());
                    holders.SignedFor(vault, request.Hash, signed[^1]);
                }
            });
            Assert.Equal(count, signed.SelectMany(p => p.Inputs).Distinct().Count());
            await holders.Answer();
            for (var i = 0; i < count; i++) await Deposit(script, 5_000_000);
            return (vault, script, requests, signed);
        }

        /// <summary>
        /// The withdrawal is back first and is fixed on the very transaction that was signed for the exit, which settles it as its own. The exit is owed the
        /// withdrawal's payment: its signers sign nothing else for it, and their word settles the exit by it.
        /// </summary>
        [Fact]
        public async Task AnExitWhoseTransactionTheChainFixedForAnEqualWithdrawal_IsSettledByThatOnesPayment()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_200_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, feeRate: (int)BtcWithdrawals.ExitFeeRate);
            VaultPin? exits = null, withdrawals = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(request);
                await Mine(Raise(request, vault, 30));
                (exits, withdrawals) = (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
                holders.SignedFor(vault, request.Hash, withdrawals);
            });
            Assert.Empty(exits!.Inputs.Intersect(withdrawals!.Inputs));
            var reference = BtcWithdrawals.ExitSigningReference(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitVfxHeight = Tip }, vault);
            await holders.Answer();
            await Mine(request);
            Assert.Equal(exits.Txid, WithdrawalRow(request, vault).Pins.Single().Txid);
            await SignAndConfirm(exits);
            Assert.Equal((VaultWithdrawalState.Settled, exits.Txid), (WithdrawalRow(request, vault).State, WithdrawalRow(request, vault).SettledTxid));
            await Deposit(script, 450_000);
            await Mine(exit);
            var pin = Part(burn, vault).Pins.Single();
            Assert.Empty(pin.Inputs.Intersect(withdrawals.Inputs));
            var (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, reference, pin.Txid, pin.Inputs);
            Assert.False(signs);
            Assert.Contains(withdrawals.Txid, why);

            await SignAndConfirm(withdrawals);
            if (Part(burn, vault).State != VaultWithdrawalState.Settled) await TheCarryBooks();
            Assert.Equal((VaultWithdrawalState.Settled, withdrawals.Txid), (Part(burn, vault).State, Part(burn, vault).SettledTxid));
            Assert.True(Record(burn).IsComplete);
            await NothingMoreToBook();
            await TheBurnIsSpent(burn, lockId);
        }

        /// <summary>
        /// As above, each signed by three of five holders of whom one signed both, and all of them went back on an earlier version, which marked none of their records. Updated since,
        /// they look through what they signed before they give a share: fewer than three sign another for the exit while the withdrawal's payment may confirm. Below the height
        /// some may run that version still and say nothing of what they signed: there, who signed the payment that was taken for the withdrawal signs no other, as before.
        /// </summary>
        [Theory]
        [InlineData(true, new[] { 0, 1 }, new[] { 0, 1, 2, 3, 4 })]
        [InlineData(false, new int[0], new[] { 3, 4 })]
        public async Task WhereAnEarlierVersionWentBack_NoThirdIsSignedOfTwoEqualPayments(bool fromTheHeight, int[] sign, int[] signOnceTheOtherCannotConfirm)
        {
            using var rules = new ExitRules(fromTheHeight ? 1 : long.MaxValue);
            using var node = new Carrying(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_200_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, feeRate: (int)BtcWithdrawals.ExitFeeRate);
            VaultPin? exits = null, withdrawals = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(request);
                await Mine(Raise(request, vault, 30));
                (exits, withdrawals) = (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
            });
            var reference = BtcWithdrawals.ExitSigningReference(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitVfxHeight = Tip }, vault);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, reference, exits!.Txid, exits.Inputs));
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, request.Hash, withdrawals!.Txid, withdrawals.Inputs));
            var store = DbContext.DB_vBTC.GetCollection(FrostSignedWithdrawalEvidence.CollectionName);
            var records = store.FindAll().ToList();
            foreach (var record in records) Assert.True(record.Remove(nameof(FrostSignedWithdrawalEvidence.LeftBehind)));

            await Mine(request);
            await SignAndConfirm(exits);
            Assert.Equal((VaultWithdrawalState.Settled, exits.Txid), (WithdrawalRow(request, vault).State, WithdrawalRow(request, vault).SettledTxid));
            await Deposit(script, 450_000);
            await Mine(exit);
            var pin = Part(burn, vault).Pins.Single();
            Assert.Empty(pin.Inputs.Intersect(exits.Inputs.Concat(withdrawals.Inputs)));             // all three can confirm

            async Task<List<int>> Sign()
            {
                var signs = new List<int>();
                for (var holder = 0; holder < 5; holder++)
                {
                    store.DeleteAll();
                    SignedRequestCarry.StartedAgainForTests();
                    store.InsertBulk(records.Where(r => holder <= 2 && r["BtcTxId"].AsString == exits.Txid || holder >= 2 && r["BtcTxId"].AsString == withdrawals.Txid));
                    if ((await FrostStartup.CheckPriorSignedTransactionAsync(vault, reference, pin.Txid, pin.Inputs)).Ok) signs.Add(holder);
                }
                return signs;
            }
            Assert.Equal(sign, await Sign());
            await SpentElsewhere(vault, withdrawals.Inputs);                                         // the other can confirm no more
            Assert.Equal(signOnceTheOtherCannotConfirm, await Sign());
        }

        /// <summary>
        /// Two burns of one amount to one address. The first one's exit is removed, and the second's takes its lock and coin: the very same transaction, which
        /// settles the second. The first waits for its vault, where a payment signed for the second may be owed to it; given a new lock there it is
        /// signed for by who signed that transaction, and after the time such a payment is booked in it is free to be made anywhere.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABurnWhosePaymentPaidAnEqualOne_IsPaidOnItsVault_OrInTheEndOnAnother(bool itsVaultHasALockAgain)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 1_000_000);
            var other = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(other.Script, 1_000_000);
            var elsewhere = await Lock(other.Uid, 0.004M);
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                signed = Part(burn, vault).Pins.Single();
            });
            var reference = BtcWithdrawals.ExitSigningReference(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitVfxHeight = Tip }, vault);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault, reference, signed!.Txid, signed.Inputs));
            var equal = NewBurn();
            AttestHoldersBurn(equal);
            await Mine(HoldersExit(equal, (lockId, vault, 0.004M)));
            Assert.Equal(signed.Txid, Part(equal, vault).Pins.Single().Txid);
            await SignAndConfirm(signed);
            Assert.True(Record(equal).IsComplete);

            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Single(HeldExits());
            Assert.True(WaitsForItsVaults(ToBePaid(burn, 0.004M), null, out var plan));
            var made = HoldersExit(burn, (elsewhere, other.Uid, 0.004M));
            Assert.NotNull(MempoolEvictionUtility.SenderLimitRefusal(made));
            if (itsVaultHasALockAgain)
            {
                var again = await Lock(vault, 0.004M);
                Assert.False(WaitsForItsVaults(ToBePaid(burn, 0.004M), null, out plan));
                Assert.Equal((again, vault, 0.004M), (plan!.Single().LockId, plan!.Single().SmartContractUID, plan!.Single().UnlockAmount));
                await Mine(HoldersExit(burn, (again, vault, 0.004M)));
                var pin = Part(burn, vault).Pins.Single();
                Assert.NotEqual(signed.Txid, pin.Txid);
                var (signs, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, reference, pin.Txid, pin.Inputs);
                Assert.True(signs, why);
                await SignAndConfirm(pin);
                Assert.True(Record(burn).IsComplete);
            }
            else
            {
                var settled = Part(equal, vault);
                settled.LastModifiedHeight = Tip - BtcAttestRules.RememberedPaymentBlocks;            // long ago
                Assert.True(BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Update(settled));
                Assert.False(WaitsForItsVaults(ToBePaid(burn, 0.004M), null, out plan));
                Assert.Null(plan);
                Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(made));
                await Mine(made);
                Assert.Null(SignedRequestCarry.PaidElsewhereRefusal(Record(burn)));
            }
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Empty(HeldExits());
        }

        /// <summary>
        /// An exit on two vaults is removed. Another burn's exit draws the first one's lock and spends its coin, so that part's payment can never confirm; the second
        /// part's has. The exit is made again with the second part as it was, and the rest of a third vault.
        /// </summary>
        [Fact]
        public async Task TheRestOfAnExit_ThatNoSignedPaymentCanPay_IsAskedOfAnotherVault()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M, Signers);
            var third = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(third.Script, 1_000_000);
            var thirdLock = await Lock(third.Uid, 0.004M);
            var (firstLock, secondLock) = (AllocationsIn(exit).Single(a => a.SmartContractUID == vault).LockId, AllocationsIn(exit).Single(a => a.SmartContractUID == second.Uid).LockId);
            VaultPin? one = null, two = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                (one, two) = (Part(burn, vault).Pins.Single(), Part(burn, second.Uid).Pins.Single());
            });
            var otherBurn = NewBurn();
            AttestHoldersBurn(otherBurn);
            await Mine(Control(otherBurn, BtcWithdrawals.RateAction, 40));                          // so that its transaction is another one
            await Mine(HoldersExit(otherBurn, (firstLock, vault, 0.004M)));
            await SignAndConfirm(Part(otherBurn, vault).Pins.Last());
            await SignAndConfirm(two!);
            Assert.NotEqual(one!.Txid, BtcAttestStore.CoinsAt(one.Inputs).Values.Single().SpentByTxid);
            await SignedRequestCarry.ResubmitDueAsync();

            Assert.Equal(new Dictionary<string, long> { [second.Uid] = 400_000 }, SignedRequestCarry.ExitPartsToKeep(burn));
            Assert.False(WaitsForItsVaults(ToBePaid(burn, 0.008M), null, out var plan));
            Assert.Equal(new[] { (secondLock, 0.004M), (thirdLock, 0.004M) }.OrderBy(a => a.Item1), plan!.Select(a => (a.LockId, a.UnlockAmount)).OrderBy(a => a.LockId));
            Assert.True(WaitsForItsVaults(ToBePaid(burn, 0.008M), new HashSet<string> { third.Uid }, out _));
            var made = HoldersExit(burn, (secondLock, second.Uid, 0.004M), (thirdLock, third.Uid, 0.004M));
            Assert.Null(MempoolEvictionUtility.SenderLimitRefusal(made));
            await Mine(made);
            Assert.Null(SignedRequestCarry.PaidElsewhereRefusal(Record(burn)));
        }

        /// <summary>The answer of a validator of this chain that is asked to vouch on Base for a refund of the burn.</summary>
        private async Task<(bool Ok, string? Why)> VouchesFor(VBTCBridgeRefundState refund, long burnSats)
        {
            var validator = NewKey();
            AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
            const string configured = "0x09096c6eBf35F0aDAEeC02D06a0dE77E790F132D";
            var prior = (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress, BaseBridgeService.BurnEventsForTests);
            BaseBridgeService.BurnEventsForTests = (id, vfx) => !vfx ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = burnSats, Destination = BtcDest, Burner = HolderAddress }, "") : (false, null, "none");
            (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress) = (validator.Address, true, false, false, configured);
            try
            {
                for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);
                var (ok, _, why) = await BaseBridgeAttestationService.HandleRefundAttestationRequestAsync(new RefundAttestationRequest
                    { RefundId = refund.RefundId, To = refund.BaseBurner, AmountSats = refund.AmountSats, ChainId = Globals.BaseEvmChainId, ContractAddress = configured, MessageVersion = VbtcbTypedData.MessageVersion });
                return (ok, why);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress, BaseBridgeService.BurnEventsForTests) = prior;
            }
        }

        /// <summary>A block has the exit's cancellation and the burn's refund all the same. No validator vouches for that on Base until the payment that may be signed can confirm no more.</summary>
        [Fact]
        public async Task ARefundOfABurn_IsNotVouchedForOnBase_WhileAPaymentOfItMayConfirm()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, _, _, _, burn, _, signed) = await AnExitRemoved(keyHolders: Signers);
            await Mine(Control(burn, BtcWithdrawals.CancelAction));
            await Mine(Refund(burn, 400_000, HolderAddress, VBTCBridgeRefundState.HolderCancelledReason));
            await SignedRequestCarry.ResubmitDueAsync();
            var refund = VBTCBridgeRefundState.Get(burn)!;
            var (ok, why) = await VouchesFor(refund, 400_000);
            Assert.False(ok);
            Assert.Contains(signed.Txid, why);
            await SpentElsewhere(vault, signed.Inputs);
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Empty(HeldExits());
            (ok, why) = await VouchesFor(refund, 400_000);
            Assert.True(ok, why);
        }

        /// <summary>
        /// Of an exit on two vaults that is back, one part waits for coins and the other is paid: the chain refunds the first after its wait. It may be signed for from
        /// before the rewind, so no validator vouches for that part on Base while that payment may confirm, though the exit is complete here.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefundOfAnExitsPart_IsNotVouchedForOnBase_WhileAPaymentOfItMayConfirm(bool itConfirms)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M, Signers);
            VaultPin? one = null, two = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                (one, two) = (Part(burn, vault).Pins.Last(), Part(burn, second.Uid).Pins.Last());
            });
            var other = await Mine(Request(second.Uid, 0.0058M));                                   // takes the second vault's only coin
            await Mine(exit);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, second.Uid).State);
            await SignAndConfirm(one!);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault).State);
            await AdvanceTo(Looks(Tip + BtcAttestRules.HeldForBookingBlocks + 1));
            var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, second.Uid))!;
            Assert.Equal((400_000L, VaultWithdrawalState.Void), (refund.AmountSats, Part(burn, second.Uid).State));
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Single(HeldExits());
            var (ok, why) = await VouchesFor(refund, 800_000);
            Assert.False(ok);
            Assert.Contains(two!.Txid, why);
            await SignAndConfirm(itConfirms ? two : WithdrawalRow(other, second.Uid).Pins.Last());
            await SignedRequestCarry.ResubmitDueAsync();
            Assert.Equal(itConfirms ? 1 : 0, HeldExits().Count);
            (ok, why) = await VouchesFor(refund, 800_000);
            Assert.True(ok == !itConfirms, why);
        }

        /// <summary>
        /// An exit on two vaults was signed for and removed; a node that held nothing makes it again on the first and a third. The first part is paid, the third vault has no coin
        /// and its part is refunded. The payment on the second vault may confirm, and pays the burn what that part was to: no validator that holds it vouches for the part.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefundOfAPartOnAnotherVault_IsNotVouchedForOnBase_WhileThePaymentInItsPlaceMayConfirm(bool itConfirms)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (vault, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M, Signers);
            var third = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(third.Script, 1_000_000);
            var thirdLock = await Lock(third.Uid, 0.004M);
            var firstLock = AllocationsIn(exit).Single(a => a.SmartContractUID == vault).LockId;
            VaultPin? one = null, two = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                (one, two) = (Part(burn, vault).Pins.Last(), Part(burn, second.Uid).Pins.Last());
            });
            await Mine(Request(third.Uid, 0.0058M));                                                // takes the third vault's only coin
            await Mine(HoldersExit(burn, (firstLock, vault, 0.004M), (thirdLock, third.Uid, 0.004M)));
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, third.Uid).State);
            await SignAndConfirm(one!);
            await AdvanceTo(Looks(Tip + BtcAttestRules.HeldForBookingBlocks + 1));
            var refund = VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, third.Uid))!;
            Assert.Equal((400_000L, VaultWithdrawalState.Void), (refund.AmountSats, Part(burn, third.Uid).State));
            await SignedRequestCarry.ResubmitDueAsync();
            var (ok, why) = await VouchesFor(refund, 800_000);
            Assert.False(ok);
            Assert.Contains(two!.Txid, why);
            if (itConfirms) await SignAndConfirm(two); else await SpentElsewhere(second.Uid, two.Inputs);
            await SignedRequestCarry.ResubmitDueAsync();
            (ok, why) = await VouchesFor(refund, 800_000);
            Assert.True(ok == !itConfirms, why);
        }

        /// <summary>The exit cannot go back as it was signed: a caster that follows its burn no more takes it up again, to make the exit by a new round.</summary>
        [Fact]
        public async Task ABurnWhoseExitCannotGoBackAsItWas_IsTakenUpAgain()
        {
            var (prior, burn) = (Globals.IsBlockCaster, "");
            try
            {
                using var rules = new ExitRules();
                using var node = new Carrying(this);
                (_, _, _, _, burn, _, _) = await AnExitRemoved(age: 7_200);
                Globals.IsBlockCaster = false;
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.False(TrackedBurns.ContainsKey(burn));
                Globals.IsBlockCaster = true;
                await SignedRequestCarry.ResubmitDueAsync();
                var record = TrackedBurns[burn];
                Assert.Equal((BurnExitType.BtcExit, 0.004M, BtcDest, HolderAddress.ToLowerInvariant()), (record.ExitType, record.Amount, record.BtcDestination, record.BurnerAddress.ToLowerInvariant()));
                Assert.Single(HeldExits());
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                Globals.IsBlockCaster = prior;
            }
        }
    }
}
