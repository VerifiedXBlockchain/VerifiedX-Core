using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A question that takes a pass over the contracts on chain (the list of vaults, the vaults of an address, the vault that carries
    /// a key share's key) costs this node no more than a set amount, however many contracts there are and whatever is in them. The
    /// clock is the test's: it goes on by <see cref="ReadMs"/> each time a contract's code is run, and by <see cref="RowMs"/> for each row read.
    /// </summary>
    public partial class PassesOverContractsTests : MembershipChainTestBase
    {
        private const int ReadMs = 200, RowMs = 1;
        private const int OneMore = 2 * ReadMs + ChangeOrder.RowsAQuery * RowMs; // what was begun within a limit: a query, and a contract read twice (is it a vault, and which)
        private const int MostMsAnAddress = 3 * (VBTCChainView.PassShare.MostMs + OneMore); // a share for each of its two lists, and one for the code
        private const string Me = "xValidatorMe";

        private readonly (long, long, long, long, long, long) _prior = (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight, Globals.VaultLedgerHeight, Globals.StoredReadBudgetHeight, Globals.BitcoinAttestationHeight);
        private readonly (Func<long>, Func<long>, Func<long>) _priorClocks = (VBTCChainView.PassShare.ClockMs, VaultKeyDirectory.ClockMs, VBTCService.DecompileClockMs);
        private readonly ConcurrentDictionary<string, int> _reads = new();
        private readonly HashSet<string> _failing = new();
        private readonly long _applied = StateData.StateAppliedThrough;
        private long _now = 1_000_000;

        public PassesOverContractsTests()
        {
            (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight) = (long.MaxValue, 1, 1);
            SmartContractMain.ForgetRefusedReads();
            FrostKeyShareBinding.ResetForTests();
            VBTCService.BackfillWorkedMs = 0;
            VBTCChainView.PassShare.ClockMs = VaultKeyDirectory.ClockMs = VBTCService.DecompileClockMs = () => Interlocked.Read(ref _now);
            ChangeOrder.RowReadForTests = () => Interlocked.Add(ref _now, RowMs);
            SmartContractMain.DecompileForTests = body =>
            {
                _reads.AddOrUpdate(body, 1, (_, n) => n + 1);
                Interlocked.Add(ref _now, ReadMs);
                lock (_failing) if (_failing.Contains(body)) throw new InvalidOperationException("the code failed");
            };
        }

        public override void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            ChangeOrder.RowReadForTests = null;
            VBTCChainView.PassShare.MostChars = 8_000_000;
            StateData.NoteStateAppliedThrough(_applied);
            (VBTCChainView.PassShare.ClockMs, VaultKeyDirectory.ClockMs, VBTCService.DecompileClockMs) = _priorClocks;
            (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight, Globals.VaultLedgerHeight, Globals.StoredReadBudgetHeight, Globals.BitcoinAttestationHeight) = _prior;
            FrostKeyShareBinding.ResetForTests();
            SmartContractMain.ForgetRefusedReads();
            base.Dispose();
        }

        private static int _uids;
        private static string NewUid() => $"0f{Interlocked.Increment(ref _uids):x30}:{TimeUtil.GetTime()}";
        private static string Key(char c) => "02" + new string(c, 64);

        private int Reads => _reads.Values.Sum();
        /// <summary>How far the test's clock went on while <paramref name="work"/> ran.</summary>
        private async Task<(T Result, int Ms)> Timed<T>(Func<Task<T>> work)
        {
            var from = Interlocked.Read(ref _now);
            var result = await work();
            return (result, (int)(Interlocked.Read(ref _now) - from));
        }
        private (T Result, int Ms) Timed<T>(Func<T> work) => Timed(() => Task.FromResult(work())).GetAwaiter().GetResult();

        private static string Stored(string body, string uid, string owner, string? holder = null)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = owner, OwnerAddress = owner,
                SCStateTreiTokenizationTXes = holder == null ? null
                    : new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = holder, Amount = 1M } },
            });
            return uid;
        }

        private static string StoredVault(string owner, string? holder = null, string? groupKey = null, string? deposit = null, bool repeatNames = false)
        {
            var uid = NewUid();
            return Stored(VbtcTestContracts.VaultContractData(uid, owner, deposit ?? "bc1q" + uid[..32].PadLeft(38, '4'), groupKey ?? "02" + uid[..32] + uid[..32],
                snapshot: repeatNames ? Enumerable.Repeat(owner, FrostDkgAttestation.MaxParticipants + 1) : null), uid, owner, holder);
        }

        /// <summary>Contracts that read as no vault without being run, last changed at <paramref name="height"/>.</summary>
        private static void Junk(int count, string owner, long height, bool withLedger = false) =>
            SmartContractStateTrei.GetSCST().InsertBulk(Enumerable.Range(0, count).Select(_ => new SmartContractStateTrei
            {
                SmartContractUID = NewUid(), ContractData = "c", MinterAddress = owner, OwnerAddress = owner, LastModifiedHeight = height,
                SCStateTreiTokenizationTXes = withLedger ? new List<SmartContractStateTreiTokenizationTX>() : null,
            }));

        private static string BodyOf(string uid) => SmartContractStateTrei.GetSmartContractHeader(uid)!.ContractData!;

        /// <summary>An ordinary contract whose code is no other's (a name of its own).</summary>
        private static string StoredNft(string owner)
        {
            var uid = NewUid();
            return Stored(VbtcTestContracts.BuildContractData(uid, owner, null, "Picture"), uid, owner);
        }

        private static string StoredFailing(string owner)
        {
            var uid = NewUid();
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.VaultContractData(uid, owner, "bc1q" + uid[..32].PadLeft(38, '4')));
            var broken = source.Replace("function GetNFTFeatures()", "function GetNFTFeaturesX()");
            Assert.NotEqual(source, broken);
            return Stored(NEW29_ContractCodeTests.Body(broken), uid, owner);
        }

        private static void Watched(string uid, string? groupKey = null) => BtcAttestStore.SaveScript(new VaultDepositScriptRow
        {
            ScriptHex = uid[..32], SmartContractUID = uid, KeyUID = uid, DepositAddress = "bc1q" + uid[..32].PadLeft(38, '4'), Holders = new List<string>(), MinSigners = 1, CreatedAtVfxHeight = 1, GroupKeyHex = groupKey,
        });

        private static FrostValidatorKeyStore Share(string groupKey, string? filedUnder = null)
        {
            filedUnder ??= Guid.NewGuid().ToString();
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore { SmartContractUID = filedUnder, ValidatorAddress = Me, KeyPackage = "share-of-" + groupKey, PubkeyPackage = "p", GroupPublicKey = groupKey }));
            return FrostValidatorKeyStore.GetKeyPackage(filedUnder, Me)!;
        }

        // ── The list of vaults (GetContractList) ────────────────────────────────────────────────────────────────

        private async Task<(List<string> Vaults, int Answers)> WholeList(string? address, int mostMsAnAnswer)
        {
            var (vaults, answers, after) = (new List<string>(), 0, (string?)null);
            while (true)
            {
                var (text, ms) = await Timed(() => new VBTCController().GetContractList(address, after));
                var answer = JObject.Parse(text);
                Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
                Assert.InRange(ms, 0, mostMsAnAnswer);
                answers++;
                vaults.AddRange(answer["Contracts"]!.Select(c => (string)c["SmartContractUID"]!));
                if ((bool)answer["Complete"]!) { Assert.Equal(JTokenType.Null, answer["Next"]!.Type); return (vaults, answers); }
                Assert.NotEqual(after, (string?)answer["Next"]);
                Assert.True(answers < 50);
                after = (string)answer["Next"]!;
                Assert.Contains($"after={after}", (string)answer["Message"]!);
            }
        }

        [Fact]
        public async Task TheListOfVaults_ReadsNoMoreThanItsShareAnAnswer_AndGoesOnFromThere()
        {
            await Start();
            var owner = Casters[0].Address;
            var (vaults, others) = (new List<string>(), new List<string>());
            for (var i = 0; i < 12; i++)
            {
                others.Add(StoredNft(owner));
                vaults.Add(StoredVault(owner));
                others.Add(StoredFailing(owner));
            }
            var most = VBTCChainView.PassShare.MostMs + OneMore;

            var (listed, answers) = await WholeList(null, most);
            Assert.Equal(vaults, listed.Where(vaults.Contains));          // each once, in the order they were made
            Assert.Empty(listed.Intersect(others));
            Assert.True(answers > 5, $"{answers} answers");
            Assert.Equal(2, _reads[BodyOf(vaults[0])]);

            // What was read is kept: only the code that fails is run again, and a caller without an address says nothing of it.
            var again = Reads;
            var (second, fewer) = await WholeList(null, most);
            Assert.Equal(listed, second);
            Assert.Equal(12, Reads - again);
            Assert.True(fewer < answers);
        }

        [Fact]
        public async Task TheListOfAnOwnersVaults_ReadsNoOtherContract()
        {
            await Start();
            var (owner, other) = (Casters[0].Address, Casters[1].Address);
            var (mine, theirs) = (new List<string>(), new List<string>());
            for (var i = 0; i < 4; i++)
            {
                mine.Add(StoredVault(owner));
                theirs.Add(StoredVault(other));
                theirs.Add(StoredVault(owner.ToLowerInvariant())); // the store compares without regard to case
            }
            Assert.NotEqual(owner, owner.ToLowerInvariant());
            var (listed, answers) = await WholeList(owner, VBTCChainView.PassShare.MostMs + OneMore);
            Assert.Equal(mine, listed);
            Assert.True(answers > 1);
            Assert.All(theirs, uid => Assert.False(_reads.ContainsKey(BodyOf(uid))));
        }

        /// <summary>An answer that found none of the owner's own among the rows it read says where to go on all the same.</summary>
        [Fact]
        public async Task TheListOfAnOwnersVaults_GoesOnPastOthersThatSortAmongThem_AndTakesNoOtherListsNext()
        {
            await Start();
            var owner = Casters[0].Address;
            Junk(2_500, owner.ToLowerInvariant(), 1);
            var mine = StoredVault(owner);
            var (listed, answers) = await WholeList(owner, VBTCChainView.PassShare.MostMs + OneMore);
            Assert.Equal(mine, Assert.Single(listed));
            Assert.InRange(answers, 2, 4);

            Junk(1_500, owner, 1);
            var next = (string)JObject.Parse(await new VBTCController().GetContractList(owner))["Next"]!;
            foreach (var (address, after) in new[] { (Casters[1].Address, next), (owner, "zz"), (owner, "7"), ((string?)null, next), (null, "-1") })
                Assert.Contains("after is not the Next", (string)JObject.Parse(await new VBTCController().GetContractList(address, after))["Message"]!);
        }

        /// <summary>An answer gives so much text at most, whatever the vaults' owners wrote into them.</summary>
        [Fact]
        public async Task TheListOfVaults_GivesNoMoreTextThanItsShareAnAnswer()
        {
            await Start();
            var vaults = Enumerable.Range(0, 9).Select(_ => StoredVault(Casters[0].Address)).ToList();
            await WholeList(null, int.MaxValue);                                       // (their code is read now, so an answer has time for all)
            Assert.Equal(1, (await WholeList(null, int.MaxValue)).Answers);
            VBTCChainView.PassShare.MostChars = 3_500;                                 // each counts as 1,000 and its own text
            var (listed, answers) = await WholeList(null, int.MaxValue);
            Assert.Equal(vaults, listed.Where(vaults.Contains));
            Assert.InRange(answers, 3, 10);
        }

        /// <summary>One query of a pass takes a few contracts, and fewer when they are slow to read.</summary>
        [Fact]
        public async Task APass_ReadsNoFurtherThanItIsAskedTo()
        {
            await Start();
            Junk(500, "xManyOwner", 1, withLedger: true);
            foreach (var pass in new Action[] { () => SmartContractStateTrei.HeadersAfter(0).First(), () => SmartContractStateTrei.OwnedByChange("xManyOwner", "").First(), () => SmartContractStateTrei.WithLedgerByChange("").First() })
                foreach (var (slowMs, most) in new[] { (0, ChangeOrder.RowsAQuery), (ChangeOrder.QueryMs, 2) })
                {
                    var rows = 0;
                    ChangeOrder.RowReadForTests = () => { rows++; Thread.Sleep(slowMs); };
                    pass();
                    Assert.InRange(rows, 1, most);
                }
        }

        // ── What an address owns or holds (GetAllVBTCBalances, the transfer and withdrawal plans) ───────────────

        private static async Task<JObject> Balances(string address, string? after = null)
        {
            var answer = JObject.Parse(await new VBTCController().GetAllVBTCBalances(address, after));
            Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
            return answer;
        }
        private static void MoveLedgers()
        {
            Globals.VaultLedgerHeight = Tip + 1;
            Assert.True(VaultLedgerStore.MoveAll(Tip + 1) > 0);
        }
        private static List<string> Listed(JObject balances) => balances["Contracts"]!.Select(c => (string)c["SmartContractUID"]!).ToList();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatAnAddressHolds_IsFoundWithoutReadingAnyOtherContract(bool ledgerMoved)
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            var others = Enumerable.Range(0, 5).SelectMany(_ => new[] { StoredVault(owner), StoredNft(owner) }).ToList();
            var held = StoredVault(owner, holder);
            others.Add(StoredVault(owner, Casters[2].Address));
            var owned = StoredVault(holder);
            if (ledgerMoved) MoveLedgers();
            Assert.Equal(ledgerMoved, VaultLedgerStore.MovedInThisState());

            var balances = await Balances(holder);
            Assert.True((bool)balances["Complete"]!);
            Assert.Equal(new[] { held, owned }.OrderBy(u => u), Listed(balances).OrderBy(u => u));
            Assert.Equal(1M, (decimal)balances["Contracts"]!.Single(c => (string)c["SmartContractUID"]! == held)["Balance"]!);
            var plan = await VBTCService.BuildTransferAllocationPlan(holder, 0.5M);
            Assert.True(plan.Ok, plan.Error);
            Assert.Equal(held, Assert.Single(plan.Allocations).SCUID);
            var withdrawal = await VBTCService.BuildWithdrawalAllocationPlan(holder, 0.5M);
            Assert.True(withdrawal.Ok, withdrawal.Error);
            Assert.Equal(held, Assert.Single(withdrawal.Allocations).SCUID);
            Assert.All(others, uid => Assert.False(_reads.ContainsKey(BodyOf(uid))));
        }

        /// <summary>
        /// The ledgers move one contract after another, and a move that was cut short goes on at the next block. In between, balances and
        /// plans have every vault an address holds, those that have moved and those that have not.
        /// </summary>
        [Fact]
        public async Task WhileTheLedgersAreMoved_EveryVaultAnAddressHolds_IsFound()
        {
            await Start();
            var holder = Casters[1].Address;
            var held = Enumerable.Range(0, 3).Select(_ => StoredVault(Casters[0].Address, holder)).ToList();
            var failedAt = StateData.BlockStartFailedAtHeight;
            async Task AllAreFound()
            {
                var balances = await Balances(holder);
                Assert.True((bool)balances["Complete"]!);
                Assert.Equal(held.OrderBy(u => u), Listed(balances).OrderBy(u => u));
                var transfer = await VBTCService.BuildTransferAllocationPlan(holder, 3M);
                Assert.True(transfer.Ok, transfer.Error);
                var withdrawal = await VBTCService.BuildWithdrawalAllocationPlan(holder, 3M);
                Assert.True(withdrawal.Ok, withdrawal.Error);
            }
            Task<bool> ABlock() => StateData.UpdateTreis(new Models.Block { Height = Tip + 1, Hash = "moves", StateRoot = "r", Timestamp = TimeUtil.GetTime(), Transactions = new List<Models.Transaction>() });
            try
            {
                await AllAreFound();
                Globals.VaultLedgerHeight = Tip + 1;
                SmartContractStateTrei.HeaderReadForTests = uid => { if (uid == held[1]) throw new System.IO.IOException("the disk"); };
                try { await ABlock(); }
                finally { SmartContractStateTrei.HeaderReadForTests = null; }
                Assert.Equal(new[] { true, false, false }, held.Select(uid => SmartContractStateTrei.GetSmartContractState(uid)!.LedgerMoved == true));
                Assert.False(VaultLedgerStore.MovedInThisState());
                await AllAreFound();

                await ABlock();
                Assert.True(VaultLedgerStore.MovedInThisState());
                await AllAreFound();
            }
            finally { StateData.BlockStartFailedAtHeight = failedAt; }
        }

        /// <summary>Contracts anyone sends an address are read a few an answer, and never before the vaults the chain watches.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ContractsSentToAnAddress_CostAnAnswerNoMoreThanItsShare_AndKeepNoVaultFromBeingFound(bool ledgerMoved)
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            for (var i = 0; i < 16; i++) StoredNft(holder);
            var unwatched = StoredVault(owner, holder);
            var watched = StoredVault(owner, holder);
            Watched(watched);
            if (ledgerMoved) MoveLedgers();

            // Nothing of a watched vault's code is needed, and it is there however much is unread.
            Assert.Contains(watched, VBTCChainView.VaultsFor(holder, out var complete));
            Assert.False(complete);
            Assert.False(_reads.ContainsKey(BodyOf(watched)));

            var (first, ms) = await Timed(() => Balances(holder));
            Assert.InRange(ms, ReadMs, MostMsAnAddress);
            Assert.False((bool)first["Complete"]!);
            Assert.Contains("ask again", (string)first["Message"]!);
            Assert.Contains(watched, Listed(first));

            // A plan it covers is made; one it does not says that not everything was read, not that the balance is too low.
            var plan = await VBTCService.BuildTransferAllocationPlan(holder, 1M);
            Assert.True(plan.Ok, plan.Error);
            Assert.Contains(Assert.Single(plan.Allocations).SCUID, new[] { unwatched, watched });

            var answers = 0;
            JObject last;
            do
            {
                (last, ms) = await Timed(() => Balances(holder));
                Assert.InRange(ms, 0, MostMsAnAddress);
                Assert.True(++answers < 20);
            } while (!(bool)last["Complete"]!);
            Assert.Equal(new[] { unwatched, watched }.OrderBy(u => u), Listed(last).OrderBy(u => u));
            plan = await VBTCService.BuildTransferAllocationPlan(holder, 2M);
            Assert.True(plan.Ok, plan.Error);
            Assert.Equal(2, plan.Allocations.Count);
        }

        [Fact]
        public async Task APlanThatFoundTooLittle_SaysThatNotEveryContractWasRead()
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            for (var i = 0; i < 24; i++) { var uid = NewUid(); Stored(VbtcTestContracts.BuildContractData(uid, owner, null, "Picture"), uid, owner, holder); }
            StateData.NoteStateAppliedThrough(Tip + 1);
            StoredVault(owner, holder);
            foreach (var (ok, error) in new[] { await Transfer(), await Withdrawal() })
            {
                Assert.False(ok);
                Assert.Contains("has not read every contract of the address yet", error);
            }
            while (!(bool)(await Balances(holder))["Complete"]!) { }
            Assert.DoesNotContain("has not read", (await VBTCService.BuildTransferAllocationPlan(holder, 5M)).Error);

            async Task<(bool, string)> Transfer() { var p = await VBTCService.BuildTransferAllocationPlan(holder, 1M); return (p.Ok, p.Error); }
            async Task<(bool, string)> Withdrawal() { var p = await VBTCService.BuildWithdrawalAllocationPlan(holder, 1M); return (p.Ok, p.Error); }
        }

        /// <summary>The lookups run on their indexes, and an owner or a holder that is no address, too long or of other characters, is written as before and found under no one.</summary>
        [Fact]
        public async Task AnOwnerOrHolderOfAnyLength_IsStored_AndTheLookupsUseTheirIndexes()
        {
            await Start();
            foreach (var text in new[] { new string('x', 128), new string('x', 129), new string('x', 5_000), new string('\u4e16', 128), "xOwner\ud800", null })
            {
                var (uid, indexed) = (NewUid(), text?.Length == 128 && text[0] == 'x');
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = "c", MinterAddress = "m", OwnerAddress = text! });
                if (text != "xOwner\ud800") Assert.Equal(text, SmartContractStateTrei.GetSmartContractHeader(uid)!.OwnerAddress); // (half a character is stored as another)
                if (text != null) Assert.Equal(indexed, SmartContractStateTrei.OwnedByChange(text, "").Any(c => c.Contract?.SmartContractUID == uid));
                var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                state.OwnerAddress = "xAnotherOwner";
                SmartContractStateTrei.UpdateSmartContract(state);
                Assert.Contains(SmartContractStateTrei.OwnedByChange("xAnotherOwner", ""), c => c.Contract?.SmartContractUID == uid);
                if (text == null) continue;
                VaultLedgerStore.Entries().Insert(new VaultLedgerEntry { Id = uid, ContractUid = uid, Address = text, Balance = 1M });
                Assert.Equal(indexed, VaultLedgerStore.MovedLedgersNaming(text, "").Any(c => c.ContractUid == uid));
            }
            // A contract stored before rows had a height is found like any other.
            var old = DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI);
            old.Insert(new BsonDocument { ["_id"] = 9_000_001L, ["SmartContractUID"] = "old", ["OwnerAddress"] = "xOldOwner", ["ContractData"] = "c" });
            Assert.Equal("old", Assert.Single(SmartContractStateTrei.OwnedByChange("xOldOwner", "")).Contract!.SmartContractUID);

            string IndexOf(string collection, string expression) => (string)DbContext.DB_SmartContractStateTrei.GetCollection(collection).Query()
                .Where(BsonExpression.Create(expression + " BETWEEN @0 AND @1", "a", "b")).OrderBy(BsonExpression.Create(expression)).GetPlan()["index"]["name"];
            Assert.Equal(SmartContractStateTrei.OwnerIndexName, IndexOf(DbContext.RSRV_SCSTATE_TREI, SmartContractStateTrei.OwnerIndexExpression));
            Assert.Equal(SmartContractStateTrei.OwnerIdIndexName, IndexOf(DbContext.RSRV_SCSTATE_TREI, SmartContractStateTrei.OwnerIdIndexExpression));
            Assert.Equal(SmartContractStateTrei.LedgerIndexName, IndexOf(DbContext.RSRV_SCSTATE_TREI, SmartContractStateTrei.LedgerIndexExpression));
            Assert.Equal(VaultLedgerStore.HolderIndexName, IndexOf(VaultLedgerStore.CollectionName, VaultLedgerStore.HolderIndexExpression));
        }

        /// <summary>Whatever other owners are called, an owner's contracts come each once, in the order they were last changed, from any place on.</summary>
        [Fact]
        public async Task AnOwnersContracts_AreGoneOverInTheOrderTheyChanged_AmongOwnersMadeToSortBetweenThem()
        {
            await Start();
            const string A = "xManyOwner";
            var owners = new[] { A, A, A, A.ToLowerInvariant(), A + "|", A + "|0000000000000000003", A + "|0000000000000000003|0000000000000000007", A + "|9", A + "\u200b", A + "0", A[..5], "" };
            var random = new Random(7);
            SmartContractStateTrei.GetSCST().InsertBulk(Enumerable.Range(0, 900).Select(i => new SmartContractStateTrei
            {
                SmartContractUID = "u" + i, ContractData = "c", OwnerAddress = owners[random.Next(owners.Length)], LastModifiedHeight = random.Next(6),
                SCStateTreiTokenizationTXes = i % 3 == 0 ? new List<SmartContractStateTreiTokenizationTX>() : null,
            }));
            var all = SmartContractStateTrei.GetSCST().FindAll().ToList();
            Assert.Equal(all.Select(s => s.Id).OrderBy(id => id), SmartContractStateTrei.HeadersAfter(0).Select(h => h.Id));
            foreach (var owner in owners.Where(o => o != "").Distinct())
            {
                if (!owner.All(char.IsLetterOrDigit)) { Assert.DoesNotContain(SmartContractStateTrei.OwnedByChange(owner, ""), c => c.Contract != null); continue; } // no address: no one's
                var expected = all.Where(s => s.OwnerAddress == owner).OrderBy(s => s.LastModifiedHeight).ThenBy(s => s.Id).Select(s => s.Id).ToList();
                var got = SmartContractStateTrei.OwnedByChange(owner, "").Where(c => c.Contract != null).ToList();
                Assert.Equal(expected, got.Select(c => c.Contract!.Id));
                foreach (var at in new[] { 0, expected.Count / 2, expected.Count - 1 })
                    Assert.Equal(expected.Skip(at + 1), SmartContractStateTrei.OwnedByChange(owner, got[at].Place).Where(c => c.Contract != null).Select(c => c.Contract!.Id));
            }
            Assert.Equal(all.Where(s => s.SCStateTreiTokenizationTXes != null).OrderBy(s => s.LastModifiedHeight).ThenBy(s => s.Id).Select(s => s.Id),
                SmartContractStateTrei.WithLedgerByChange("").Select(c => c.Contract.Id));
        }

        /// <summary>
        /// Anyone can send an address any number of contracts (and, before the ledgers moved, any contract with one is gone over for it). Its
        /// own vault behind them is found by asking again, whatever came before it, and from then on only what changed is gone over.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AVaultBehindMoreContractsThanAnAnswerGoesOver_IsFoundByAskingAgain(bool ledgerMoved)
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            var early = StoredVault(owner);
            if (ledgerMoved) { StoredVault(owner, Casters[2].Address); MoveLedgers(); }
            Junk(3_000, ledgerMoved ? holder : owner, 1, withLedger: !ledgerMoved);
            var vault = ledgerMoved ? StoredVault(holder) : StoredVault(owner, holder);
            Watched(vault);
            StateData.NoteStateAppliedThrough(Tip);                                    // (what a test stores now is stamped with the block after the tip)

            var (plan, ms) = await Timed(() => VBTCService.BuildTransferAllocationPlan(holder, 0.5M));
            Assert.False(plan.Ok);
            Assert.Contains("has not read every contract of the address yet", plan.Error);
            Assert.InRange(ms, VBTCChainView.PassShare.MostMs, MostMsAnAddress);
            var (withdrawal, more) = await Timed(() => VBTCService.BuildWithdrawalAllocationPlan(holder, 0.5M));
            Assert.InRange(more, 0, MostMsAnAddress);
            Assert.False(withdrawal.Ok);

            var asks = 0;
            for (var complete = false; !complete; Assert.True(++asks < 6))
            {
                (var balances, ms) = await Timed(() => Balances(holder));
                Assert.InRange(ms, 0, MostMsAnAddress);
                complete = (bool)balances["Complete"]!;
                if (complete) Assert.Equal(vault, Assert.Single(Listed(balances)));
            }
            Assert.True((await VBTCService.BuildTransferAllocationPlan(holder, 0.5M)).Ok != ledgerMoved); // (the one it owns has no deposit)

            // Nothing is gone over twice; a contract made long before that comes to it now is found by the next answer.
            (var again, ms) = await Timed(() => Balances(holder));
            Assert.True((bool)again["Complete"]!);
            Assert.InRange(ms, 0, OneMore);
            var state = SmartContractStateTrei.GetSmartContractState(early)!;
            state.OwnerAddress = holder;
            SmartContractStateTrei.UpdateSmartContract(state);
            (again, ms) = await Timed(() => Balances(holder));
            Assert.True((bool)again["Complete"]!);
            Assert.Equal(new[] { early, vault }.OrderBy(u => u), Listed(again).OrderBy(u => u));
            Assert.InRange(ms, 0, 2 * OneMore);

            // One that leaves it is no more its own, and a state taken back is gone over from the start.
            state.OwnerAddress = owner;
            SmartContractStateTrei.UpdateSmartContract(state);
            Assert.Equal(vault, Assert.Single(Listed(await Balances(holder))));
            StateData.NoteStateAppliedThrough(Tip - 1);
            VBTCChainView.VaultsFor(holder, out var whole);
            Assert.False(whole);
        }

        /// <summary>The rows of a block that is being applied are written in any order: one that sorts before the place an answer got to is not passed over.</summary>
        [Fact]
        public async Task ARowWrittenWhileABlockIsApplied_IsNotPassedOver()
        {
            await Start();
            var holder = Casters[1].Address;
            SmartContractStateTrei Row(long id, long height, string uid, string body) => new() { Id = id, SmartContractUID = uid, ContractData = body, OwnerAddress = holder, MinterAddress = holder, LastModifiedHeight = height };
            Junk(1_500, holder, 1);
            SmartContractStateTrei.GetSCST().Insert(Row(800_000, 6, "later", "c"));
            StateData.NoteStateAppliedThrough(5);
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 20)) VBTCChainView.VaultsFor(holder, out complete);

            var uid = NewUid();
            SmartContractStateTrei.GetSCST().Insert(Row(700_000, 6, uid, VbtcTestContracts.VaultContractData(uid, holder, "bc1q" + uid[..32].PadLeft(38, '4'))));
            StateData.NoteStateAppliedThrough(6);
            Assert.Equal(uid, Assert.Single(VBTCChainView.VaultsFor(holder, out _)));
        }

        /// <summary>Code that fails holds up no vault behind it, and a vault whose own code failed for a while is found once that has passed.</summary>
        [Fact]
        public async Task ContractsWhoseCodeFails_KeepNoVaultOfTheAddressFromBeingFound()
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            StateData.NoteStateAppliedThrough(Tip + 1);
            for (var i = 0; i < 12; i++) StoredFailing(holder);
            var (vault, faulty) = (StoredVault(holder), StoredVault(owner, holder));       // the vault behind them in the same list
            _failing.Add(BodyOf(faulty));

            var asks = 0;
            for (var complete = false; !complete; Assert.True(++asks < 8))
            {
                Interlocked.Add(ref _now, VBTCService.DecompileFailureHoldMs + 1);     // each failure held before is run again when it is met
                var (_, ms) = Timed(() => VBTCChainView.VaultsFor(holder, out complete));
                Assert.InRange(ms, 0, MostMsAnAddress);
            }
            Assert.Equal(vault, Assert.Single(VBTCChainView.VaultsFor(holder, out _)));
            lock (_failing) _failing.Clear();
            Interlocked.Add(ref _now, VBTCChainView.ReadFailedAgainMs);
            for (var complete = false; !complete;)
                Assert.Contains(vault, VBTCChainView.VaultsFor(holder, out complete));
            Assert.Equal(new[] { vault, faulty }.OrderBy(u => u), VBTCChainView.VaultsFor(holder, out _).OrderBy(u => u));
        }

        /// <summary>From the next block on, a vault made since block 1 is frozen unless its code reads as on record (BtcLegacyFreeze.IsFrozenForItsCode).</summary>
        private void FrozenUnlessTheirCodeReads() =>
            (Globals.BitcoinAttestationHeight, Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight) = (1, 1, Tip + 1);

        /// <summary>What an address holds is counted in full however much code is unread: only what a vault's code alone tells waits for it.</summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task TheBalancesOfWatchedVaults_WaitForNoCode(bool frozenUnlessRead, bool repeatNames)
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            var vaults = Enumerable.Range(0, 20).Select(_ => { var uid = StoredVault(owner, holder, repeatNames: repeatNames); Watched(uid); return uid; }).ToList();
            if (frozenUnlessRead) FrozenUnlessTheirCodeReads();
            JObject balances;
            var asks = 0;
            do
            {
                (balances, var ms) = await Timed(() => Balances(holder));
                Assert.InRange(ms, 0, VBTCChainView.PassShare.MostMs + 2 * OneMore);
                Assert.True((bool)balances["Complete"]!);
                Assert.All(balances["Contracts"]!, c => Assert.True(c["Frozen"]!.Type == (frozenUnlessRead && c["CustodyModel"]!.Type == JTokenType.Null ? JTokenType.Null : JTokenType.Boolean)));
                Assert.Equal(20M, (decimal)balances["TotalBalance"]!);
                Assert.Equal(vaults.OrderBy(u => u), Listed(balances).OrderBy(u => u));
                Assert.True(++asks < 12);
            } while (balances["Contracts"]!.Any(c => c["CustodyModel"]!.Type == JTokenType.Null));
            Assert.True(asks > 1);
            Assert.All(balances["Contracts"]!, c => Assert.Equal((BtcVaultView.ValidatorSecured, false), ((string)c["CustodyModel"]!, (bool)c["Frozen"]!)));
        }

        /// <summary>A plan reads no more code than its share to tell which vaults are frozen, and the next one goes on: it counts what it could not tell.</summary>
        [Fact]
        public async Task APlan_ReadsNoMoreThanItsShareToTellWhatIsFrozen()
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            for (var i = 0; i < 20; i++) Watched(StoredVault(owner, holder));
            FrozenUnlessTheirCodeReads();
            var answers = new List<(bool Ok, string Error)>();
            do
            {
                var (plan, ms) = await Timed(() => VBTCService.BuildTransferAllocationPlan(holder, 20M));
                Assert.InRange(ms, 0, VBTCChainView.PassShare.MostMs + 2 * OneMore);
                answers.Add((plan.Ok, plan.Error));
                Assert.True(answers.Count < 12);
            } while (!answers[^1].Ok);
            Assert.True(answers.Count > 2);
            Assert.All(answers.SkipLast(1), a => Assert.Contains("has not read every contract of the address yet", a.Error));
            Assert.True((await VBTCService.BuildWithdrawalAllocationPlan(holder, 20M)).Ok);
        }

        /// <summary>A vault whose code is yet to be read, behind enough others that take their time, is read all the same.</summary>
        [Fact]
        public async Task APlan_ReadsTheCodeOfAVaultBehindManyOthers()
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            for (var i = 0; i < 5; i++) Watched(StoredVault(owner, holder));
            FrozenUnlessTheirCodeReads();
            for (var asks = 0; !(await VBTCService.BuildTransferAllocationPlan(holder, 5M)).Ok; ) Assert.True(++asks < 12);
            Watched(StoredVault(owner, holder));
            VBTCChainView.PassShare.ClockMs = () => Interlocked.Add(ref _now, VBTCChainView.PassShare.MostMs / 8);
            var ok = false;
            for (var asks = 0; asks < 3 && !ok; asks++) ok = (await VBTCService.BuildTransferAllocationPlan(holder, 6M)).Ok;
            Assert.True(ok);
        }

        /// <summary>The time a Bitcoin server takes to answer is not this node's: an owner of many vaults the chain does not watch gets all of them, and a plan over them.</summary>
        [Fact]
        public async Task WaitingForABitcoinServer_IsNoPartOfAnAnswersShare()
        {
            await Start();
            var owner = Casters[2].Address;
            var vaults = Enumerable.Range(0, 15).Select(_ => StoredVault(owner)).ToList();
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 20)) VBTCChainView.VaultsFor(owner, out complete);
            using var server = new FakeElectrum(("a", true, 1M));
            var answer = DepositBalanceLookup.QueryServer;
            DepositBalanceLookup.QueryServer = async (s, address) => { await Task.Delay(20); Interlocked.Add(ref _now, 2_000); return await answer(s, address); };
            var balances = await Balances(owner);
            Assert.True((bool)balances["Complete"]!, (string?)balances["Message"]);
            Assert.Equal((15, 15M), (Listed(balances).Count, (decimal)balances["TotalBalance"]!));
            Assert.Equal(15, (await VBTCService.BuildTransferAllocationPlan(owner, 15M)).Allocations.Count);
            Assert.True((await VBTCService.BuildWithdrawalAllocationPlan(owner, 15M)).Ok);
        }

        /// <summary>
        /// The balances of an owner's vaults that the chain does not watch are asked of the Bitcoin servers several at once, for the answer
        /// and for a plan over them, each once and with an end to how many.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheBalancesOfManyVaults_AreAskedForSeveralAtOnce(bool plan)
        {
            await Start();
            var (owner, holder) = (Casters[2].Address, Casters[3].Address);
            for (var i = 0; i < 40; i++) StoredVault(owner, i < 3 ? holder : null, deposit: NewTaprootAddress());
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 40)) VBTCChainView.VaultsFor(owner, out complete);
            using var server = new FakeElectrum(("a", true, 1M));
            var (answer, open, most) = (DepositBalanceLookup.QueryServer, 0, 0);
            DepositBalanceLookup.QueryServer = async (s, address) =>
            {
                lock (server) most = Math.Max(most, ++open);
                await Task.Delay(30);
                lock (server) open--;
                return await answer(s, address);
            };
            if (plan) Assert.True((await VBTCService.BuildWithdrawalAllocationPlan(owner, 40M)).Ok);
            else Assert.Equal(40M, (decimal)(await Balances(owner))["TotalBalance"]!);
            Assert.InRange(most, 2, DepositBalanceLookup.AtOnce);
            Assert.Equal(40, server.Asked.Count);

            server.Asked.Clear();
            await Balances(holder); // holds some on them, and owns none
            Assert.Empty(server.Asked);
        }

        /// <summary>However many answers ask at once, each asks for one balance at a time at least, and all of them together for a few more. A server that is away is waited for once.</summary>
        [Fact]
        public async Task ManyAnswersThatAskForBalances_ShareHowManyMoreAreAskedForAtOnce()
        {
            await Start(); // Bitcoin's main network, as the addresses
            using var server = new FakeElectrum(("a", true, 1M));
            var (answer, open, most) = (DepositBalanceLookup.QueryServer, 0, 0);
            DepositBalanceLookup.QueryServer = async (s, address) =>
            {
                lock (server) most = Math.Max(most, ++open);
                await Task.Delay(20);
                lock (server) open--;
                return await answer(s, address);
            };
            await Task.WhenAll(Enumerable.Range(0, 20).Select(i => DepositBalanceLookup.AskAheadAsync(Enumerable.Range(0, 10).Select(_ => NewTaprootAddress()).ToList())));
            Assert.Equal(200, server.Asked.Count);
            Assert.InRange(most, 21, 20 + DepositBalanceLookup.MoreAtOnce);

            server.Set("a", false, 0M);
            server.Asked.Clear();
            Assert.False(await DepositBalanceLookup.AskAheadAsync(Enumerable.Range(0, 10).Select(_ => NewTaprootAddress()).ToList()));
            Assert.Single(server.Asked);
        }

        /// <summary>An answer that is given in parts ends once it has waited long for Bitcoin servers, as its caller has. A plan does not: it starts over.</summary>
        [Fact]
        public async Task AnAnswerThatWaitedLongForBitcoinServers_IsGivenInParts()
        {
            await Start();
            var owner = Casters[2].Address;
            var vaults = Enumerable.Range(0, 30).Select(_ => StoredVault(owner, deposit: NewTaprootAddress())).ToList();
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 40)) VBTCChainView.VaultsFor(owner, out complete);
            using var server = new FakeElectrum(("a", true, 1M));
            var answer = DepositBalanceLookup.QueryServer;
            DepositBalanceLookup.QueryServer = async (s, address) => { await Task.Delay(5); Interlocked.Add(ref _now, 2_000); return await answer(s, address); };
            Assert.Equal(30, (await VBTCService.BuildTransferAllocationPlan(owner, 30M)).Allocations.Count);

            DepositBalanceLookup.ClearCache();
            var first = await Balances(owner);
            Assert.False((bool)first["Complete"]!);
            var rest = await Balances(owner, (string)first["Next"]!);
            Assert.True((bool)rest["Complete"]!, (string?)rest["Message"]);
            Assert.Equal(vaults.OrderBy(u => u, StringComparer.Ordinal), Listed(first).Concat(Listed(rest)));
        }

        /// <summary>
        /// The older lists of what an address has, for its V1 balances and for the browser wallet, go over as many contracts as fit an
        /// answer's share too, and on from there: each once, also one that changes hands meanwhile, and in an answer the address's own first.
        /// Vaults with many holders are gone over for whether they name it, and an answer ends among those as well.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task TheOlderListsOfWhatAnAddressHas_AreGivenInParts(bool wallet, bool ledgersMoved)
        {
            await Start();
            var (address, other) = (Casters[2].Address, Casters[3].Address);
            var all = Enumerable.Range(0, 24).Select(i => i % 3 == 0 ? StoredVault(address, address) : StoredVault(other, address)).ToList();
            StoredVault(other, other);
            for (var i = 0; i < 20; i++)
            {
                var vault = SmartContractStateTrei.GetSmartContractState(StoredVault(other, other))!;
                vault.SCStateTreiTokenizationTXes = Enumerable.Range(0, SmartContractStateTrei.MostRowsNamed + 1).Select(n => new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xHolder" + n, Amount = 1M }).ToList();
                SmartContractStateTrei.UpdateSmartContract(vault);
            }
            if (ledgersMoved) MoveLedgers();
            var servers = Globals.ClientSettings;
            try
            {
                Globals.ClientSettings = new(); // (who has nothing is told so without a Bitcoin server)
                var nothing = JObject.Parse(await new BTCV2Controller().GetvBTCBalance(Casters[4].Address));
                Assert.True((bool)nothing["Success"]! && (bool)nothing["Complete"]! && !nothing["SmartContractList"]!.Any(), nothing.ToString());

                VBTCChainView.PassShare.ClockMs = () => Interlocked.Add(ref _now, VBTCChainView.PassShare.MostMsItsVaults / 8);
                var (listed, answers, next) = (new List<string>(), 0, 0L);
                do
                {
                    List<string> part;
                    (part, next) = await Part(next);
                    Assert.InRange(part.Count, listed.Count < all.Count ? 1 : 0, 8);
                    var its = part.Where(uid => SmartContractStateTrei.GetSmartContractHeader(uid)!.OwnerAddress == address).ToList();
                    Assert.Equal(its, part.Take(its.Count));
                    listed.AddRange(part);
                    Assert.InRange(++answers, 1, 30);
                    if (answers > 1) continue;
                    Hand(its[0], other);
                    Hand(part[^1], address);
                } while (next > 0);
                Assert.Equal(all, listed.OrderBy(all.IndexOf));
                Assert.InRange(answers, ledgersMoved ? 3 : 5, 10);
            }
            finally { Globals.ClientSettings = servers; }

            static void Hand(string uid, string to)
            {
                var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                contract.OwnerAddress = to;
                SmartContractStateTrei.UpdateSmartContract(contract);
            }

            async Task<(List<string>, long)> Part(long after)
            {
                if (wallet)
                {
                    var controller = new VerifiedXCore.Controllers.WalletController { ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };
                    var cards = JArray.FromObject(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.GetVBTC(address, after)).Value!);
                    Assert.All(cards, c => Assert.Equal((string)c["ownerAddress"]! == address, (bool)c["isOwner"]!));
                    return (cards.Select(c => (string)c["scUID"]!).ToList(), long.TryParse(controller.Response.Headers["X-Next"], out var on) ? on : 0);
                }
                using var electrum = new ElectrumCertificateTests.TlsServer("localhost", "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":[\"a\",\"1.4\"]}\n"); // (it answers one caller)
                Globals.ClientSettings = new() { new() { Host = "localhost", Port = electrum.Port, UseSsl = true, CertSha256 = electrum.Fingerprint } };
                var answer = JObject.Parse(await new BTCV2Controller().GetvBTCBalance(address, after));
                Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
                var contracts = answer["SmartContractList"]!;
                Assert.Equal(contracts.Sum(c => (decimal)c["Balance"]!), (decimal)answer["TotalBalance"]!);
                Assert.Equal((bool)answer["Complete"]!, answer["Next"]!.Type == JTokenType.Null);
                Assert.Equal((bool)answer["Complete"]! ? "" : $"There are more: ask again with after={answer["Next"]}", (string)answer["Message"]!);
                return (contracts.Select(c => (string)c["SmartContractUID"]!).ToList(), (long?)answer["Next"] ?? 0);
            }
        }

        /// <summary>The wait until a Bitcoin server has answered at all is no part of an answer's share either: one that is away takes some seconds.</summary>
        [Fact]
        public async Task ABitcoinServerThatIsAway_LeavesNoContractOutOfTheOlderBalances()
        {
            await Start();
            var vaults = Enumerable.Range(0, 5).Select(_ => StoredVault(Casters[2].Address, Casters[2].Address)).ToList();
            var away = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            away.Start();
            using var electrum = new ElectrumCertificateTests.TlsServer("localhost", "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":[\"a\",\"1.4\"]}\n");
            var servers = Globals.ClientSettings;
            try
            {
                Globals.ClientSettings = new()
                {
                    new() { Host = "127.0.0.1", Port = ((System.Net.IPEndPoint)away.LocalEndpoint).Port, UseSsl = true },
                    new() { Host = "localhost", Port = electrum.Port, UseSsl = true, CertSha256 = electrum.Fingerprint },
                };
                var asked = Task.Run(async () =>
                {
                    using var caller = await away.AcceptTcpClientAsync();
                    await Task.Delay(200); // (who asked waits by then)
                    Interlocked.Add(ref _now, 2 * VBTCChainView.PassShare.MostMsItsVaults);
                });
                var answer = JObject.Parse(await new BTCV2Controller().GetvBTCBalance(Casters[2].Address));
                await asked.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True((bool)answer["Complete"]!, (string?)answer["Message"]);
                Assert.Equal(vaults, answer["SmartContractList"]!.Select(c => (string)c["SmartContractUID"]!));
                Assert.Equal(5M, (decimal)answer["TotalBalance"]!);
            }
            finally
            {
                Globals.ClientSettings = servers;
                away.Stop();
            }
        }

        /// <summary>
        /// A server that takes a few calls at a time and leaves more without an answer is one that is up: a plan asks it for each balance by
        /// itself then, finds them all, and it stays in use.
        /// </summary>
        [Fact]
        public async Task ABitcoinServerThatTakesAFewCallsAtATime_LeavesNoVaultOutOfAPlan()
        {
            await Start();
            var owner = Casters[2].Address;
            for (var i = 0; i < 70; i++) StoredVault(owner, deposit: NewTaprootAddress());
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 40)) VBTCChainView.VaultsFor(owner, out complete);
            using var server = new FakeElectrum(("a", true, 1M));
            var (answer, open, refused) = (DepositBalanceLookup.QueryServer, 0, 0);
            DepositBalanceLookup.QueryServer = async (s, address) =>
            {
                var taken = Interlocked.Increment(ref open) <= 3;
                await Task.Delay(taken ? 10 : 60);
                Interlocked.Decrement(ref open);
                if (taken) return await answer(s, address);
                Interlocked.Increment(ref refused);
                ElectrumServerPool.ReportFailure(s, "one too many");
                return (false, default);
            };
            Assert.True((await VBTCService.BuildWithdrawalAllocationPlan(owner, 69.5M)).Ok);
            Assert.InRange(refused, 1, DepositBalanceLookup.AtOnce); // it was tried once
            Assert.Equal(0UL, Globals.ClientSettings.Single().FailCount);

            server.Set("a", false, 0M); // it goes away: a call by itself tells
            DepositBalanceLookup.ClearCache();
            Assert.False((await VBTCService.BuildWithdrawalAllocationPlan(owner, 1M)).Ok);
            Assert.Equal(1UL, Globals.ClientSettings.Single().FailCount);
        }

        /// <summary>To ask ahead is a help only: a contract that cannot be read for a moment then ends no plan.</summary>
        [Fact]
        public async Task AFaultWhileBalancesAreAskedForAhead_EndsNoPlan()
        {
            await Start();
            var owner = Casters[2].Address;
            for (var i = 0; i < 4; i++) StoredVault(owner, deposit: NewTaprootAddress());
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 40)) VBTCChainView.VaultsFor(owner, out complete);
            using var server = new FakeElectrum(("a", true, 1M));
            var share = VBTCChainView.PassShare.OfItsVaults(inParts: false);
            var vaults = VBTCChainView.VaultsFor(owner, out _).ToList();
            var ahead = new DepositsAhead(owner, vaults, share);
            SmartContractStateTrei.HeaderReadForTests = uid => { if (uid == vaults[1]) throw new System.IO.IOException("the disk"); };
            try { await ahead.BeforeAsync(vaults[0]); }
            finally { SmartContractStateTrei.HeaderReadForTests = null; }
            Assert.Equal(3, server.Asked.Count);
        }

        /// <summary>Of a vault's balance only the wait for a Bitcoin server is left out: that this node then writes it to its own record of the vault counts.</summary>
        [Fact]
        public async Task WhatABalanceAnswerWritesOnceAServerAnswered_CountsInItsShare()
        {
            await Start();
            var owner = Casters[2].Address;
            var vaults = Enumerable.Range(0, 15).Select(_ => StoredVault(owner)).ToList();
            foreach (var vault in vaults) VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = vault, OwnerAddress = owner, DepositAddress = "bc1q" + vault[..32].PadLeft(38, '4') });
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 20)) VBTCChainView.VaultsFor(owner, out complete);
            DbContext.DB_vBTC = WatchedStore.InPlaceOf(DbContext.DB_vBTC, DbContext.RSRV_DB_VBTC, (call, collection) =>
            {
                if (call is "Update" or "UpdateMany" && collection == DbContext.RSRV_VBTC_V2_CONTRACTS) Interlocked.Add(ref _now, VBTCChainView.PassShare.MostMsItsVaults / 10);
            });
            using var server = new FakeElectrum(("a", true, 1M));
            var answer = DepositBalanceLookup.QueryServer;
            DepositBalanceLookup.QueryServer = async (s, address) => { await Task.Delay(5); Interlocked.Add(ref _now, 2_000); return await answer(s, address); };
            var first = await Balances(owner);
            Assert.Equal((10, false), (Listed(first).Count, (bool)first["Complete"]!));
            var rest = await Balances(owner, (string)first["Next"]!);
            Assert.True((bool)rest["Complete"]!);
            Assert.Equal(vaults.OrderBy(u => u, StringComparer.Ordinal), Listed(first).Concat(Listed(rest)));
            Assert.All(vaults, vault => Assert.Equal(1M, VBTCContractV2.GetContract(vault)!.Balance));
        }

        /// <summary>
        /// What this node does itself for each vault once a server answered is part of a plan's time, so the same plan goes over the same
        /// vaults whether the servers are asked or their answers are kept; and of the bridge exits it reads none but those that its
        /// vaults' own withdrawals name the Bitcoin transactions of, here none.
        /// </summary>
        [Fact]
        public async Task WhatFollowsABitcoinServersAnswer_CountsInAPlansShare()
        {
            await Start();
            var owner = Casters[2].Address;
            foreach (var vault in Enumerable.Range(0, 15).Select(_ => StoredVault(owner)).ToList())
                Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
                {
                    RequestorAddress = owner, OriginalUniqueId = Guid.NewGuid().ToString("N"), SmartContractUID = vault, TransactionHash = "req-" + vault, Amount = 0.25M, BTCDestination = "bc1qdest", FeeRate = 10,
                    Timestamp = 1, RequestBlockHeight = 1, Status = VBTCWithdrawalStatus.Completed, IsCompleted = true, BTCTxHash = "aa" + vault[..32], CompletionTimestamp = 2,
                }));
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 20)) VBTCChainView.VaultsFor(owner, out complete);
            BridgeBurnLookupTests.FillThePast(50);
            var reads = BridgeStoreReads.Open();
            using var server = new FakeElectrum(("a", true, 1M));
            var (answer, priorLookup, ownMs) = (DepositBalanceLookup.QueryServer, CompletedWithdrawalConfirmation.LookupTransaction, 0);
            DepositBalanceLookup.QueryServer = async (s, address) => { await Task.Delay(5); Interlocked.Add(ref _now, 2_000); return await answer(s, address); };
            CompletedWithdrawalConfirmation.LookupTransaction = _ =>
            {
                Interlocked.Add(ref _now, ownMs);                                      // this node's own work after the first answer
                return Answer();
                async Task<CompletedWithdrawalConfirmation.BtcTxFacts?> Answer() { await Task.Delay(5); Interlocked.Add(ref _now, 2_000); return new(); } // (not confirmed: its amount is not added back)
            };
            try
            {
                foreach (var plan in new Func<Task<(bool Ok, string Error)>>[]
                {
                    async () => { var p = await VBTCService.BuildTransferAllocationPlan(owner, 15M); return (p.Ok, p.Error); },
                    async () => { var p = await VBTCService.BuildWithdrawalAllocationPlan(owner, 15M); return (p.Ok, p.Error); },
                })
                {
                    var made = (Ok: false, Error: "");
                    ownMs = 100;
                    var before = Reads;
                    var exits = await reads.DuringAsync(async () => made = await plan());
                    Assert.True(made.Ok, made.Error);
                    Assert.Equal(before, Reads);                                       // no vault's code is run again
                    exits.RemoveAll(r => r.Collection != VBTCBridgeBtcExitState.CollectionName);
                    Assert.NotEmpty(exits);
                    Assert.Empty(BridgeStoreReads.Full(exits));
                    Assert.Equal(0, exits.Sum(r => r.Records));

                    ownMs = VBTCChainView.PassShare.MostMsItsVaults / 10;
                    DepositBalanceLookup.ClearCache();
                    var asked = await plan();
                    Assert.False(asked.Ok);
                    Assert.Contains("(10 of 15)", asked.Error);
                    Assert.Equal(asked, await plan());                                 // (the deposits are kept now)
                }
            }
            finally { CompletedWithdrawalConfirmation.LookupTransaction = priorLookup; }
        }

        /// <summary>
        /// A plan reads what the withdrawals of all its vaults name within one allowance, a new one each time, and a plan that found too little
        /// says how many vaults it could not verify yet. A vault it does not need does not stand in its way.
        /// </summary>
        [Fact]
        public async Task APlansVaults_ShareWhatIsReadOfTheirWithdrawals()
        {
            await Start();
            var owner = Casters[2].Address;
            var vaults = Enumerable.Range(0, 5).Select(_ => StoredVault(owner)).ToList();
            foreach (var vault in vaults)
                Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
                {
                    RequestorAddress = owner, OriginalUniqueId = Guid.NewGuid().ToString("N"), SmartContractUID = vault, TransactionHash = "req-" + vault, Amount = 0.25M, BTCDestination = "bc1qdest", FeeRate = 10,
                    Timestamp = 1, RequestBlockHeight = 1, Status = VBTCWithdrawalStatus.Completed, IsCompleted = true, BTCTxHash = "aa" + vault[..32], CompletionTimestamp = 2,
                }));
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 20)) VBTCChainView.VaultsFor(owner, out complete);
            using var server = new FakeElectrum(("a", true, 1M));
            var (priorLookup, allowances) = (CompletedWithdrawalConfirmation.LookupTransaction, new List<LookupAllowance?>());
            CompletedWithdrawalConfirmation.LookupTransaction = txid =>
            {
                allowances.Add(ElectrumCheckScope.Lookups);
                return Task.FromResult(txid == "aa" + vaults[0][..32].ToLowerInvariant() ? null : new CompletedWithdrawalConfirmation.BtcTxFacts()); // the first is not read whole yet
            };
            try
            {
                foreach (var plan in new Func<decimal, Task<(bool Ok, string Error)>>[]
                {
                    async amount => { var p = await VBTCService.BuildTransferAllocationPlan(owner, amount); return (p.Ok, p.Error); },
                    async amount => { var p = await VBTCService.BuildWithdrawalAllocationPlan(owner, amount); return (p.Ok, p.Error); },
                })
                {
                    allowances.Clear();
                    var made = await plan(4M);
                    Assert.True(made.Ok, made.Error);
                    Assert.Equal(5, allowances.Count);
                    Assert.NotNull(allowances[0]);
                    Assert.Single(allowances.Distinct());

                    var tooLittle = await plan(5M);
                    Assert.False(tooLittle.Ok);
                    Assert.Contains("1 of the address's vaults could not be verified yet", tooLittle.Error);
                    Assert.Equal(2, allowances.Distinct().Count());
                }
                Assert.Null(ElectrumCheckScope.Lookups);
            }
            finally { CompletedWithdrawalConfirmation.LookupTransaction = priorLookup; }
        }

        /// <summary>A vault gone because the state is taken back while an address's contracts are gone over: that answer does not say it has them all.</summary>
        [Fact]
        public async Task AStateTakenBackWhileAnAddressIsGoneOver_IsNoCompleteAnswer()
        {
            await Start();
            var owner = Casters[0].Address;
            var vaults = new[] { StoredVault(owner), StoredVault(owner) };
            var (count, applied) = (SmartContractMain.DecompileForTests!, StateData.StateAppliedThrough);
            SmartContractMain.DecompileForTests = body => { count(body); StateData.NoteStateAppliedThrough(applied - 1); };
            VBTCChainView.VaultsFor(owner, out var complete);
            Assert.False(complete);
            SmartContractMain.DecompileForTests = count;
            Assert.Equal(vaults.OrderBy(u => u), VBTCChainView.VaultsFor(owner, out complete).OrderBy(u => u));
            Assert.True(complete);
        }

        /// <summary>While state is rebuilt or restored, contracts are missing from it: no answer says that it has them all.</summary>
        [Fact]
        public async Task WhileStateIsReplaced_NoAnswerSaysItIsComplete()
        {
            await Start();
            var owner = Casters[0].Address;
            StoredVault(owner);
            var calls = new Func<Task<JObject>>[] { () => Balances(owner), async () => JObject.Parse(await new VBTCController().GetContractList(owner)), async () => JObject.Parse(await new VBTCController().GetContractList()) };
            foreach (var call in calls) Assert.True((bool)(await call())["Complete"]!);
            StateTreiStatusService.SetRebuildStarted();
            foreach (var call in calls)
            {
                var answer = await call();
                Assert.False((bool)answer["Complete"]!);
                Assert.Contains("ask again in a", (string)answer["Message"]!);
            }
        }

        /// <summary>Anyone can name an address on their vaults: an answer works through as many as its time allows, and the next goes on from there.</summary>
        [Fact]
        public async Task WhatIsDoneWithEachVaultOfAnAddress_HasALimitOfItsOwn()
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            var vaults = Enumerable.Range(0, 30).Select(_ => { var uid = StoredVault(owner, holder); Watched(uid); return uid; }).ToList();
            StateData.NoteStateAppliedThrough(Tip + 1);
            var quick = VBTCChainView.PassShare.ClockMs;
            Func<long> slow = () => Interlocked.Add(ref _now, VBTCChainView.PassShare.MostMsItsVaults / 10); // ten take all the time there is
            VBTCChainView.PassShare.ClockMs = slow;
            VBTCChainView.VaultsFor(holder, out _);                                    // (how far this got is kept: from here on they are found)
            VBTCChainView.PassShare.ClockMs = quick;
            for (var (complete, asks) = (false, 0); !complete; Assert.True(++asks < 20)) VBTCChainView.VaultsFor(holder, out complete);
            var all = await Balances(holder);
            Assert.True((bool)all["Complete"]!);                                       // quick ones: all in one answer
            Assert.Equal(JTokenType.Null, all["Next"]!.Type);
            Assert.Equal(vaults.OrderBy(u => u, StringComparer.Ordinal), Listed(all));

            VBTCChainView.PassShare.ClockMs = slow;
            var (paged, next) = (new List<string>(), (string?)null);
            for (var answers = 0; answers == 0 || next != null; Assert.True(++answers < 31))
            {
                var answer = await Balances(holder, next);
                var listed = Listed(answer);
                Assert.InRange(listed.Count, 1, 11);
                Assert.Equal(listed.Count, (decimal)answer["TotalBalance"]!);
                next = (string?)answer["Next"];
                Assert.Equal(next == null, (bool)answer["Complete"]!);
                if (next != null) Assert.Equal((listed[^1], true), (next, ((string)answer["Message"]!).Contains($"after={next}")));
                paged.AddRange(listed);
            }
            Assert.Equal(Listed(all), paged);

            foreach (var (ok, error) in new[] { await Plan(20M), await Withdrawal(20M) })
            {
                Assert.False(ok);
                Assert.Contains("more vaults than one plan goes over", error);
                Assert.DoesNotContain("try again", error);
            }
            Assert.True((await Plan(2M)).Ok);                                          // what it did go over is enough
            Assert.True((await Withdrawal(2M)).Item1);

            async Task<(bool Ok, string Error)> Plan(decimal amount) { var p = await VBTCService.BuildTransferAllocationPlan(holder, amount); return (p.Ok, p.Error); }
            async Task<(bool, string)> Withdrawal(decimal amount) { var p = await VBTCService.BuildWithdrawalAllocationPlan(holder, amount); return (p.Ok, p.Error); }
        }

        /// <summary>Who reads how often the state was taken back, and then how far it is applied, never has the height of before with the count of now.</summary>
        [Fact]
        public async Task AStateTakenBack_IsLowerBeforeItCountsAsAnother()
        {
            await Start();
            const long top = 50_000;
            StateData.NoteStateAppliedThrough(top);
            var (count, wrong, done) = (StateData.TimesTakenBack, 0L, false);
            var reader = Task.Factory.StartNew(() =>
            {
                while (!Volatile.Read(ref done))
                {
                    var times = StateData.TimesTakenBack - count;
                    if (StateData.StateAppliedThrough > top - times) Interlocked.Increment(ref wrong);
                }
            }, TaskCreationOptions.LongRunning);
            for (var height = top - 1; height >= 0; height--) StateData.NoteStateAppliedThrough(height);
            Volatile.Write(ref done, true);
            await reader;
            Assert.Equal(0, Interlocked.Read(ref wrong));
            Assert.Equal(count + top, StateData.TimesTakenBack);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheRowsThatNameAHolder_AreThoseOfTheWholeLedger(bool ledgerMoved)
        {
            await Start();
            var uid = NewUid();
            SmartContractStateTreiTokenizationTX Row(string from, string to, decimal amount) => new() { FromAddress = from, ToAddress = to, Amount = amount };
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = "c", MinterAddress = "m", OwnerAddress = "m",
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { Row("+", "a", 3M), Row("a", "-", -1M), Row("m", "-", -2M), Row("+", "b", 1M), Row("b", "-", -1M) },
            });
            if (ledgerMoved) MoveLedgers();
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            VaultLedgerStore.Append(state, Row("+", "a", 5M));
            foreach (var address in new[] { "a", "A", "b", "m", "c" })
                Assert.Equal(VaultLedgerStore.Rows(state).Where(r => r.FromAddress == address || r.ToAddress == address).Select(r => (r.FromAddress, r.ToAddress, r.Amount)),
                    VaultLedgerStore.RowsNaming(state, address).Select(r => (r.FromAddress, r.ToAddress, r.Amount)));
            Assert.Equal(7M, VaultLedgerStore.RowsNaming(state, "a").Sum(r => r.Amount));
        }

        [Fact]
        public async Task APlanOfSeveralVaults_WaitsUntilNoneMayBeLarger()
        {
            await Start();
            var (owner, holder) = (Casters[0].Address, Casters[1].Address);
            StateData.NoteStateAppliedThrough(Tip + 1);
            foreach (var _ in new int[2]) Watched(StoredVault(owner, holder));
            for (var i = 0; i < 12; i++) StoredNft(holder);
            foreach (var plan in new Func<Task<(bool, string)>>[]
            {
                async () => { var p = await VBTCService.BuildTransferAllocationPlan(holder, 2M); return (p.Ok, p.Error); },
                async () => { var p = await VBTCService.BuildWithdrawalAllocationPlan(holder, 2M); return (p.Ok, p.Error); },
            })
            {
                var (ok, error) = await plan();
                Assert.False(ok);
                Assert.Contains("fewer vaults", error);
                Assert.Contains("has not read every contract of the address yet", error);
            }
            while (!(bool)(await Balances(holder))["Complete"]!) { }
            Assert.Equal(2, (await VBTCService.BuildTransferAllocationPlan(holder, 2M)).Allocations.Count);
            Assert.True((await VBTCService.BuildWithdrawalAllocationPlan(holder, 2M)).Ok);
        }

        // ── The vault that carries a key share's key (binding, signing) ────────────────────────────────────────

        private const int MostMsAStep = VaultKeyDirectory.StepMs + OneMore;

        /// <summary>Asks until every contract has been looked at, each time once the rest is over. Returns how often that was.</summary>
        private int AskUntilAllAreRead()
        {
            for (var asks = 1; ; asks++)
            {
                var (result, ms) = Timed(FrostKeyShareBinding.BindSessionShares);
                Assert.InRange(ms, 0, MostMsAStep);
                if (!result.ContractsNotReadYet) return asks;
                Assert.Equal(0, result.Bound);
                Assert.True(asks < 200);
                Interlocked.Add(ref _now, VaultKeyDirectory.RestFactor * MostMsAStep);
            }
        }

        [Fact]
        public async Task AKeyShare_IsBoundToNothing_UntilEveryContractHasBeenLookedAt()
        {
            await Start();
            var owner = Casters[0].Address;
            var vault = StoredVault(owner, groupKey: Key('7'));
            for (var i = 0; i < 6; i++) { StoredNft(owner); StoredVault(owner); }
            var copy = StoredVault(owner, groupKey: Key('7').Substring(2)); // the same key in another spelling
            var share = Share(Key('7'));

            // The first questions have seen the vault and not its copy: no answer, for the binding, a signing or an operator.
            var (first, ms) = Timed(FrostKeyShareBinding.BindSessionShares);
            for (var asks = 1; !_reads.ContainsKey(BodyOf(vault)); Assert.True(++asks < 4))       // (one of the chain's own comes before it)
            {
                Interlocked.Add(ref _now, VaultKeyDirectory.RestFactor * MostMsAStep);
                (first, ms) = Timed(FrostKeyShareBinding.BindSessionShares);
            }
            Assert.InRange(ms, ReadMs, MostMsAStep);
            Assert.True(first.ContractsNotReadYet);
            Assert.Equal((0, 1), (first.Bound, first.Failed));
            Assert.Contains("has not looked at every contract", Assert.Single(first.Notes));
            Assert.Contains(BodyOf(vault), _reads.Keys);
            var (restFrom, before) = (_now, _reads.Count);                              // and no other contract is looked at while it rests, however often it is asked
            VaultKeyDirectory.ClockMs = () => restFrom;                                // (what a signing reads of the vault it names does not end the rest)
            for (var i = 0; i < 20; i++)
            {
                Assert.False(FrostDkgGuard.MayAdoptKeyRecord(share.SmartContractUID, vault, Key('7'), out var reason));
                Assert.Contains("has not looked at every contract", reason);
                Assert.False(FrostKeyShareBinding.BindByOperator(share.Id, vault).Ok);
                Assert.StartsWith("UNKNOWN", FrostKeyShareBinding.Report(Me).Verdict);
            }
            Assert.Equal(before, _reads.Count);
            VaultKeyDirectory.ClockMs = () => Interlocked.Read(ref _now);

            Assert.True(AskUntilAllAreRead() > 5);
            Assert.Equal(1, FrostKeyShareBinding.BindSessionShares().Ambiguous);
            Assert.False(FrostDkgGuard.MayAdoptKeyRecord(share.SmartContractUID, vault, Key('7'), out var why));
            Assert.Contains("2 contracts on chain", why);
            Assert.Equal(new[] { vault, copy }.OrderBy(u => u, StringComparer.Ordinal), FrostKeyShareBinding.VaultsCarrying(Key('7')));
            Assert.Equal(share.SmartContractUID, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
        }

        /// <summary>Whoever asks, and however often, a pass that is not done takes a share of the time, not all of it.</summary>
        [Fact]
        public async Task ThePass_RestsAfterEachStep()
        {
            await Start();
            for (var i = 0; i < 12; i++) StoredVault(Casters[0].Address);
            Share(Key('7'));
            var from = _now;
            var asks = 0;
            while (FrostKeyShareBinding.BindSessionShares().ContractsNotReadYet) { Interlocked.Add(ref _now, 10); asks++; }
            Assert.True(asks > 100);
            Assert.True(Reads * ReadMs <= 0.3 * (_now - from), $"{Reads * ReadMs} ms of {_now - from}");
        }

        [Fact]
        public async Task OnceAllAreRead_AQuestionReadsOnlyWhatWasMadeSince()
        {
            await Start();
            var owner = Casters[0].Address;
            for (var i = 0; i < 5; i++) StoredVault(owner);
            var vault = StoredVault(owner, groupKey: Key('7'));
            var share = Share(Key('7'));
            AskUntilAllAreRead();
            Assert.Equal(vault, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);

            var before = Reads;
            for (var i = 0; i < 10; i++)
                Assert.True(FrostKeyShareBinding.IsSoleVault(Key('7'), vault, out _));
            Assert.Equal(before, Reads);
            var late = StoredVault(owner, groupKey: Key('7'));
            Assert.False(FrostKeyShareBinding.IsSoleVault(Key('7'), vault, out var reason));
            Assert.Contains(late, reason);
            Assert.Equal(before + 2, Reads);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABindThatNeedsAnotherStep_ChecksTheCarriersAgain(bool anotherCarrier)
        {
            await Start();
            var owner = Casters[0].Address;
            var vault = StoredVault(owner, groupKey: Key('7'));
            Watched(vault, Key('7'));
            var share = Share(Key('7'));
            // The directory already knows the watched vault's key. The last ordinary vault uses up the step.
            Assert.NotNull(VBTCChainView.GetVault(Vault));
            StoredVault(owner);
            var (first, elapsed) = Timed(FrostKeyShareBinding.BindSessionShares);
            Assert.InRange(elapsed, VaultKeyDirectory.StepMs, MostMsAStep);
            Assert.True(first.ContractsNotReadYet);
            Assert.Equal(0, first.Bound);
            Assert.False(_reads.ContainsKey(BodyOf(vault)));
            Assert.Equal(share.SmartContractUID, Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages()).SmartContractUID);

            if (anotherCarrier) StoredVault(owner, groupKey: Key('7'));
            Interlocked.Add(ref _now, VaultKeyDirectory.RestFactor * MostMsAStep);
            var (next, ms) = Timed(FrostKeyShareBinding.BindSessionShares);
            Assert.InRange(ms, 0, MostMsAStep);
            Assert.False(next.ContractsNotReadYet);
            Assert.Equal(anotherCarrier ? (0, 1) : (1, 0), (next.Bound, next.Ambiguous));
            Assert.Equal(anotherCarrier ? share.SmartContractUID : vault, Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages()).SmartContractUID);
        }

        [Fact]
        public async Task EvenWhenTheClockRunsOutBeforeTheFirstRead_TheBindGetsATurn()
        {
            await Start();
            var vault = StoredVault(Casters[0].Address, groupKey: Key('7'));
            Watched(vault, Key('7'));
            Assert.NotNull(VBTCChainView.GetVault(Vault));
            FrostKeyShareBinding.OnChainVaultKeys();
            Share(Key('7'));
            for (var step = 0; ; step++)
            {
                Assert.True(step < 3);
                var ticks = 0;
                VaultKeyDirectory.ClockMs = () => ++ticks == 2 ? Interlocked.Add(ref _now, VaultKeyDirectory.StepMs) : Interlocked.Read(ref _now);
                var (answer, ms) = Timed(FrostKeyShareBinding.BindSessionShares);
                Assert.InRange(ms, 0, MostMsAStep);
                if (!answer.ContractsNotReadYet) break;
                Interlocked.Add(ref _now, VaultKeyDirectory.RestFactor * MostMsAStep);
            }
            Assert.Equal(vault, Assert.Single(FrostValidatorKeyStore.GetAllKeyPackages()).SmartContractUID);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWatchedVaultWhoseCodeFails_DoesNotKeepTheNextShareWaiting(bool bindOneFirst)
        {
            await Start();
            var owner = Casters[0].Address;
            Assert.NotNull(VBTCChainView.GetVault(Vault));
            if (bindOneFirst)
            {
                var first = StoredVault(owner, groupKey: Key('6'));
                Watched(first, Key('6'));
                Share(Key('6'));
            }
            var broken = StoredVault(owner, groupKey: Key('7'));
            Watched(broken, Key('7'));
            _failing.Add(BodyOf(broken));
            Share(Key('7'));
            var good = StoredVault(owner, groupKey: Key('8'));
            Watched(good, Key('8'));
            var share = Share(Key('8'));
            StoredVault(owner);
            for (var step = 0; ; step++)
            {
                Assert.True(step < 6);
                var (answer, ms) = Timed(FrostKeyShareBinding.BindSessionShares);
                Assert.InRange(ms, 0, MostMsAStep);
                if (!answer.ContractsNotReadYet) break;
                // Let the backup queued by a bind read the same held failure before advancing past its expiry.
                Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.InsideForTests == 0, TimeSpan.FromSeconds(10)));
                Interlocked.Add(ref _now, VBTCService.DecompileFailureHoldMs + 1);
            }
            Assert.Equal(good, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
        }

        [Fact]
        public async Task EachMatchingShareGetsATurn_EvenWhenNewContractsKeepFailing()
        {
            await Start();
            var owner = Casters[0].Address;
            var expected = new Dictionary<long, string>();
            foreach (var digit in "12345678")
            {
                var vault = StoredVault(owner, groupKey: Key(digit));
                Watched(vault, Key(digit));
                expected.Add(Share(Key(digit)).Id, vault);
            }
            for (var steps = 0; ; steps++)
            {
                Assert.True(steps < 30);
                var (result, ms) = Timed(FrostKeyShareBinding.BindSessionShares);
                Assert.InRange(ms, 0, MostMsAStep);
                if (!result.ContractsNotReadYet) break;
                StoredFailing(owner);
                Interlocked.Add(ref _now, VaultKeyDirectory.RestFactor * MostMsAStep);
            }
            var shares = FrostValidatorKeyStore.GetAllKeyPackages();
            Assert.Equal(expected.Count, shares.Count);
            Assert.All(shares, share => Assert.Equal(expected[share.Id], share.SmartContractUID));
        }

        [Fact]
        public async Task AVaultTheChainWatches_IsNotReadForItsKey_AndANodeWithNoShareReadsNothing()
        {
            await Start();
            var vaults = Enumerable.Range(0, 30).Select(i => { var uid = StoredVault(Casters[0].Address, groupKey: Key('7')); Watched(uid, "02" + i.ToString("x64")); return uid; }).ToList();
            StoredVault(Casters[0].Address);
            Assert.False(FrostKeyShareBinding.BindSessionShares().ContractsNotReadYet);
            Assert.True(FrostKeyShareBinding.Report(Me).Ok);
            Assert.Equal(0, Reads);

            Share("02" + 7.ToString("x64"));
            AskUntilAllAreRead();
            Assert.All(vaults.Where(uid => uid != vaults[7]), uid => Assert.False(_reads.ContainsKey(BodyOf(uid)))); // (the one a share is filed under is read for that)
            Assert.Equal(vaults[7], Assert.Single(FrostKeyShareBinding.VaultsCarrying(7.ToString("x64"))));
        }

        /// <summary>A read that fails says nothing of the contract: it is tried again before there is an answer, and later when it goes on failing.</summary>
        [Fact]
        public async Task AVaultWhoseCodeFailsToRun_IsTriedAgain_AndOneThatAlwaysFailsHoldsUpNothing()
        {
            await Start();
            var owner = Casters[0].Address;
            var vault = StoredVault(owner, groupKey: Key('7'));
            StoredVault(owner, groupKey: Key('7'));
            StoredFailing(owner);
            var broken = BodyOf(vault);
            _failing.Add(broken);
            Share(Key('7'));
            AskUntilAllAreRead();                                                      // three tries, and it is taken as no vault's for now
            Assert.Equal(VaultKeyDirectory.TriesAtOnce, _reads[broken]);
            Assert.DoesNotContain(vault, FrostKeyShareBinding.VaultsCarrying(Key('7')));
            for (var i = 0; i < 5; i++) FrostKeyShareBinding.VaultsCarrying(Key('7'));
            Assert.Equal(VaultKeyDirectory.TriesAtOnce, _reads[broken]);

            for (var hour = 0; hour < 48; hour++)                                      // however long it goes on
            {
                Interlocked.Add(ref _now, 3_600_000);
                FrostKeyShareBinding.VaultsCarrying(Key('7'));
            }
            lock (_failing) _failing.Clear();                                          // the fault has passed
            Interlocked.Add(ref _now, 3_600_000);
            Assert.Contains(vault, FrostKeyShareBinding.VaultsCarrying(Key('7')));
        }

        /// <summary>A failure held from others' reads says nothing of what the code does by now: it is run again before there is an answer.</summary>
        [Fact]
        public async Task AFailureHeldFromOtherReads_IsNoAnswer()
        {
            await Start();
            var vault = StoredVault(Casters[0].Address, groupKey: Key('7'));
            StoredVault(Casters[0].Address, groupKey: Key('7'));
            _failing.Add(BodyOf(vault));
            var share = Share(Key('7'));
            for (var i = 0; i < 3; i++) Assert.Null(VBTCChainView.GetVault(vault));
            lock (_failing) _failing.Clear();                                          // the fault has passed, and its failure is held for a while yet
            var held = _now;
            Assert.Null(VBTCChainView.GetVault(vault));
            AskUntilAllAreRead();
            Assert.InRange(_now - held, VBTCService.DecompileFailureHoldMs, 3 * VBTCService.DecompileFailureHoldMs);
            Assert.Equal(2, FrostKeyShareBinding.VaultsCarrying(Key('7')).Count);
            Assert.Equal(share.SmartContractUID, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
        }

        /// <summary>A vault made after the pass, whose code fails for a moment: tried again in the same step while that has time.</summary>
        [Fact]
        public async Task AVaultMadeLaterWhoseCodeFailsForAMoment_IsInTheNextAnswer()
        {
            await Start();
            StoredVault(Casters[0].Address, groupKey: Key('7'));
            Share(Key('8'));
            AskUntilAllAreRead();
            var (vault, tries) = (StoredVault(Casters[0].Address, groupKey: Key('7')), 0);
            var body = BodyOf(vault);
            SmartContractMain.DecompileForTests = b => { Interlocked.Add(ref _now, 20); if (b == body && ++tries <= 2) throw new InvalidOperationException("a passing fault"); };
            Assert.Contains(vault, FrostKeyShareBinding.VaultsCarrying(Key('7')));
        }

        /// <summary>Anyone can go on making contracts whose code fails: one made since the pass began is looked at once before an answer.</summary>
        [Fact]
        public async Task ContractsMadeLaterWhoseCodeFails_HoldUpNoAnswer()
        {
            await Start();
            var vault = StoredVault(Casters[0].Address, groupKey: Key('7'));
            var there = Enumerable.Range(0, 3).Select(_ => BodyOf(StoredFailing(Casters[0].Address))).ToList();
            Share(Key('7'));
            // One more after every step, each of which has time for two: there is an answer once those there at first were tried enough.
            for (var steps = 0; FrostKeyShareBinding.BindSessionShares().ContractsNotReadYet; Assert.True(++steps < 20))
            {
                StoredFailing(Casters[0].Address);
                Interlocked.Add(ref _now, VaultKeyDirectory.RestFactor * MostMsAStep);
            }
            Assert.All(there, body => Assert.True(_reads[body] >= VaultKeyDirectory.TriesAtOnce));
            Assert.True(FrostKeyShareBinding.IsSoleVault(Key('7'), vault, out var first), first);
            AskUntilAllAreRead();
            var failing = Enumerable.Range(0, 8).Select(_ => BodyOf(StoredFailing(Casters[0].Address))).ToList();
            AskUntilAllAreRead();
            Assert.All(failing, body => Assert.InRange(_reads[body], 1, VaultKeyDirectory.TriesAtOnce - 1));
            Assert.True(FrostKeyShareBinding.IsSoleVault(Key('7'), vault, out var reason), reason);
        }

        /// <summary>The pass goes on by itself once a question began it, with no more asked.</summary>
        [Fact]
        public async Task ThePass_GoesOnByItself()
        {
            await Start();
            var bodies = Enumerable.Range(0, 5).Select(_ => BodyOf(StoredVault(Casters[0].Address))).ToList();
            SmartContractMain.DecompileForTests = body => _reads.AddOrUpdate(body, 1, (_, n) => n + 1);
            VaultKeyDirectory.ClockMs = () => Interlocked.Add(ref _now, VaultKeyDirectory.StepMs / 2 + 1); // two contracts a step at most
            using var stop = new CancellationTokenSource(60_000);
            var reading = Task.Run(() => VaultKeyDirectory.KeepReadingAsync(stop.Token));
            await Task.Delay(200);
            Assert.Equal(0, Reads);                                                    // nobody asked
            Assert.Throws<VaultKeyDirectory.NotReadYetException>(() => FrostKeyShareBinding.VaultsCarrying(Key('7')));
            while (!stop.IsCancellationRequested && !bodies.All(_reads.ContainsKey)) await Task.Delay(20);
            Assert.All(bodies, body => Assert.True(_reads.ContainsKey(body)));
            stop.Cancel();
            await reading;
            Assert.Empty(FrostKeyShareBinding.VaultsCarrying(Key('7')));
        }

        /// <summary>Once every contract was looked at, those whose code failed are tried again as their times come, asked or not: a question alone has time for a few.</summary>
        [Fact]
        public async Task CodeThatFailed_IsTriedAgainWithNobodyAsking()
        {
            await Start();
            var vault = StoredVault(Casters[0].Address, groupKey: Key('7'));
            var body = BodyOf(vault);
            _failing.Add(body);
            Share(Key('7'));
            AskUntilAllAreRead();
            Assert.Equal(VaultKeyDirectory.TriesAtOnce, _reads[body]);
            await GoesOnByItself(() => false, 300);
            Assert.Equal(VaultKeyDirectory.TriesAtOnce, _reads[body]);                 // not before its time
            lock (_failing) _failing.Clear();                                          // the fault has passed
            Interlocked.Add(ref _now, 60_001);
            await GoesOnByItself(() => _reads[body] > VaultKeyDirectory.TriesAtOnce, 30_000);
            var before = Reads;
            Assert.Equal(vault, Assert.Single(FrostKeyShareBinding.VaultsCarrying(Key('7'))));
            Assert.Equal(before, Reads);                                               // known before it was asked for
        }

        private static async Task GoesOnByItself(Func<bool> until, int mostMs)
        {
            using var stop = new CancellationTokenSource(mostMs);
            var reading = Task.Run(() => VaultKeyDirectory.KeepReadingAsync(stop.Token));
            while (!stop.IsCancellationRequested && !until()) await Task.Delay(20);
            stop.Cancel();
            await reading;
        }

        /// <summary>
        /// A database closed under a read that nobody waits for ends the process later. So what runs by itself (the pass, and the binding
        /// after a start) reads only where closing the databases waits for it.
        /// </summary>
        [Fact]
        public async Task WhatRunsByItself_ReadsOnlyWhereACloseWaitsForIt()
        {
            await Start();
            for (var i = 0; i < 6; i++) StoredVault(Casters[0].Address);
            // (Not saved as a ceremony does, and of no vault's key: either would send a backup, which reads by itself and which nobody waits for.)
            DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys").Insert(new FrostValidatorKeyStore { SmartContractUID = Guid.NewGuid().ToString(), ValidatorAddress = Me, KeyPackage = "share", PubkeyPackage = "p", GroupPublicKey = Key('9') });
            var (byItself, waitedFor, others) = (new AsyncLocal<bool>(), new ConcurrentBag<string>(), new ConcurrentBag<string>());
            void Called(string call, string? collection) { if (byItself.Value && call == "Query") (DbBackgroundWork.InsideForTests > 0 ? waitedFor : others).Add(collection!); }
            DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, Called);
            DbContext.DB_SmartContractStateTrei = WatchedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI, Called);
            VaultKeyDirectory.ClockMs = () => Interlocked.Add(ref _now, 100);           // a contract or two a step
            Globals.IsChainSynced = true;
            using var stop = new CancellationTokenSource(60_000);
            var result = await ByItself(() => FrostKeyShareBinding.RunOnceWhenSyncedAsync(stop.Token, pollMilliseconds: 1));
            Assert.Equal((1, false), (result!.NoVault, result.ContractsNotReadYet));
            Assert.Contains(DbContext.RSRV_SCSTATE_TREI, waitedFor);

            FrostKeyShareBinding.ResetForTests();
            waitedFor.Clear();
            Assert.Throws<VaultKeyDirectory.NotReadYetException>(() => FrostKeyShareBinding.VaultsCarrying(Key('7')));
            var reading = ByItself(async () => { await VaultKeyDirectory.KeepReadingAsync(stop.Token); return 0; });
            while (!stop.IsCancellationRequested && waitedFor.Count(c => c == DbContext.RSRV_SCSTATE_TREI) < 2) await Task.Delay(20); // two steps, and the rests between
            Assert.False(stop.IsCancellationRequested);
            stop.Cancel();
            await reading;
            Assert.Contains("state_trei_status", waitedFor);

            Task<R> ByItself<R>(Func<Task<R>> work) => Task.Run(() => { byItself.Value = true; return work(); });
            Assert.Empty(others);
        }

        [Fact]
        public async Task CodeThatFailsForAMoment_IsFoundBeforeTheFirstAnswer()
        {
            await Start();
            var (vault, tries) = (StoredVault(Casters[0].Address, groupKey: Key('7')), 0);
            var (body, count) = (BodyOf(vault), SmartContractMain.DecompileForTests!);
            SmartContractMain.DecompileForTests = b => { count(b); if (b == body && ++tries <= 2) throw new InvalidOperationException("a passing fault"); };
            StoredVault(Casters[0].Address, groupKey: Key('7'));
            var share = Share(Key('7'));
            AskUntilAllAreRead();
            Assert.Equal(2, FrostKeyShareBinding.VaultsCarrying(Key('7')).Count);
            Assert.Equal(share.SmartContractUID, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
        }

        /// <summary>A block's writes are missing: the vault that carries a key may be one of them, and the state waits for its repair.</summary>
        [Fact]
        public async Task AStateThatMissesWrites_GivesNoAnswer()
        {
            await Start();
            var vault = StoredVault(Casters[0].Address, groupKey: Key('7'));
            var share = Share(Key('7'));
            StateTreiStatusService.SetIncompleteApply("a write that is missing");
            for (var i = 0; i < 5; i++, Interlocked.Add(ref _now, 10_000)) Assert.True(FrostKeyShareBinding.BindSessionShares().ContractsNotReadYet);
            Assert.Equal(share.SmartContractUID, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
            StateTreiStatusService.SetSynced(Tip);
            AskUntilAllAreRead();
            Assert.Equal(vault, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
        }

        /// <summary>One of two carriers gone because the state is being taken back, once the keys were read: that names the other as the only one for nobody.</summary>
        [Fact]
        public async Task AStateTakenBackWhileSharesAreBound_BindsNone()
        {
            await Start();
            var (vault, copy) = (StoredVault(Casters[0].Address, groupKey: Key('7')), StoredVault(Casters[0].Address, groupKey: Key('7')));
            var share = Share(Key('7'));
            AskUntilAllAreRead();
            var priorKeys = FrostKeyShareBinding.OnChainVaultKeys;
            try
            {
                FrostKeyShareBinding.OnChainVaultKeys = () =>
                {
                    var keys = priorKeys();
                    StateData.NoteStateAppliedThrough(0);                              // as a wipe does before it removes the first
                    SmartContractStateTrei.GetSCST().DeleteMany(x => x.SmartContractUID == vault);
                    return keys;
                };
                var result = FrostKeyShareBinding.BindSessionShares();
                Assert.Equal((true, 0), (result.ContractsNotReadYet, result.Bound));
                Assert.False(FrostKeyShareBinding.IsSoleVault(Key('7'), copy, out _));
                Assert.False(FrostKeyShareBinding.BindByOperator(share.Id, copy).Ok);
                Assert.StartsWith("UNKNOWN", FrostKeyShareBinding.Report(Me).Verdict);
            }
            finally { FrostKeyShareBinding.OnChainVaultKeys = priorKeys; }
            Assert.Equal(share.SmartContractUID, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
        }

        /// <summary>The vault gone while an operator's bind judges the carriers: its copy is then not the one created first. The report names none of them.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStateTakenBackWhileCarriersAreJudged_BindsNone(bool report)
        {
            await Start();
            var (vault, copy) = (StoredVault(Casters[0].Address, groupKey: Key('7')), StoredVault(Casters[0].Address, groupKey: Key('7')));
            var share = Share(Key('7'));
            AskUntilAllAreRead();
            Assert.Contains("is not the vault for key share", FrostKeyShareBinding.BindByOperator(share.Id, copy).Message);
            var count = SmartContractMain.DecompileForTests!;
            SmartContractMain.DecompileForTests = body =>
            {
                count(body);
                StateData.NoteStateAppliedThrough(0);                                  // as a wipe does before it removes the first
                SmartContractStateTrei.GetSCST().DeleteMany(x => x.SmartContractUID == vault);
            };
            var before = Reads;
            if (report)
            {
                var answer = FrostKeyShareBinding.Report(Me);
                Assert.StartsWith("UNKNOWN", answer.Verdict);
                var row = Assert.Single(answer.Keys);
                Assert.Empty(row.ContractsCarryingKey);
                Assert.Equal((FrostKeyShareBinding.StateSessionNoVault, (string?)null), (row.State, row.BindTo));
            }
            else Assert.StartsWith("chain state could not be read", FrostKeyShareBinding.BindByOperator(share.Id, copy).Message);
            Assert.True(Reads > before);
            Assert.Equal(share.SmartContractUID, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
        }

        /// <summary>A state taken back, rebuilt or restored is gone over again, and gives no answer while it is not whole. Also one taken back to where it was applied through.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(0)]
        public async Task AStateTakenBack_IsGoneOverAgain(int below)
        {
            await Start();
            var owner = Casters[0].Address;
            var (vault, orphan) = (StoredVault(owner, groupKey: Key('7')), StoredVault(owner, groupKey: Key('8')));
            Share(Key('7'));
            AskUntilAllAreRead();
            Assert.Single(FrostKeyShareBinding.VaultsCarrying(Key('8')));

            var applied = StateData.StateAppliedThrough;
            StateTreiStatusService.SetFailed("a write that failed");                  // marked for repair, with every contract in it: answered as before
            Assert.Single(FrostKeyShareBinding.VaultsCarrying(Key('8')));
            StateTreiStatusService.SetRebuildStarted();
            Assert.Throws<VaultKeyDirectory.NotReadYetException>(() => FrostKeyShareBinding.VaultsCarrying(Key('7')));
            StateData.NoteStateAppliedThrough(applied - below);
            var before = Reads;
            var id = SmartContractStateTrei.GetSmartContractHeader(orphan)!.Id;        // made again on the other branch, with another key
            SmartContractStateTrei.GetSCST().DeleteMany(x => x.SmartContractUID == orphan);
            SmartContractStateTrei.GetSCST().Insert(new SmartContractStateTrei { Id = id, SmartContractUID = orphan, OwnerAddress = owner, MinterAddress = owner,
                ContractData = VbtcTestContracts.VaultContractData(orphan, owner, "bc1q" + orphan[..32].PadLeft(38, '4'), Key('9')) });
            StateTreiStatusService.SetSynced(applied);
            Assert.Equal(vault, Assert.Single(FrostKeyShareBinding.VaultsCarrying(Key('7'))));
            Assert.Empty(FrostKeyShareBinding.VaultsCarrying(Key('8')));
            Assert.Equal(orphan, Assert.Single(FrostKeyShareBinding.VaultsCarrying(Key('9'))));
            Assert.Equal(before + 2, Reads);                                           // what was read of the other's code is still kept
        }

        // ── The shares of abandoned ceremonies, deleted once a day ─────────────────────────────────────────────

        /// <summary>Files a share made forty days ago.</summary>
        private static void OldShare(string uid, string groupKey) =>
            DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys").Insert(new FrostValidatorKeyStore
                { SmartContractUID = uid, ValidatorAddress = Me, KeyPackage = "share", GroupPublicKey = groupKey, CreatedTimestamp = TimeUtil.GetTime() - 40 * 86_400L });
        /// <summary>The vaults' keys are asked for until every contract has been looked at. (No share is bound for it.)</summary>
        private void LookAtAll()
        {
            for (var asks = 0; ; asks++, Interlocked.Add(ref _now, 10_000))
                try { FrostKeyShareBinding.OnChainVaultKeys(); return; }
                catch (VaultKeyDirectory.NotReadYetException) { Assert.True(asks < 200); }
        }
        private static IEnumerable<string> SharesLeft() => FrostValidatorKeyStore.GetAllKeyPackages().Select(share => share.SmartContractUID).OrderBy(uid => uid, StringComparer.Ordinal);

        /// <summary>A group key of a kind a ceremony makes, whose deposit address there is.</summary>
        private static string RealKey() => new NBitcoin.Key().PubKey.TaprootInternalKey.ToString();
        private static string AddressOf(string groupKey) => FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;

        /// <summary>
        /// A deleted share cannot be had back: one still filed under its session id is kept while a contract on chain names its key, also
        /// when this node cannot run that contract's code now, or not within its own limits. What fails and names no key keeps nothing.
        /// </summary>
        [Theory]
        [InlineData("its code fails")]
        [InlineData("its code fails and it spells the key another way")]
        [InlineData("its code costs more than a read of this node may")]
        [InlineData("its code gives no key, only the deposit address")]
        [InlineData("the chain watches it, has no key on record, and its code fails")]
        public async Task TheShareOfAVault_IsKept_WhenItsCodeSaysNoKeyNow(string why)
        {
            await Start();
            Globals.IsResyncing = false;
            var (owner, key, vault) = (Casters[0].Address, RealKey(), NewUid());
            var body = VbtcTestContracts.VaultContractData(vault, owner, AddressOf(key), why.Contains("no key, only") ? "" : why.Contains("another way") ? "0x02" + key.ToUpperInvariant() : key);
            Stored(why.Contains("costs more") ? ContractOwnReadsTests.OverTheReadLimits(body) : body, vault, owner);
            if (why.Contains("watches")) Watched(vault);
            if (why.Contains("fails")) _failing.Add(BodyOf(vault));
            StoredFailing(owner);
            Junk(3, owner, 1);                                                         // (text that cannot be unpacked)
            OldShare("a session of its", "02" + key);
            OldShare("an abandoned one", RealKey());
            AskUntilAllAreRead();
            Assert.DoesNotContain(vault, FrostKeyShareBinding.VaultsCarrying(key));

            Assert.Equal(1, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime()));
            Assert.Equal("a session of its", Assert.Single(SharesLeft()));
            Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime()));

            if (!why.Contains("fails")) return;
            lock (_failing) _failing.Clear();                                          // the fault has passed: the share is there to be bound
            Interlocked.Add(ref _now, 7_200_000);
            Assert.Equal(vault, Assert.Single(FrostKeyShareBinding.VaultsCarrying(key)));
            Assert.Equal(1, FrostKeyShareBinding.BindSessionShares().Bound);
        }

        /// <summary>A vault names one key. A contract that names a great many keeps the shares of the first few, not of all.</summary>
        [Fact]
        public async Task AContractThatNamesManyKeys_KeepsTheSharesOfAFew()
        {
            await Start();
            Globals.IsResyncing = false;
            var keys = Enumerable.Range(0, 40).Select(_ => RealKey()).ToList();
            var uid = NewUid();
            Stored(VbtcTestContracts.BuildContractData(uid, Casters[0].Address, null, "Picture", string.Join(" ", keys)), uid, Casters[0].Address);
            for (var i = 0; i < keys.Count; i++) OldShare($"session {i:00}", keys[i]);
            AskUntilAllAreRead();
            Assert.Equal(keys.Count - KeysNamedOnChain.MostOfOneContract, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime()));
            Assert.Equal(Enumerable.Range(0, KeysNamedOnChain.MostOfOneContract).Select(i => $"session {i:00}"), SharesLeft());
        }

        /// <summary>
        /// The text of the contracts is read only when there is a share to delete, some of it at a time with the stores let go of between.
        /// Nothing is deleted before all of it was read, that of a contract made meanwhile too, nor when this node fails to read it.
        /// </summary>
        [Fact]
        public async Task TheTextOfTheContracts_IsReadAStepAtATime_AndToItsEnd()
        {
            await Start();
            Globals.IsResyncing = false;
            var (owner, key) = (Casters[0].Address, RealKey());
            OldShare("a session of a vault's", Key('7'));
            var bound = StoredVault(owner, groupKey: Key('7'));
            for (var i = 0; i < 6; i++) StoredNft(owner);
            AskUntilAllAreRead();                                                      // (and the share is bound to its vault)
            // The relabel queues a backup. Let its local reads finish before counting the cleanup's own reader.
            Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.InsideForTests == 0, TimeSpan.FromSeconds(10)));
            var rows = 0;
            ChangeOrder.RowReadForTests = () => rows++;
            Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime()));
            Assert.Equal(0, rows);                                                     // no share to delete

            OldShare("a session of a later vault's", key);
            OldShare("an abandoned one", RealKey());
            ChangeOrder.RowReadForTests = () => throw new System.IO.IOException("the disk");
            Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime()));
            Assert.Equal(3, SharesLeft().Count());

            var (steps, inStep) = (0, false);
            VBTCChainView.PassShare.ClockMs = VaultKeyDirectory.ClockMs = () => Interlocked.Add(ref _now, 100); // three contracts a step
            ChangeOrder.RowReadForTests = () => { Assert.Equal(1, DbBackgroundWork.InsideForTests); inStep = true; };
            var deleting = FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1);
            var vault = NewUid();
            Assert.False(deleting.IsCompleted);                                        // its first step is over, and it rests
            var later = VbtcTestContracts.VaultContractData(vault, owner, AddressOf(key), key);
            lock (_failing) _failing.Add(later);
            Stored(later, vault, owner);
            for (var i = 0; i < 6; i++) StoredNft(owner);                              // (more than one question for the vaults' keys takes in)
            while (!deleting.IsCompleted)
            {
                if (inStep && DbBackgroundWork.InsideForTests == 0) { steps++; inStep = false; }
                await Task.Delay(5);
            }
            Assert.Equal(1, await deleting);
            Assert.True(steps >= 2, $"{steps} steps");
            Assert.Equal(new[] { bound, "a session of a later vault's" }, SharesLeft());
        }

        /// <summary>
        /// A vault that a block brings after the text was read to its end, as the vaults' keys are asked for the last time, keeps its share when
        /// its code fails; so does one of more contracts than a step reads.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(8)]
        public async Task TheShareOfAVault_IsKept_WhenTheVaultComesAsTheLastLookIsTaken(int othersBeforeIt)
        {
            await Start();
            Globals.IsResyncing = false;
            var (owner, key, vault) = (Casters[0].Address, RealKey(), NewUid());
            StoredNft(owner);
            LookAtAll();
            var body = VbtcTestContracts.VaultContractData(vault, owner, AddressOf(key), key);
            _failing.Add(body);
            OldShare("a session of the vault's", key);
            OldShare("an abandoned one", RealKey());
            VBTCChainView.PassShare.ClockMs = () => Interlocked.Add(ref _now, 100);    // three contracts a step
            var (priorKeys, asked) = (FrostKeyShareBinding.OnChainVaultKeys, 0);
            try
            {
                FrostKeyShareBinding.OnChainVaultKeys = () =>
                {
                    var keys = priorKeys();
                    if (++asked != 2) return keys;
                    for (var i = 0; i < othersBeforeIt; i++) StoredNft(owner);
                    Stored(body, vault, owner);
                    return keys;
                };
                Assert.Equal(1, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1));
                Assert.True(asked >= 2);
            }
            finally { FrostKeyShareBinding.OnChainVaultKeys = priorKeys; }
            Assert.Equal(new[] { "a session of the vault's" }, SharesLeft());
        }

        /// <summary>
        /// A day with more new contracts than one question for the vaults' keys takes in does not put the clean-up off: it asks again until
        /// they are read. A close of the stores that comes while it deletes does not wait for it.
        /// </summary>
        [Fact]
        public async Task ManyNewContracts_DoNotKeepTheSharesOfAbandonedCeremonies_AndACloseWaitsForNone()
        {
            await Start();
            Globals.IsResyncing = false;
            LookAtAll();
            for (var i = 0; i < 12; i++) StoredNft(Casters[0].Address);
            for (var i = 0; i < 5; i++) OldShare($"session {i}", RealKey());
            Assert.Throws<VaultKeyDirectory.NotReadYetException>(() => FrostKeyShareBinding.OnChainVaultKeys());
            VaultKeyDirectory.ClockMs = () => Interlocked.Add(ref _now, 100);

            var (priorKeys, asked, closing) = (FrostKeyShareBinding.OnChainVaultKeys, 0, Task.CompletedTask);
            try
            {
                FrostKeyShareBinding.OnChainVaultKeys = () =>
                {
                    var keys = priorKeys();
                    if (++asked < 2) return keys;
                    closing = Task.Run(() => { using (DbBackgroundWork.BeginClose()) { } });   // as it is about to delete
                    Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.CloseRequested, 10_000));
                    return keys;
                };
                Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1));
                await closing;
                Assert.Equal((2, 5), (asked, SharesLeft().Count()));
            }
            finally { FrostKeyShareBinding.OnChainVaultKeys = priorKeys; }
            Assert.Equal(5, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1));
        }

        /// <summary>
        /// A share cannot be had back: a state that is wiped for a restore once the keys were read makes no vault's share an abandoned one.
        /// Once the state is there again the contracts are gone over again from the first.
        /// </summary>
        [Fact]
        public async Task TheSharesOfVaults_AreKept_WhenTheStateIsWipedWhileAbandonedOnesAreDeleted()
        {
            await Start();
            Globals.IsResyncing = false;
            var (owner, key, vault, unread) = (Casters[0].Address, RealKey(), StoredVault(Casters[0].Address, groupKey: Key('7')), NewUid());
            Stored(VbtcTestContracts.VaultContractData(unread, owner, AddressOf(key), key), unread, owner);
            var bodies = new[] { vault, unread }.Select(uid => (uid, BodyOf(uid))).ToList();
            _failing.Add(BodyOf(unread));
            LookAtAll();
            foreach (var (uid, of) in new[] { (vault, Key('7')), ("a session of its", Key('7')), ("a session of the unread one's", key), ("an abandoned one", RealKey()) }) OldShare(uid, of);
            var (priorKeys, asked) = (FrostKeyShareBinding.OnChainVaultKeys, 0);
            try
            {
                FrostKeyShareBinding.OnChainVaultKeys = () =>
                {
                    Interlocked.Add(ref _now, 10_000);
                    if (++asked == 4)                                                  // restored
                    {
                        Assert.Equal((0, 4), (SmartContractStateTrei.GetSCST().Count(), SharesLeft().Count()));
                        foreach (var (uid, body) in bodies) Stored(body, uid, owner);
                        StateTreiStatusService.SetSynced(Tip);
                    }
                    var keys = priorKeys();
                    if (asked > 1) return keys;
                    StateTreiStatusService.SetIncompleteApply("the state is wiped");
                    BlockRollbackUtility.WipeChainDerivedState();
                    return keys;
                };
                Assert.Equal(1, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1));
                Assert.InRange(asked, 5, 20);
            }
            finally { FrostKeyShareBinding.OnChainVaultKeys = priorKeys; }
            Assert.Equal(new[] { vault, "a session of its", "a session of the unread one's" }, SharesLeft());
        }

        /// <summary>
        /// A state that is replaced as the last list of abandoned shares is made can have a vault under a number that was read before, and its
        /// text was not: the contracts are gone over again from the first, and the vault's share is kept though its code fails.
        /// </summary>
        [Fact]
        public async Task TheShareOfAVault_IsKept_WhenTheStateIsReplacedAsTheLastLookIsTaken()
        {
            await Start();
            Globals.IsResyncing = false;
            var (owner, key, vault) = (Casters[0].Address, RealKey(), NewUid());
            for (var i = 0; i < 3; i++) StoredNft(owner);
            LookAtAll();
            var before = SmartContractStateTrei.HeadersAfter(0).Select(c => (c.Id, c.SmartContractUID, c.ContractData)).ToList();
            var body = VbtcTestContracts.VaultContractData(vault, owner, AddressOf(key), key);
            _failing.Add(body);
            OldShare("a session of the vault's", key);
            OldShare("an abandoned one", RealKey());
            var (priorKeys, asked) = (FrostKeyShareBinding.OnChainVaultKeys, 0);
            try
            {
                FrostKeyShareBinding.OnChainVaultKeys = () =>
                {
                    Interlocked.Add(ref _now, 10_000);
                    var keys = priorKeys();
                    if (++asked != 2) return keys;
                    StateTreiStatusService.SetIncompleteApply("the state is wiped");
                    BlockRollbackUtility.WipeChainDerivedState();
                    foreach (var (id, uid, data) in before.Skip(1).Prepend((before[0].Id, vault, body)))
                        SmartContractStateTrei.GetSCST().Insert(new SmartContractStateTrei { Id = id, SmartContractUID = uid, ContractData = data, MinterAddress = owner, OwnerAddress = owner });
                    StateTreiStatusService.SetSynced(Tip);
                    return keys;
                };
                Assert.Equal(1, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1));
                Assert.True(asked >= 4, $"asked {asked} times");
            }
            finally { FrostKeyShareBinding.OnChainVaultKeys = priorKeys; }
            Assert.Equal(new[] { "a session of the vault's" }, SharesLeft());
        }

        /// <summary>A close of the stores that comes while the clean-up looks its shares up, or as it is about to delete the first, ends it there.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ACloseOfTheStores_EndsTheCleanUp_WhereItIs(int look)
        {
            await Start();
            Globals.IsResyncing = false;
            StoredNft(Casters[0].Address);
            LookAtAll();
            for (var i = 0; i < 5; i++) OldShare($"session {i}", RealKey());
            var (priorKeys, asked, steps, closing) = (FrostKeyShareBinding.OnChainVaultKeys, 0, 0, Task.CompletedTask);
            void Close()
            {
                closing = Task.Run(() => { using (DbBackgroundWork.BeginClose()) { } });
                Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.CloseRequested, 10_000));
            }
            VBTCChainView.PassShare.ClockMs = () =>                                    // asked as a step over the contracts' text begins
            {
                if (++steps == 1 && asked == 2) Close();                               // (the step after the last list: it has nothing left to read)
                return Interlocked.Read(ref _now);
            };
            try
            {
                FrostKeyShareBinding.OnChainVaultKeys = () =>
                {
                    var keys = priorKeys();
                    asked++;
                    steps = 0;
                    if (look == 1) Close();
                    return keys;
                };
                Assert.Equal(0, await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1));
                await closing;
            }
            finally { FrostKeyShareBinding.OnChainVaultKeys = priorKeys; }
            Assert.Equal((look, 5), (asked, SharesLeft().Count()));
            if (look == 1) Assert.Equal(0, steps);                                     // it looked none of them up, so there was no text to read for them
            else Assert.InRange(steps, 1, 2);
        }

        /// <summary>
        /// A clean-up that does not get to the end of the contracts' text in its time ends all the same, and deletes nothing. The next one
        /// goes on from there with what is known by then: the vault named on the first day keeps its share.
        /// </summary>
        [Fact]
        public async Task ACleanUpThatRunsOutOfTime_Ends_AndTheNextGoesOnFromThere()
        {
            await Start();
            Globals.IsResyncing = false;
            var (owner, key, vault) = (Casters[0].Address, RealKey(), NewUid());
            var body = VbtcTestContracts.VaultContractData(vault, owner, AddressOf(key), key);
            _failing.Add(body);
            Stored(body, vault, owner);
            for (var i = 0; i < 6; i++) StoredNft(owner);
            var contracts = SmartContractStateTrei.GetSCST().Count();
            LookAtAll();
            OldShare("a session of the vault's", key);
            OldShare("an abandoned one", RealKey());
            ChangeOrder.RowReadForTests = () => Interlocked.Add(ref _now, FrostKeyBackupService.MostTextMs / 2); // so a step reads one contract, and a run ends after a few

            var (deleted, runs) = (0, 0);
            while (deleted == 0 && runs < 2 * contracts)
            {
                Assert.Equal(2, SharesLeft().Count());
                deleted = await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 1);
                Assert.Equal(deleted == 0 ? TimeSpan.FromMinutes(10) : TimeSpan.FromDays(1), FrostKeyBackupService.UntilNextCleanUp);
                runs++;
            }
            Assert.Equal(1, deleted);
            Assert.InRange(runs, 2, contracts);
            Assert.Equal(new[] { "a session of the vault's" }, SharesLeft());
        }

        [Fact]
        public async Task TheBindingAfterAStart_WaitsForEveryContract_ThenBinds()
        {
            await Start();
            for (var i = 0; i < 10; i++) StoredVault(Casters[0].Address);
            var vault = StoredVault(Casters[0].Address, groupKey: Key('7'));
            var share = Share(Key('7'));
            VaultKeyDirectory.ClockMs = () => Interlocked.Add(ref _now, 100);
            Globals.IsChainSynced = true;
            var result = await FrostKeyShareBinding.RunOnceWhenSyncedAsync(new CancellationTokenSource(60_000).Token, pollMilliseconds: 1);
            Assert.Equal((1, false), (result!.Bound, result.ContractsNotReadYet));
            Assert.Equal(vault, FrostValidatorKeyStore.GetAllKeyPackages().Single(r => r.Id == share.Id).SmartContractUID);
            Assert.True(FrostKeyShareBinding.Report(Me).Ok);
        }
    }
}
