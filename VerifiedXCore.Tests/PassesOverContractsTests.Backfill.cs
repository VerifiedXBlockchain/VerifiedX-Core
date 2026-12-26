using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The pass at each start over the contracts of the wallet's own addresses (VBTCService.BackfillLocalVBTCContracts), which anyone can
    /// send any number of: start-up does not wait for it, it runs a contract's code once and not at every start, it reads no contract of
    /// anyone else, and it leaves the node to its blocks.
    /// </summary>
    public partial class PassesOverContractsTests
    {
        /// <summary>A chain with a wallet on this node. Returns the wallet's address.</summary>
        private async Task<string> StartWallet()
        {
            await Start();
            AccountData.GetAccounts().InsertSafe(new Account { Address = Casters[0].Address, PublicKey = Casters[0].Pub, PrivateKey = "00", Balance = 0M });
            return Casters[0].Address;
        }

        /// <summary>A start of the node: what earlier reads left in memory is gone. The pass, and how often it ran the code of each contract.</summary>
        private async Task<((int Scanned, int LocalInvolvement, int Created, int SkippedExisting) Did, Func<IEnumerable<string>, int> Reads)> StartUpPass()
        {
            ForgetWhatWasRead();
            var did = await VBTCService.BackfillLocalVBTCContracts().WaitAsync(TimeSpan.FromSeconds(60));
            return (did, uids => uids.Sum(uid => _reads.GetValueOrDefault(BodyOf(uid))));
        }

        /// <summary>As a start of the node does.</summary>
        private void ForgetWhatWasRead()
        {
            var cache = typeof(VBTCService).GetField("_vbtcV2ContractCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            cache.GetType().GetMethod("Clear")!.Invoke(cache, null);
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            SmartContractMain.ForgetRefusedReads();
            _reads.Clear();
        }

        /// <summary>From here on a contract's code waits to run until <see cref="Release"/>.</summary>
        private sealed class HeldReads : IDisposable
        {
            private readonly Action<string> _read = SmartContractMain.DecompileForTests!;
            private readonly ManualResetEventSlim _go = new();
            private int _atOnce;
            public int Begun, MostAtOnce;
            public HeldReads() => SmartContractMain.DecompileForTests = body =>
            {
                Interlocked.Increment(ref Begun);
                MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _atOnce));
                _go.Wait(TimeSpan.FromSeconds(30));
                Interlocked.Decrement(ref _atOnce);
                _read(body);
            };
            public void Release() => _go.Set();
            public void Dispose() { _go.Set(); SmartContractMain.DecompileForTests = _read; }
        }

        private static async Task Until(Func<bool> done, string what)
        {
            for (var i = 0; i < 2_000 && !done(); i++) await Task.Delay(10);
            Assert.True(done(), what);
        }

        [Fact]
        public async Task TheStartUpPass_HoldsNothingUp()
        {
            var me = await StartWallet();
            var sent = Enumerable.Range(0, 3).Select(_ => StoredNft(me)).ToList();
            var vault = StoredVault(me);
            using var held = new HeldReads();
            var pass = VBTCService.BackfillLocalVBTCContracts();       // as Program calls it: start-up goes on with none of the code run
            Assert.Empty(_reads);
            Assert.False(pass.IsCompleted);
            await Until(() => held.Begun == 1, "the pass runs");
            held.Release();
            Assert.Equal((4, 4, 1, 0), await pass.WaitAsync(TimeSpan.FromSeconds(60)));
            Assert.NotNull(VBTCContractV2.GetContract(vault));
            Assert.Equal(1, held.MostAtOnce);
        }

        [Fact]
        public async Task TheCodeOfAContractAnAddressWasSent_IsNotRunAgainAtEveryStart()
        {
            var me = await StartWallet();
            var other = Casters[1].Address;
            var (sent, others) = (Enumerable.Range(0, 5).Select(_ => StoredNft(me)).ToList(), Enumerable.Range(0, 5).Select(_ => StoredNft(other)).ToList());
            var (owned, held, theirs) = (StoredVault(me), StoredVault(other, me), StoredVault(other));

            var (did, reads) = await StartUpPass();
            Assert.Equal((7, 7, 2, 0), did);
            Assert.All(sent, uid => Assert.Equal(1, reads(new[] { uid })));
            Assert.Equal(0, reads(others.Append(theirs)));
            Assert.NotNull(VBTCContractV2.GetContract(owned));
            Assert.NotNull(VBTCContractV2.GetContract(held));
            Assert.Null(VBTCContractV2.GetContract(theirs));

            // The next start looks once at the records this one wrote; from then on no code is run at all.
            Assert.Equal(0, (await StartUpPass()).Reads(sent));
            (did, _) = await StartUpPass();
            Assert.Equal((7, 7, 0, 2), did);
            Assert.Empty(_reads);

            // One more came: it alone is run.
            var late = StoredNft(me);
            (_, reads) = await StartUpPass();
            Assert.Equal((1, 1), (Reads, reads(new[] { late })));
        }

        /// <summary>What was found holds for the code and the record it was found of.</summary>
        [Fact]
        public async Task AContractIsLookedAtAgain_WhenItsCodeOrTheWalletsRecordOfItChanged()
        {
            var me = await StartWallet();
            var (nft, vault) = (StoredNft(me), StoredVault(me));
            for (var i = 0; i < 2; i++) await StartUpPass();
            await StartUpPass();
            Assert.Empty(_reads);

            // Its balance, which this node writes all the time, is nothing the pass looks at.
            VBTCContractV2.UpdateBalance(vault, 0.5M);
            Assert.Equal(0.5M, VBTCContractV2.GetContract(vault)!.Balance);
            await StartUpPass();
            Assert.Empty(_reads);

            // The key of the record is no longer the vault's: it is filled from the chain again.
            var record = VBTCContractV2.GetContract(vault)!;
            var key = record.FrostGroupPublicKey;
            record.FrostGroupPublicKey = Key('9');
            VBTCContractV2.GetDb().UpdateSafe(record);
            await StartUpPass();
            Assert.Equal(key, VBTCContractV2.GetContract(vault)!.FrostGroupPublicKey);

            // The record is gone: it is made again.
            for (var i = 0; i < 2; i++) await StartUpPass();
            VBTCContractV2.GetDb().DeleteManySafe(x => x.SmartContractUID == vault);
            Assert.Equal(1, (await StartUpPass()).Did.Created);

            // The contract has other code.
            var contract = SmartContractStateTrei.GetSmartContractState(nft)!;
            contract.ContractData = VbtcTestContracts.BuildContractData(nft, me, null, "Another picture");
            SmartContractStateTrei.UpdateSmartContract(contract);
            Assert.Equal(1, (await StartUpPass()).Reads(new[] { nft }));

            // Another build of the node may read it otherwise; another day does not.
            for (var i = 0; i < 2; i++) await StartUpPass();
            Assert.Empty(_reads);
            var (version, build) = (Globals.CLIVersion, LocalVaultCheck.Build);
            try
            {
                Globals.CLIVersion = "tomorrow's";
                Assert.Equal(0, (await StartUpPass()).Reads(new[] { nft }));
                LocalVaultCheck.Build = "next";
                Assert.Equal(1, (await StartUpPass()).Reads(new[] { nft }));
            }
            finally { (Globals.CLIVersion, LocalVaultCheck.Build) = (version, build); }
        }

        /// <summary>
        /// Code that could not be read is run again after a wait that doubles, up to a week: for a fault of this node it is soon read, and for
        /// code that never can be it is not run at each start. A vault the chain watches is tried each time.
        /// </summary>
        [Fact]
        public async Task CodeThatCouldNotBeRead_IsRunAgainAfterAWaitThatDoubles_AWatchedVaultsAtOnce()
        {
            var me = await StartWallet();
            var (failing, watched) = (StoredFailing(me), StoredVault(me));
            Watched(watched);
            lock (_failing) _failing.Add(BodyOf(watched));
            var (clock, now) = (LocalVaultCheck.Now, 1_000_000L);
            try
            {
                LocalVaultCheck.Now = () => now;
                async Task<(bool Failing, bool Watched)> Ran() => (await StartUpPass()) is var (_, reads) ? (reads(new[] { failing }) > 0, reads(new[] { watched }) > 0) : default;
                Assert.Equal((true, true), await Ran());
                for (var wait = LocalVaultCheck.FirstWaitSeconds; ; wait = Math.Min(2 * wait, LocalVaultCheck.LongestWaitSeconds))
                {
                    now += wait - 1;
                    Assert.Equal((false, true), await Ran());
                    now += 1;
                    Assert.Equal((true, true), await Ran());
                    if (wait == LocalVaultCheck.LongestWaitSeconds) break;
                }
                now -= 30L * 86_400;                                                              // the machine's clock is set right again
                Assert.Equal((true, true), await Ran());

                // Who asks for it does not wait for more than a minute.
                async Task<(bool Failing, int NotRead)> Asked()
                {
                    _reads.Clear();
                    SmartContractMain.ForgetRefusedReads();
                    var answer = await Resync();
                    Assert.True((bool)answer["Complete"]!);
                    Assert.Contains("could not be read", (string)answer["Message"]!);
                    return (_reads.ContainsKey(BodyOf(failing)), (int)answer["CouldNotBeRead"]!);
                }
                now += LocalVaultCheck.FirstWaitSeconds - 1;
                Assert.Equal((false, 2), await Asked());
                now += 1;
                Assert.Equal((true, 2), await Asked());
                Assert.Equal((false, 2), await Asked());

                lock (_failing) _failing.Clear();                                                  // the fault passed
                Assert.Equal(1, (await StartUpPass()).Did.Created);
                Assert.NotNull(VBTCContractV2.GetContract(watched));
            }
            finally { LocalVaultCheck.Now = clock; }
        }

        /// <summary>The vaults the chain watches do not wait for the contracts others sent, however many.</summary>
        [Fact]
        public async Task TheVaultsTheChainWatches_ComeFirst()
        {
            var me = await StartWallet();
            for (var i = 0; i < 6; i++) StoredNft(me);
            var watched = StoredVault(me);
            Watched(watched);
            for (var i = 0; i < 6; i++) StoredNft(me);
            var before = -1;
            var read = SmartContractMain.DecompileForTests!;
            SmartContractMain.DecompileForTests = body =>
            {
                if (body == BodyOf(watched) && before < 0) before = Reads;
                read(body);
            };
            Assert.Equal((13, 13, 1, 0), (await StartUpPass()).Did);
            Assert.Equal(0, before);
        }

        /// <summary>However many contracts are on chain, the pass goes over those of its own addresses only.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ThePass_ReadsNoContractOfOthers(bool ledgerMoved)
        {
            var me = await StartWallet();
            StoredNft(me);
            var held = StoredVault(Casters[1].Address, me);
            for (var i = 0; i < 3; i++) StoredVault(Casters[1].Address, Casters[2].Address);
            if (ledgerMoved) MoveLedgers();
            for (var i = 0; i < 2; i++) await StartUpPass();
            Assert.NotNull(VBTCContractV2.GetContract(held));
            var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI);
            DbContext.DB_SmartContractStateTrei = db;
            async Task<int> Documents()
            {
                counted.Clear();
                Assert.Equal((2, 2, 0, 1), (await StartUpPass()).Did);
                return counted.Read(DbContext.RSRV_SCSTATE_TREI) + counted.Read(Bitcoin.Attestation.VaultLedgerStore.CollectionName);
            }
            var few = await Documents();
            Junk(400, "xSomeoneElse", 1);
            Junk(400, me.ToLowerInvariant() + "x", 1);
            var many = await Documents();
            Assert.True(few == many && many < 30, $"{few} documents with few contracts, {many} with many:\n{string.Join("\n", counted.Plans)}");
        }

        /// <summary>After each step, which one contract may take longer than, nothing is read for three times as long, and nothing of the stores is held.</summary>
        [Fact]
        public async Task TheStartUpPass_RestsAfterEachStep()
        {
            var me = await StartWallet();
            for (var i = 0; i < 6; i++) StoredNft(me);
            var (clock, rest, rests) = (VBTCService.BackfillClockMs, VBTCService.BackfillRest, new List<(int Reads, double Ms, int Inside)>());
            try
            {
                VBTCService.BackfillClockMs = () => Interlocked.Read(ref _now);
                VBTCService.BackfillRest = time => { rests.Add((Reads, time.TotalMilliseconds, DbBackgroundWork.InsideForTests)); return Task.CompletedTask; };
                Assert.Equal((6, 6, 0, 0), (await StartUpPass()).Did);
            }
            finally { (VBTCService.BackfillClockMs, VBTCService.BackfillRest) = (clock, rest); }
            Assert.Equal(new[] { 2, 4, 6 }, rests.Select(r => r.Reads));                           // (a read takes the test's clock on by less than a step, two by more)
            Assert.All(rests, r => Assert.True(r.Ms >= 3 * 2 * ReadMs, $"{r.Ms}"));
            Assert.All(rests, r => Assert.Equal(0, r.Inside));
        }

        /// <summary>No code is run for the pass while a block is judged or applied, for as long as a request's read would wait.</summary>
        [Fact]
        public async Task ThePass_GivesWayToBlocks()
        {
            var me = await StartWallet();
            var settled = StoredNft(me);
            await StartUpPass();
            var sent = StoredNft(me);
            var givesWay = ContractRequestReads.GivesWayMs;
            try
            {
                ContractRequestReads.GivesWayMs = 60_000;
                Task pass;
                var block = ContractReadScope.Suspend();
                try
                {
                    Assert.True(ContractReadScope.BlockAtWork);
                    pass = StartUpPass();
                    await Task.Delay(500);
                    Assert.False(pass.IsCompleted);
                    Assert.Empty(_reads);
                    Assert.Equal(0, DbBackgroundWork.InsideForTests);
                }
                finally { block.Dispose(); }
                await pass;
                Assert.Equal((1, 1, 0), (Reads, _reads.GetValueOrDefault(BodyOf(sent)), _reads.GetValueOrDefault(BodyOf(settled))));

                // It does not wait for ever: a node that catches up judges one block after another.
                ContractRequestReads.GivesWayMs = 50;
                var more = StoredNft(me);
                using (ContractReadScope.Suspend()) Assert.Equal(1, (await StartUpPass()).Reads(new[] { more }));
            }
            finally { ContractRequestReads.GivesWayMs = givesWay; }
        }

        /// <summary>The state was taken back while the pass went on: it goes over it again, and finds what is there now.</summary>
        [Fact]
        public async Task AStateThatWasTakenBack_IsGoneOverAgain()
        {
            var me = await StartWallet();
            for (var i = 0; i < 3; i++) StoredNft(me);
            var (read, vault) = (SmartContractMain.DecompileForTests!, "");
            SmartContractMain.DecompileForTests = body =>
            {
                read(body);
                if (vault.Length > 0) return;
                vault = StoredVault(me);                                                          // comes with the state as it is now
                StateData.NoteStateAppliedThrough(StateData.StateAppliedThrough);
            };
            var (did, _) = await StartUpPass();
            Assert.Equal((4, 4, 1, 0), did);
            Assert.NotNull(VBTCContractV2.GetContract(vault));
        }

        /// <summary>While the state is rebuilt nothing is read, and the pass goes on afterwards.</summary>
        [Fact]
        public async Task WhileTheStateIsReplaced_ThePassWaits()
        {
            var me = await StartWallet();
            StoredNft(me);
            StateTreiStatusService.SetRebuildStarted();
            Assert.True(StateTreiStatusService.IsBeingReplaced());
            var pass = StartUpPass();
            await Task.Delay(300);
            Assert.False(pass.IsCompleted);
            Assert.Empty(_reads);
            Assert.Equal(0, DbBackgroundWork.InsideForTests);
            StateTreiStatusService.SetSynced(Tip);
            Assert.Equal((1, 1, 0, 0), (await pass).Did);
        }

        /// <summary>What it waits for is no work to rest from: a state that takes an hour to put back is not followed by three hours of rest.</summary>
        [Fact]
        public async Task TheTimeThePassWaits_IsNoneItRestsFor()
        {
            var me = await StartWallet();
            for (var i = 0; i < 4; i++) StoredNft(me);
            var (clock, rest, rests) = (VBTCService.BackfillClockMs, VBTCService.BackfillRest, new List<double>());
            try
            {
                VBTCService.BackfillClockMs = () => Interlocked.Read(ref _now);
                VBTCService.BackfillRest = time => { rests.Add(time.TotalMilliseconds); return Task.CompletedTask; };
                StateTreiStatusService.SetRebuildStarted();
                var pass = StartUpPass();
                await Task.Delay(100);
                Interlocked.Add(ref _now, 3_600_000);
                StateTreiStatusService.SetSynced(Tip);
                Assert.Equal((4, 4, 0, 0), (await pass).Did);
            }
            finally { (VBTCService.BackfillClockMs, VBTCService.BackfillRest) = (clock, rest); }
            Assert.Equal(2, rests.Count);
            Assert.All(rests, ms => Assert.InRange(ms, 1, 10 * ReadMs));
        }

        /// <summary>Passes that are each too short to rest from do so together: asked for one after the other, they take no more of a core than one long one.</summary>
        [Fact]
        public async Task ShortPassesOneAfterTheOther_RestAsOneLongOneDoes()
        {
            var me = await StartWallet();
            var (clock, rest, rests) = (VBTCService.BackfillClockMs, VBTCService.BackfillRest, new List<double>());
            try
            {
                VBTCService.BackfillClockMs = () => Interlocked.Read(ref _now);
                VBTCService.BackfillRest = time => { rests.Add(time.TotalMilliseconds); return Task.CompletedTask; };
                for (var i = 1; i <= 6; i++)
                {
                    StoredNft(me);                                                                 // (its code takes less than a step to read; what was read before is known)
                    await Resync();
                    Assert.Equal(i / 2, rests.Count);
                }
            }
            finally { (VBTCService.BackfillClockMs, VBTCService.BackfillRest) = (clock, rest); }
            Assert.All(rests, ms => Assert.InRange(ms, 3 * 2 * ReadMs, 4 * 2 * ReadMs));
        }

        /// <summary>A machine that slept for hours while a contract was read did no work the pass has to rest from.</summary>
        [Fact]
        public async Task AMachineThatSleptDuringAStep_IsNotFollowedByHoursOfRest()
        {
            var me = await StartWallet();
            for (var i = 0; i < 2; i++) StoredNft(me);
            var (clock, rest, rests) = (VBTCService.BackfillClockMs, VBTCService.BackfillRest, new List<double>());
            var (read, slept) = (SmartContractMain.DecompileForTests!, false);
            SmartContractMain.DecompileForTests = body =>
            {
                read(body);
                if (!slept) Interlocked.Add(ref _now, 8 * 3_600_000);
                slept = true;
            };
            try
            {
                VBTCService.BackfillClockMs = () => Interlocked.Read(ref _now);
                VBTCService.BackfillRest = time => { rests.Add(time.TotalMilliseconds); return Task.CompletedTask; };
                Assert.Equal((2, 2, 0, 0), (await StartUpPass()).Did);
            }
            finally { (VBTCService.BackfillClockMs, VBTCService.BackfillRest) = (clock, rest); }
            Assert.True(slept);
            Assert.Equal(VBTCService.BackfillLongestRestMs, Assert.Single(rests));
        }

        /// <summary>The block that made a vault was taken back while its code was read: there is nothing to keep a record or a copy of.</summary>
        [Fact]
        public async Task AVaultWhoseBlockWasTakenBackWhileItWasRead_GetsNoRecord()
        {
            var me = await StartWallet();
            var vault = StoredVault(me);
            var (read, body) = (SmartContractMain.DecompileForTests!, BodyOf(vault));
            SmartContractMain.DecompileForTests = code =>
            {
                read(code);
                if (code == body && SmartContractStateTrei.GetSmartContractState(vault) is { } made) SmartContractStateTrei.DeleteSmartContract(made);
            };
            Assert.Equal((1, 1, 0, 0), (await StartUpPass()).Did);
            Assert.Null(SmartContractStateTrei.GetSmartContractHeader(vault));
            Assert.Null(VBTCContractV2.GetContract(vault));
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(vault));
        }

        /// <summary>Code that could not be read while the machine's clock was days ahead is not left alone for those days once the clock is right.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AClockThatIsSetBack_KeepsNoCodeFromBeingReadAgain(bool asked)
        {
            var me = await StartWallet();
            var failing = StoredFailing(me);
            var (clock, now) = (LocalVaultCheck.Now, 10_000_000L);
            async Task<bool> Ran()
            {
                if (!asked) return (await StartUpPass()).Reads(new[] { failing }) > 0;
                ForgetWhatWasRead();
                await Resync();
                return _reads.ContainsKey(BodyOf(failing));
            }
            try
            {
                LocalVaultCheck.Now = () => now;
                Assert.True(await Ran());
                Assert.False(await Ran());
                now -= 3 * 86_400;
                Assert.True(await Ran());                                                         // no wait is as long as what is left of this one
                now += LocalVaultCheck.FirstWaitSeconds - 1;
                Assert.False(await Ran());
            }
            finally { LocalVaultCheck.Now = clock; }
        }

        // ── A wallet that catches up ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// A start of the node, and a block for <paramref name="address"/>, with a transfer of each of <paramref name="named"/>, whose wallet work
        /// finds no place: the address is brought in line with the state behind it.
        /// </summary>
        private async Task CatchUp(string address, params string[] named)
        {
            ForgetWhatWasRead();
            var (most, hold) = (WalletContractWork.MostWaiting, new SemaphoreSlim(0));              // (not disposed: the piece below may still wait on it)
            try
            {
                using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                WalletContractWork.MostWaiting = 0;                                               // that one runs, and nothing may wait behind it
                using (WalletContractWork.BeginBlock())
                {
                    await WalletContractWork.RunAsync(address, () => Task.CompletedTask);
                    foreach (var uid in named)
                        await WalletContractWork.RunAsync(new Models.Transaction
                        {
                            ToAddress = address, TransactionType = TransactionType.NFT_TX,
                            Data = new JArray(new JObject { ["Function"] = "Transfer()", ["ContractUID"] = uid, ["ToAddress"] = address, ["Data"] = "x", ["Locators"] = "NA", ["MD5List"] = "NA" }).ToString(),
                        }, address, () => Task.CompletedTask);
                }
            }
            finally
            {
                WalletContractWork.MostWaiting = most;
                hold.Release();
            }
            await Until(() => !WalletContractWork.RunningForTests, "the wallet's work ends");
        }

        /// <summary>
        /// A wallet that catches up takes the contracts it misses, and runs no code to know again what it, or the pass at the start, found of
        /// the others: whether they are vaults. It reads no contract of anyone else. (Of a vault it holds some of and does not own the wallet
        /// keeps the record; the copy goes at each start and catch-up, StartupService.UpdateSCOwnership, and is read again.)
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public async Task AWalletThatCatchesUp_RunsNoCodeItKnows_AndReadsNoContractOfOthers(bool ledgerMoved, bool atTheStart)
        {
            var me = await StartWallet();
            var (sent, owned, held) = (Enumerable.Range(0, 3).Select(_ => StoredNft(me)).ToList(), StoredVault(me), StoredVault(Casters[1].Address, me));
            var others = Enumerable.Range(0, 3).SelectMany(_ => new[] { StoredNft(Casters[1].Address), StoredVault(Casters[1].Address, Casters[2].Address) }).ToList();
            if (ledgerMoved) MoveLedgers();
            if (atTheStart)
            {
                foreach (var uid in sent) SmartContractMain.SmartContractData.SaveReadCopy(SmartContractMain.ReadStored(uid, BodyOf(uid)), uid, BodyOf(uid));
                await StartUpPass();
            }
            else await CatchUp(me);
            Assert.All(sent.Append(owned).Append(held), uid => Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid)));
            Assert.All(new[] { owned, held }, uid => Assert.NotNull(VBTCContractV2.GetContract(uid)));

            var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI);
            DbContext.DB_SmartContractStateTrei = db;
            async Task<int> Documents()
            {
                counted.Clear();
                await CatchUp(me, sent[0], owned);
                Assert.Equal(BodyOf(held), Assert.Single(_reads.Keys));
                return counted.Read(DbContext.RSRV_SCSTATE_TREI) + counted.Read(Bitcoin.Attestation.VaultLedgerStore.CollectionName);
            }
            var few = await Documents();
            Junk(400, "xSomeoneElse", 1);
            Junk(400, me.ToLowerInvariant() + "x", 1);
            var many = await Documents();
            Assert.True(few == many && many < 60, $"{few} documents with few contracts, {many} with many:\n{string.Join("\n", counted.Plans)}");

            // Where the record is gone it is made again, and a contract that came meanwhile is taken: their code alone is run.
            VBTCContractV2.GetDb().DeleteManySafe(x => x.SmartContractUID == owned);
            var late = StoredNft(me);
            await CatchUp(me);
            Assert.NotNull(VBTCContractV2.GetContract(owned));
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(late));
            Assert.Equal(new[] { BodyOf(held), BodyOf(owned), BodyOf(late) }.OrderBy(b => b), _reads.Keys.OrderBy(b => b));
            await CatchUp(me);
            Assert.Equal(BodyOf(held), Assert.Single(_reads.Keys));
        }

        /// <summary>Code that cannot be read is not run at every catch-up either, but after a wait that doubles, as for the pass at the start; the contract is taken once it reads.</summary>
        [Fact]
        public async Task AWalletThatCatchesUp_LeavesCodeThatCouldNotBeRead_ForAWhile()
        {
            var me = await StartWallet();
            var (never, now) = (StoredFailing(me), StoredNft(me));
            lock (_failing) _failing.Add(BodyOf(now));
            var (clock, time) = (LocalVaultCheck.Now, 1_000_000L);
            async Task<int> Ran()
            {
                await CatchUp(me, never, now);
                return _reads.Count;
            }
            try
            {
                LocalVaultCheck.Now = () => time;
                Assert.Equal(2, await Ran());
                Assert.Equal(0, await Ran());
                time += LocalVaultCheck.FirstWaitSeconds;
                Assert.Equal(2, await Ran());
                time += LocalVaultCheck.FirstWaitSeconds;
                Assert.Equal(0, await Ran());
                time += LocalVaultCheck.FirstWaitSeconds;
                lock (_failing) _failing.Clear();                                                  // the fault passed
                Assert.Equal(2, await Ran());
                Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(now));
                Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(never));
            }
            finally { LocalVaultCheck.Now = clock; }
        }

        /// <summary>A disk that fails for a moment says nothing of the code: the next catch-up brings the contract, as no other pass would.</summary>
        [Fact]
        public async Task AWalletThatCatchesUp_BringsAContract_AsSoonAsItsOwnDiskReadsAgain()
        {
            var me = await StartWallet();
            var (nft, read, fails) = (StoredNft(me), SmartContractMain.DecompileForTests!, true);
            SmartContractMain.DecompileForTests = body => { read(body); if (fails) throw new IOException("the disk failed"); };
            await CatchUp(me, nft);
            Assert.NotEmpty(_reads);
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(nft));
            fails = false;
            await CatchUp(me, nft);
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(nft));
        }

        /// <summary>An older state can hold two contracts under one id, and what is found of a contract is kept for the first of them: what the later one is says nothing of a vault.</summary>
        [Fact]
        public async Task WhatIsFoundOfALaterContractUnderTheSameId_IsNotKeptForTheFirst()
        {
            var me = await StartWallet();
            var vault = StoredVault(Casters[1].Address);
            SmartContractStateTrei.GetSCST().InsertBulk(new[] { new SmartContractStateTrei
            {
                SmartContractUID = vault, ContractData = VbtcTestContracts.BuildContractData(vault, me, null, "Picture"), MinterAddress = me, OwnerAddress = me,
            } });
            await CatchUp(me);
            Assert.Null(VBTCContractV2.GetContract(vault));
            var first = SmartContractStateTrei.GetSmartContractState(vault)!;
            Assert.Equal(Casters[1].Address, first.OwnerAddress);
            first.OwnerAddress = me;
            SmartContractStateTrei.UpdateSmartContract(first);
            await CatchUp(me);
            Assert.NotNull(VBTCContractV2.GetContract(vault));
        }

        // ── Whose contracts, and which ──────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AReserveAccountsVaults_AreTheWalletsToo()
        {
            await StartWallet();
            var reserve = new ReserveAccount { Address = Casters[2].Address };
            ReserveAccount.GetReserveAccountsDb()!.InsertSafe(reserve);
            var (owned, held) = (StoredVault(reserve.Address), StoredVault(Casters[1].Address, reserve.Address));
            Assert.Equal((2, 2, 2, 0), (await StartUpPass()).Did);
            Assert.NotNull(VBTCContractV2.GetContract(owned));
            Assert.NotNull(VBTCContractV2.GetContract(held));
        }

        /// <summary>The start's end removes the record of a vault the wallet has spent all of, so the pass makes none, and does not run its code to know.</summary>
        [Fact]
        public async Task AVaultTheWalletSpentAllOf_IsLeftAlone()
        {
            var me = await StartWallet();
            var spent = StoredVault(Casters[1].Address, me);
            var contract = SmartContractStateTrei.GetSmartContractState(spent)!;
            Bitcoin.Attestation.VaultLedgerStore.Append(contract, new SmartContractStateTreiTokenizationTX { FromAddress = me, ToAddress = "-", Amount = -1M });
            SmartContractStateTrei.UpdateSmartContract(contract);
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal((1, 1, 0, 0), (await StartUpPass()).Did);
                Assert.Empty(_reads);
                Assert.Null(VBTCContractV2.GetContract(spent));
            }
        }

        /// <summary>Whether the chain watches a contract as a vault, and the rule contracts are read by, are part of what was found of it.</summary>
        [Fact]
        public async Task AContractIsLookedAtAgain_WhenTheChainBeginsToWatchIt_OrAnotherRuleHolds()
        {
            var me = await StartWallet();
            var vault = StoredVault(me);
            async Task Settled()
            {
                for (var i = 0; i < 3; i++) await StartUpPass();      // (the second looks once at the record the first wrote)
                Assert.Empty(_reads);
            }
            await Settled();
            Watched(vault);
            Assert.True((await StartUpPass()).Reads(new[] { vault }) > 0);
            await Settled();
            Globals.PathAuditRulesHeight = Tip + 1_000;
            Assert.True((await StartUpPass()).Reads(new[] { vault }) > 0);
            Assert.NotNull(VBTCContractV2.GetContract(vault));
        }

        /// <summary>Blocks go on beside the pass: a vault held on a ledger that moves meanwhile is still found, and one sent on is its new owner's.</summary>
        [Fact]
        public async Task WhatBlocksDoWhileThePassGoesOn_IsSeen()
        {
            var me = await StartWallet();
            AccountData.GetAccounts().InsertSafe(new Account { Address = Casters[2].Address, PublicKey = Casters[2].Pub, PrivateKey = "01", Balance = 0M });
            StoredNft(me);
            var held = StoredVault(Casters[1].Address, me);
            var (sentAway, sentHere) = (StoredVault(me), StoredVault(me));
            var bodies = new[] { sentAway, sentHere }.ToDictionary(BodyOf);
            var read = SmartContractMain.DecompileForTests!;
            var moved = false;
            SmartContractMain.DecompileForTests = body =>
            {
                read(body);
                if (!moved) { moved = true; MoveLedgers(); }
                if (!bodies.Remove(body, out var uid)) return;
                var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                contract.OwnerAddress = uid == sentAway ? Casters[1].Address : Casters[2].Address;
                SmartContractStateTrei.UpdateSmartContract(contract);
            };
            var (did, _) = await StartUpPass();
            Assert.True(moved && bodies.Count == 0);
            Assert.Equal((4, 4, 2, 0), did);
            Assert.NotNull(VBTCContractV2.GetContract(held));
            Assert.Null(VBTCContractV2.GetContract(sentAway));
            Assert.Equal(Casters[2].Address, VBTCContractV2.GetContract(sentHere)!.OwnerAddress);
        }

        /// <summary>
        /// The records of vaults are put back with the state: one the pass was about to make waits for that and is made after it, also when it
        /// was the pass's last, and one made meanwhile gives way, whether it has the number of one that is put back or is for the same vault.
        /// </summary>
        [Fact]
        public async Task ARestoreOfTheState_IsNotStoppedByARecordThePassMakes()
        {
            var me = await StartWallet();
            var vault = StoredVault(me);
            await StartUpPass();
            Assert.Equal(1, VBTCContractV2.GetContract(vault)!.Id);
            var late = StoredVault(me);
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().First(x => x.Height == Tip);

            var read = SmartContractMain.DecompileForTests!;
            SmartContractMain.DecompileForTests = body =>
            {
                read(body);
                if (body == BodyOf(late)) StateTreiStatusService.SetRestoreDestroyed(true);        // (as a restore marks it before the first row goes)
            };
            var pass = StartUpPass();
            await Until(StateTreiStatusService.IsBeingReplaced, "the restore begins while the pass reads");
            await Task.Delay(300);
            Assert.Null(VBTCContractV2.GetContract(late));
            SmartContractMain.DecompileForTests = read;

            Utilities.BlockRollbackUtility.WipeChainDerivedState();
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { Id = 1, SmartContractUID = late, OwnerAddress = me }); // (as the store numbers it when the node was started again after the wipe)
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { Id = 7, SmartContractUID = vault, OwnerAddress = "xMeanwhile" });
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { Id = 8, SmartContractUID = "another", OwnerAddress = me });
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Assert.Equal(new[] { (1L, vault, me), (8L, "another", me) }, VBTCContractV2.GetDb().FindAll().Select(x => (x.Id, x.SmartContractUID, x.OwnerAddress)).OrderBy(x => x.Id));
            StateTreiStatusService.SetRestoreDestroyed(false);
            StateTreiStatusService.SetSynced(Tip);
            Assert.Equal(1, (await pass).Did.Created);
            Assert.NotNull(VBTCContractV2.GetContract(late));
        }

        [Fact]
        public async Task AVaultSavedFromSeveralSidesAtOnce_HasOneRecord()
        {
            var me = await StartWallet();
            var vaults = Enumerable.Range(0, 25).Select(_ => StoredVault(me)).Select(uid => VBTCService.ChainVaultForRecord(uid, BodyOf(uid))!).ToList();
            foreach (var vault in vaults)
            {
                using var together = new Barrier(6);
                await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Factory.StartNew(() =>
                {
                    together.SignalAndWait();
                    VBTCContractV2.SaveSmartContract(vault, null, me).GetAwaiter().GetResult();
                }, TaskCreationOptions.LongRunning)));
            }
            Assert.All(vaults, vault => Assert.Equal(1, VBTCContractV2.GetDb().Count(x => x.SmartContractUID == vault.SmartContractUID)));
        }

        // ── Asked for by a request (ResyncVBTCContracts) ────────────────────────────────────────────────────────

        private static async Task<JObject> Resync()
        {
            var answer = JObject.Parse(await new VBTCController().ResyncVBTCContracts());
            Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
            return answer;
        }

        /// <summary>A request is answered in time however much there is to read, and any number of them together make one pass, a contract at a time.</summary>
        [Fact]
        public async Task ManyRequestsForThePass_AreAnsweredInTime_AndMakeOnePass()
        {
            var me = await StartWallet();
            var sent = Enumerable.Range(0, 3).Select(_ => StoredNft(me)).ToList();
            var vault = StoredVault(me);
            var wait = VBTCService.BackfillRequestWaitMs;
            try
            {
                using var held = new HeldReads();
                VBTCService.BackfillRequestWaitMs = 100;
                var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(Resync))).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.All(answers, a => Assert.Equal((false, 0), ((bool)a["Complete"]!, (int)a["RecordsCreated"]!)));
                Assert.All(answers, a => Assert.Contains("still being gone over", (string)a["Message"]!));
                Assert.Equal((1, 1), (held.Begun, held.MostAtOnce));

                held.Release();
                VBTCService.BackfillRequestWaitMs = 30_000;
                var last = await Resync();
                Assert.True((bool)last["Complete"]!);
                Assert.Contains("Backfill complete", (string)last["Message"]!);
                Assert.Equal((4, 4), ((int)last["StateRecordsScanned"]!, (int)last["WithLocalInvolvement"]!));
                Assert.Equal(1, held.MostAtOnce);
                Assert.All(sent, uid => Assert.Equal(1, _reads.GetValueOrDefault(BodyOf(uid))));
                Assert.NotNull(VBTCContractV2.GetContract(vault));
            }
            finally { VBTCService.BackfillRequestWaitMs = wait; }
        }

        /// <summary>Also when the answer did not wait for it: another pass follows the one under way.</summary>
        [Fact]
        public async Task ARequestAnsweredBeforeThePassUnderWayEnds_IsFollowedByOneOfItsOwn()
        {
            var me = await StartWallet();
            StoredNft(me);
            var wait = VBTCService.BackfillRequestWaitMs;
            try
            {
                VBTCService.BackfillRequestWaitMs = 100;
                using var held = new HeldReads();
                var first = VBTCService.BackfillLocalVBTCContracts();
                await Until(() => held.Begun == 1, "the pass runs");
                var vault = StoredVault(me);
                for (var i = 0; i < 3; i++) Assert.False((bool)(await Resync())["Complete"]!);
                held.Release();
                Assert.Equal((1, 1, 0, 0), await first);
                await Until(() => VBTCContractV2.GetContract(vault) != null, "another pass follows");
                Assert.Equal(1, held.MostAtOnce);
            }
            finally { VBTCService.BackfillRequestWaitMs = wait; }
        }

        /// <summary>A contract whose rows a fault of this node keeps it from reading is passed over, and the answer says so.</summary>
        [Fact]
        public async Task AContractWhoseRowsCannotBeRead_IsCountedInTheAnswer()
        {
            var me = await StartWallet();
            var (vault, other) = (StoredVault(me), StoredVault(me));
            SmartContractStateTrei.HeaderReadForTests = uid => { if (uid == vault) throw new System.IO.IOException("the disk"); };
            JObject answer;
            try { answer = await Resync(); }
            finally { SmartContractStateTrei.HeaderReadForTests = null; }
            Assert.Equal((1, 1), ((int)answer["CouldNotBeRead"]!, (int)answer["RecordsCreated"]!));
            Assert.Contains("1 could not be read", (string?)answer["Message"]);
            Assert.NotNull(VBTCContractV2.GetContract(other));
            Assert.Null(VBTCContractV2.GetContract(vault));
            answer = await Resync();
            Assert.Equal((0, 1), ((int)answer["CouldNotBeRead"]!, (int)answer["RecordsCreated"]!));
            Assert.NotNull(VBTCContractV2.GetContract(vault));
        }

        [Fact]
        public async Task APassAFaultOfThisNodeEnded_IsNotCalledComplete()
        {
            var me = await StartWallet();
            var vault = StoredVault(me);
            var row = ChangeOrder.RowReadForTests;
            ChangeOrder.RowReadForTests = () => throw new System.IO.IOException("the disk");
            var answer = await Resync();
            Assert.False((bool)answer["Complete"]!);
            Assert.Contains("ended by a fault", (string)answer["Message"]!);
            ChangeOrder.RowReadForTests = row;
            answer = await Resync();
            Assert.Equal((true, 1), ((bool)answer["Complete"]!, (int)answer["RecordsCreated"]!));
        }

        /// <summary>What came while a pass was under way, which may have been past it, is in the answer of who asked after it came.</summary>
        [Fact]
        public async Task ARequest_WaitsForAPassBegunAfterIt()
        {
            var me = await StartWallet();
            StoredNft(me);
            var wait = VBTCService.BackfillRequestWaitMs;
            try
            {
                VBTCService.BackfillRequestWaitMs = 30_000;
                using var held = new HeldReads();
                var first = VBTCService.BackfillLocalVBTCContracts();
                await Until(() => held.Begun == 1, "the pass runs");
                var vault = StoredVault(me);                                                      // the pass under way has its list already
                var asked = Task.Run(Resync);
                await Task.Delay(100);
                held.Release();
                var answer = await asked.WaitAsync(TimeSpan.FromSeconds(60));
                Assert.Equal((true, 1), ((bool)answer["Complete"]!, (int)answer["RecordsCreated"]!));
                Assert.Equal(1, (await first).Scanned);
                Assert.NotNull(VBTCContractV2.GetContract(vault));
            }
            finally { VBTCService.BackfillRequestWaitMs = wait; }
        }
    }
}
