using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// One block is judged several times on the same state: as its producer chooses its transactions and checks what it built, before a caster signs it,
    /// and as a node takes it. What its vaults spent lately is read for the first of these, not again for each.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// The owner of vaults that spent many coins asks on each of them in one block. The four steps of the block on one node read those coins
        /// for the owner's figure once: twice a coin (made lately, and spent lately). Taking the block reads them once more, for how long the coins it fixes wait.
        /// The same when the node refuses another block between two steps, which writes nothing.
        /// </summary>
        [Theory]
        [InlineData(1, 1_000, false)]
        [InlineData(2, 2_000, false)]
        [InlineData(2, 2_000, true)]
        [InlineData(4, 5_000, false)]
        public async Task TheStepsOfOneBlock_ReadWhatItsVaultsSpentOnce(int vaults, int spent, bool refusesAnother)
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            var uids = new List<string>();
            for (var i = 0; i < vaults; i++) uids.Add(await VaultThatSpent(spent, 60));
            await BeforeARetry(20);
            using var node = new ANodeAtTheTip();
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var read = new List<(string Step, long Rows)>();
            async Task<T> Step<T>(string step, Func<Task<T>> run)
            {
                counts.Reset();
                var result = await run();
                read.Add((step, counts.Documents(BtcAttestStore.Coins)));
                return result;
            }

            var requests = uids.Select(uid => Request(uid, 15_000, 10)).ToArray();
            var chosen = await Step("chosen", () => ThroughThePool(requests));
            Assert.Equal(vaults, chosen.Count);
            var block = NextBlockOf(NewKey(), chosen);
            async Task Between()
            {
                if (!refusesAnother) return;
                var other = AsServed(block);
                other.Hash = new string('0', 64);
                Assert.False(await BlockValidatorService.ValidateBlock(other, false));
            }
            await Between();
            Assert.True(await Step("checked by its producer", () => BlockValidatorService.ValidateBlock(block, true, false, true, true)));
            await Between();
            Assert.Null(await Step("checked before it is signed", () => ConsensusCertificateHelper.WhyNotSign(AsServed(block))));
            await Between();
            Assert.True(await Step("taken", () => BlockValidatorService.ValidateBlock(AsServed(block), false)));

            Assert.Equal(block.Height, Tip);
            Assert.All(requests.Zip(uids), r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r.First, r.Second).State));
            var coins = (long)vaults * spent;
            var said = string.Join(", ", read.Select(r => $"{r.Step}: {r.Rows:N0}"));
            Assert.True(read[0].Rows <= 2 * coins + 500 && read[1].Rows == 0 && read[2].Rows == 0 && read[3].Rows <= coins + 500, $"{coins:N0} spent coins; rows read: {said}");
        }

        /// <summary>
        /// Between two checks on the same block the state a figure is made of changes: a coin is credited, Bitcoin's height moves on or back, a key is
        /// stranded or no longer. The next check has the figure a read without anything kept gives.
        /// </summary>
        [Fact]
        public async Task WhatChangedBetweenTwoChecks_IsInTheFigureOfTheSecond()
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            var uid = await VaultThatSpent(20, 5);
            long InACheck() { using var check = VaultFigureReads.Open(); return BtcDepositMaturity.YoungSats(uid); }
            void SameAsRead(string after)
            {
                var kept = InACheck();
                Assert.True(BtcDepositMaturity.YoungSats(uid) == kept, $"after {after}: {kept} kept, {BtcDepositMaturity.YoungSats(uid)} read");
            }
            SameAsRead("nothing");
            Assert.Equal(0, InACheck());                                       // its coins are all old enough

            var coin = BtcAttestStore.FreeCoinsOf(uid).First();
            var meta = BtcAttestStore.GetMeta()!;
            var credited = LiteDB.BsonMapper.Global.ToObject<VaultCoinRow>(LiteDB.BsonMapper.Global.ToDocument(coin));
            (credited.Outpoint, credited.VaultMade, credited.RequiredDepthAtCredit) = (BtcAttestStore.OutpointKey(new string('a', 64), 0), false, BtcDepositMaturity.MostRequired);
            BtcAttestStore.SaveCoin(credited, null);
            SameAsRead("a coin was credited");
            Assert.Equal(coin.ValueSats, InACheck());

            meta.EventsThroughHeight += BtcDepositMaturity.MostRequired;
            BtcAttestStore.SaveMeta(meta);
            SameAsRead("Bitcoin's height moved on");
            Assert.Equal(0, InACheck());
            meta.EventsThroughHeight -= BtcDepositMaturity.MostRequired;
            BtcAttestStore.SaveMeta(meta);
            SameAsRead("Bitcoin's height went back");

            var key = BtcAttestStore.ScriptRow(coin.ScriptHex)!;
            key.StrandedSinceVfxHeight = Tip;
            BtcAttestStore.SaveScript(key);
            SameAsRead("the key was stranded");
            Assert.Equal(0, InACheck());
            key.StrandedSinceVfxHeight = 0;
            BtcAttestStore.SaveScript(key);
            SameAsRead("the key was back");
            Assert.Equal(coin.ValueSats, InACheck());
        }

        /// <summary>
        /// Random histories through blocks that go the four steps: requests, deposits that wait, payments the vault makes to itself, Bitcoin going on and
        /// back, other blocks refused between two steps. Each figure a step takes from an earlier one is what reading it then gives. So is what a step
        /// on another thread has between two blocks, between two steps, and each time the block being taken is about to commit rows only it sees, and at
        /// the end after a block that failed half way.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task ThroughRandomBlocks_EachStepHasWhatTheRowsGive(int seed)
        {
            const long btc = 100_000_000;
            var random = new Random(seed);
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            var vaults = new List<(string Uid, NBitcoin.Script Script)>();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            for (var i = 0; i < 2; i++)
            {
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, (vault.Script, 3 * btc), (vault.Script, 20 * btc), (vault.Script, 100_000)));
                vaults.Add((vault.Uid, vault.Script));
            }
            using var node = new ANodeAtTheTip();
            var (chain, taken, atCommits, figures, wrong) = (_btc, 0, 0, new HashSet<long>(), new System.Collections.Concurrent.ConcurrentQueue<string>());
            void Compare(string when)
            {
                foreach (var (uid, _) in vaults)
                {
                    long step;
                    using (VaultFigureReads.Open()) step = BtcDepositMaturity.YoungSats(uid);
                    var read = BtcDepositMaturity.YoungSats(uid);
                    if (step != read) wrong.Enqueue($"{when} at {Tip}: a step has {step}, the rows give {read}");
                    lock (figures) figures.Add(read);
                }
            }
            void CompareOnBoth(string when)
            {
                Compare(when);
                Exception? error = null;
                var other = new System.Threading.Thread(() => error = Record.Exception(() => Compare(when + ", another thread"))) { IsBackground = true };
                other.Start();
                other.Join();
                Assert.Null(error);
            }
            VaultFigureReads.TakenForTests = (uid, had, read) =>
            {
                taken++;
                if (read() is var now && now != had) wrong.Enqueue($"at {Tip}: {had} taken, {now} read");
            };
            BtcAttestStore.BeforeCommitForTests = () => { atCommits++; CompareOnBoth("before a commit"); };

            List<VerifiedXCore.Models.Transaction> Reports(params NBitcoin.Transaction[] txs)
            {
                var height = chain.Mine(txs);
                chain.MineEmpty(BtcAttestRules.Depth);
                var headers = chain.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, height + BtcAttestRules.Depth);
                return BtcBlockScanner.BuildForward(chain.Block(height), height, headers, BtcAttestRules.EpochOf(Tip + 1)).Select(part => Signed(part)).ToList();
            }
            List<VerifiedXCore.Models.Transaction> Rewind(int blocks)
            {
                var meta = BtcAttestStore.GetMeta()!;
                var shared = meta.EventsThroughHeight - blocks;
                chain = chain.ForkAfter(shared);
                chain.MineEmpty((int)(meta.TipHeight - shared) + 2);
                return new() { Signed(BtcBlockScanner.BuildRewind(shared, chain.HeaderHexes(shared + 1, meta.TipHeight + 1), BtcAttestRules.EpochOf(Tip + 1))) };
            }
            async Task Through(IReadOnlyCollection<VerifiedXCore.Models.Transaction> txs, string what)
            {
                var block = NextBlockOf(NewKey(), txs);
                async Task Between()
                {
                    if (random.Next(3) == 0)
                    {
                        var other = AsServed(block);
                        other.Hash = new string('0', 64);
                        Assert.False(await BlockValidatorService.ValidateBlock(other, false));
                    }
                    if (random.Next(2) == 0) CompareOnBoth("between steps of " + what);
                }
                await Between();
                var since = DateTime.UtcNow;
                string Why() => $"seed {seed}, {what}: " + string.Join(" | ", BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since).Select(r => r.Message));
                Assert.True(await BlockValidatorService.ValidateBlock(block, true, false, true, true), Why());
                await Between();
                Assert.Null(await ConsensusCertificateHelper.WhyNotSign(AsServed(block)));
                await Between();
                Assert.True(await BlockValidatorService.ValidateBlock(AsServed(block), false), Why());
                Assert.Equal(block.Height, Tip);
                CompareOnBoth("after " + what);
            }

            try
            {
                var kinds = new Dictionary<string, int>(StringComparer.Ordinal);
                for (var i = 0; i < 45; i++)
                {
                    var (uid, script) = vaults[random.Next(vaults.Count)];
                    var kind = random.Next(100);
                    var free = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats > 100_000).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                    var (what, txs) = kind switch
                    {
                        < 30 => ("requests", (await ThroughThePool(vaults.Select(v => Request(v.Uid, 15_000 + 1_000 * random.Next(20), 2 + random.Next(20))))).ToList()),
                        < 57 => ("a deposit", Reports(Pay(script, random.Next(3) == 0 ? 50_000 : random.Next(11, 120) * btc))),
                        < 80 when free.Count > 0 => ("change", Reports(Spending(free[random.Next(free.Count)], (script, 60_000), (script, 30_000)))),
                        < 88 => ("Bitcoin going on", Reports()),
                        _ when BtcAttestStore.GetMeta()!.EventsThroughHeight < Checkpoint + 8 => ("Bitcoin going on", Reports()),
                        _ => ("Bitcoin going back", Rewind(random.Next(1, 7))),
                    };
                    kinds[what] = kinds.GetValueOrDefault(what) + 1;
                    await Through(txs, what);
                    Assert.True(wrong.IsEmpty, $"seed {seed}, block {i}: {string.Join("; ", wrong.Take(5))}");
                }
                Console.WriteLine($"seed {seed}: {taken} figures taken, {figures.Count} different ones, {atCommits} commits; {string.Join(", ", kinds.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))}");
                Assert.True(taken > 200 && figures.Count > 8 && atCommits > 8, $"{taken} taken, {figures.Count} different, {atCommits} commits");

                // A block whose apply fails at its second transaction, with the first one's deposit written.
                var before = figures.Count;
                var last = NextBlockOf(NewKey(), Reports(Pay(vaults[0].Script, 90 * btc + 77)).Append(Request(vaults[0].Uid, 15_000, 10)));
                Assert.True(await BlockValidatorService.ValidateBlock(last, true, false, true, true));
                StateData.TxApplyForTests = tx =>
                {
                    if (tx.TransactionType != VerifiedXCore.Models.TransactionType.VBTC_V2_WITHDRAWAL_REQUEST) return;
                    CompareOnBoth("half way");
                    throw new System.IO.IOException("the disk failed");
                };
                Assert.True(await BlockValidatorService.ValidateBlock(AsServed(last), false)); // the block stands, and the state says it is not whole
                Assert.True(StateData.LastApplyHadNodeLocalFault);
                Assert.True(figures.Count > before);                            // the deposit was written when it failed
                CompareOnBoth("after a block that failed half way");
                Assert.True(wrong.IsEmpty, $"seed {seed}: {string.Join("; ", wrong.Take(5))}");
            }
            finally { (VaultFigureReads.TakenForTests, BtcAttestStore.BeforeCommitForTests, StateData.TxApplyForTests) = (null, null, null); }
        }
    }
}
