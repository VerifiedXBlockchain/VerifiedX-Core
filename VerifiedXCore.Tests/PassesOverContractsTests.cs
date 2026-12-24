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
    /// clock is the test's: each time a contract's code is run it goes on by <see cref="ReadMs"/>.
    /// </summary>
    public class PassesOverContractsTests : MembershipChainTestBase
    {
        private const int ReadMs = 200;
        private const string Me = "xValidatorMe";

        private readonly (long, long, long, long) _prior = (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight, Globals.VaultLedgerHeight);
        private readonly (Func<long>, Func<long>, Func<long>) _priorClocks = (VBTCChainView.PassShare.ClockMs, VaultKeyDirectory.ClockMs, VBTCService.DecompileClockMs);
        private readonly ConcurrentDictionary<string, int> _reads = new();
        private readonly HashSet<string> _failing = new();
        private long _now = 1_000_000;

        public PassesOverContractsTests()
        {
            (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight) = (long.MaxValue, 1, 1);
            SmartContractMain.ForgetRefusedReads();
            FrostKeyShareBinding.ResetForTests();
            VBTCChainView.PassShare.ClockMs = VaultKeyDirectory.ClockMs = VBTCService.DecompileClockMs = () => Interlocked.Read(ref _now);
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
            (VBTCChainView.PassShare.ClockMs, VaultKeyDirectory.ClockMs, VBTCService.DecompileClockMs) = _priorClocks;
            (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight, Globals.VaultLedgerHeight) = _prior;
            FrostKeyShareBinding.ResetForTests();
            SmartContractMain.ForgetRefusedReads();
            base.Dispose();
        }

        private static int _uids;
        private static string NewUid() => $"0f{Interlocked.Increment(ref _uids):x30}:{TimeUtil.GetTime()}";
        private static string Key(char c) => "02" + new string(c, 64);

        private int Reads => _reads.Values.Sum();
        /// <summary>The time this test's contracts were run for while <paramref name="work"/> ran.</summary>
        private async Task<(T Result, int Ms)> Timed<T>(Func<Task<T>> work)
        {
            var before = Reads;
            var result = await work();
            return (result, (Reads - before) * ReadMs);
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

        private static string StoredVault(string owner, string? holder = null, string? groupKey = null)
        {
            var uid = NewUid();
            return Stored(VbtcTestContracts.VaultContractData(uid, owner, "bc1q" + uid[..32].PadLeft(38, '4'), groupKey ?? "02" + uid[..32] + uid[..32]), uid, owner, holder);
        }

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
            ScriptHex = uid[..32], SmartContractUID = uid, KeyUID = uid, DepositAddress = "bc1qwatched", Holders = new List<string>(), MinSigners = 1, CreatedAtVfxHeight = 1, GroupKeyHex = groupKey,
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
            var (vaults, answers, after) = (new List<string>(), 0, 0L);
            while (true)
            {
                var (text, ms) = await Timed(() => new VBTCController().GetContractList(address, after));
                var answer = JObject.Parse(text);
                Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
                Assert.InRange(ms, 0, mostMsAnAnswer);
                answers++;
                vaults.AddRange(answer["Contracts"]!.Select(c => (string)c["SmartContractUID"]!));
                if ((bool)answer["Complete"]!) { Assert.Equal(JTokenType.Null, answer["Next"]!.Type); return (vaults, answers); }
                Assert.True((long)answer["Next"]! > after);
                Assert.Contains($"after={answer["Next"]}", (string)answer["Message"]!);
                after = (long)answer["Next"]!;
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
            var most = VBTCChainView.PassShare.MostMs + 2 * ReadMs; // the last contract begun within the share, read twice (is it a vault, and which)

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
            var (listed, answers) = await WholeList(owner, VBTCChainView.PassShare.MostMs + 2 * ReadMs);
            Assert.Equal(mine, listed);
            Assert.True(answers > 1);
            Assert.All(theirs, uid => Assert.False(_reads.ContainsKey(BodyOf(uid))));
        }

        // ── What an address owns or holds (GetAllVBTCBalances, the transfer and withdrawal plans) ───────────────

        private static async Task<JObject> Balances(string address)
        {
            var answer = JObject.Parse(await new VBTCController().GetAllVBTCBalances(address));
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

            // A plan needs nothing of a watched vault's code, and its vaults are there however much is unread.
            Assert.Contains(watched, VBTCChainView.VaultsFor(holder, out var complete));
            Assert.False(complete);
            Assert.False(_reads.ContainsKey(BodyOf(watched)));

            var most = VBTCChainView.PassShare.MostMs + 2 * ReadMs;
            var (first, ms) = await Timed(() => Balances(holder));
            Assert.InRange(ms, ReadMs, most);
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
                Assert.InRange(ms, 0, most);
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
            for (var i = 0; i < 24; i++) StoredNft(holder);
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

        /// <summary>The lookups run on their indexes, and an owner or a holder too long for an index key is written as before.</summary>
        [Fact]
        public async Task AnOwnerOrHolderOfAnyLength_IsStored_AndTheLookupsUseTheirIndexes()
        {
            await Start();
            foreach (var text in new[] { new string('\u4e16', 128), new string('\u4e16', 129), new string('x', 5_000), null })
            {
                var uid = NewUid();
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = "c", MinterAddress = "m", OwnerAddress = text! });
                Assert.Equal(text, SmartContractStateTrei.GetSmartContractHeader(uid)!.OwnerAddress);
                if (text != null) Assert.Equal(text.Length <= 128, SmartContractStateTrei.HeadersAfter(0, text).Any(c => c.SmartContractUID == uid));
                var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                state.OwnerAddress = "xAnotherOwner";
                SmartContractStateTrei.UpdateSmartContract(state);
                Assert.Contains(SmartContractStateTrei.HeadersAfter(0, "xAnotherOwner"), c => c.SmartContractUID == uid);
                if (text == null) continue;
                VaultLedgerStore.Entries().Insert(new VaultLedgerEntry { Id = uid, ContractUid = uid, Address = text, Balance = 1M });
                Assert.Equal(text.Length <= 128, VaultLedgerStore.MovedLedgersNaming(text).Contains(uid));
            }
            string IndexOf(ILiteQueryableResult<BsonDocument> query) => (string)query.GetPlan()["index"]["name"];
            var db = DbContext.DB_SmartContractStateTrei;
            Assert.Equal(SmartContractStateTrei.OwnerInOrderIndexName, IndexOf(db.GetCollection(DbContext.RSRV_SCSTATE_TREI).Query()
                .Where(BsonExpression.Create(SmartContractStateTrei.OwnerInOrderIndexExpression + " BETWEEN @0 AND @1", "a", "b"))));
            Assert.Equal(VaultLedgerStore.HolderIndexName, IndexOf(db.GetCollection(VaultLedgerStore.CollectionName).Query()
                .Where(BsonExpression.Create(VaultLedgerStore.HolderIndexExpression + " = @0", "a"))));
        }

        [Fact]
        public async Task AnOwnersContracts_AreGoneOverInTheirOrder_PastWhatOneQueryTakes()
        {
            await Start();
            var mine = new List<string>();
            for (var i = 0; i < 150; i++)
            {
                mine.Add(Stored("c", NewUid(), "xManyOwner"));
                if (i % 3 == 0) Stored("c", NewUid(), "xmanyowner");
            }
            var all = SmartContractStateTrei.HeadersAfter(0).Select(c => c.SmartContractUID).ToList();
            Assert.Equal(all.Count, all.Distinct().Count());
            Assert.Equal(mine, all.Where(mine.Contains));
            Assert.Equal(all, SmartContractStateTrei.StatesInOrder().Select(s => s.SmartContractUID));
            var found = SmartContractStateTrei.HeadersAfter(0, "xManyOwner").Where(c => c.OwnerAddress == "xManyOwner").ToList();
            Assert.Equal(mine, found.Select(c => c.SmartContractUID));
            Assert.Equal(mine.Skip(100), SmartContractStateTrei.HeadersAfter(found[99].Id, "xManyOwner").Where(c => c.OwnerAddress == "xManyOwner").Select(c => c.SmartContractUID));
        }

        // ── The vault that carries a key share's key (binding, signing) ────────────────────────────────────────

        private const int MostMsAStep = VaultKeyDirectory.StepMs + 2 * ReadMs;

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

            lock (_failing) _failing.Clear();                                          // the fault has passed
            Interlocked.Add(ref _now, 61_000);
            Assert.Contains(vault, FrostKeyShareBinding.VaultsCarrying(Key('7')));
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

        /// <summary>A state taken back, rebuilt or restored is gone over again, and gives no answer while it is not whole.</summary>
        [Fact]
        public async Task AStateTakenBack_IsGoneOverAgain()
        {
            await Start();
            var owner = Casters[0].Address;
            var (vault, orphan) = (StoredVault(owner, groupKey: Key('7')), StoredVault(owner, groupKey: Key('8')));
            Share(Key('7'));
            AskUntilAllAreRead();
            Assert.Single(FrostKeyShareBinding.VaultsCarrying(Key('8')));

            var applied = StateData.StateAppliedThrough;
            StateTreiStatusService.SetFailed("a restore");
            Assert.Throws<VaultKeyDirectory.NotReadYetException>(() => FrostKeyShareBinding.VaultsCarrying(Key('7')));
            StateData.NoteStateAppliedThrough(applied - 1);
            SmartContractStateTrei.GetSCST().DeleteMany(x => x.SmartContractUID == orphan);
            StateTreiStatusService.SetSynced(applied);
            Interlocked.Add(ref _now, 10_000);
            var before = Reads;
            Assert.Equal(vault, Assert.Single(FrostKeyShareBinding.VaultsCarrying(Key('7'))));
            Assert.Empty(FrostKeyShareBinding.VaultsCarrying(Key('8')));
            Assert.Equal(before, Reads);                                               // what was read of the code is still kept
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
