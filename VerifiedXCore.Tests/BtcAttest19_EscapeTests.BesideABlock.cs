using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// The checks of arriving transactions, as another thread of the node makes them, beside the writes of a block. A block writes the same
        /// vault many times: what they keep of its figures lasts until the block's apply is through, and is then read again.
        /// </summary>
        private sealed class Arriving : IDisposable
        {
            private readonly NodeThread _node = new();

            /// <summary>What the check says of it, and how many of a vault's figures were worked out for it.</summary>
            public ((bool Ok, string Why) Said, long Read) Judge(Transaction tx) => _node.Run(async () =>
            {
                var before = VaultFigureReads.ReadsForTests;
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                return ((ok, why), VaultFigureReads.ReadsForTests - before);
            });

            /// <summary>The same with nothing kept.</summary>
            public (bool Ok, string Why) Afresh(Transaction tx) => _node.Run(async () =>
            {
                VaultFigureReads.OffForTests = true;
                try { return await TransactionValidatorService.VerifyTX(tx); }
                finally { VaultFigureReads.OffForTests = false; }
            });

            public T Run<T>(Func<T> work) => _node.Run(() => Task.FromResult(work()));

            public void Dispose()
            {
                VaultFigureReads.NotedForTests = null;
                StateData.BlockStartStepForTests = null;
                _node.Dispose();
            }
        }

        private const int FiguresOfAVault = 3; // the recent deposits, what backs the vault, and its sweeps' fees

        private async Task<string> AVaultWithCoinsToFix()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000_000);
            await Deposit(vault.Script, 5_000_000);
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            SeedCoins(vault.Uid, key.ScriptHex, 200, i => 40_000 + i, (coin, _) => coin.CreatedInHeight = 1, tag: "spend");
            await Apply(Tip + 1);
            return vault.Uid;
        }

        [Theory]
        [InlineData("requests")]
        [InlineData("coins and keys")]
        public async Task ABlockThatWritesAVaultManyTimes_HasItsFiguresReadOnceForTheTransactionsThatArrive(string writes)
        {
            using var heights = new FixedRowHeights();
            var uid = await AVaultWithCoinsToFix();
            using var arriving = new Arriving();
            var above = Transfer(uid, 1_000M, _other);
            var requests = writes == "requests" ? Enumerable.Range(0, 20).Select(_ => Request(uid, 0.00025M)).ToArray() : Array.Empty<Transaction>();
            if (writes != "requests")
                StateData.BlockStartStepForTests = _ =>
                {
                    for (var i = 0; i < 20; i++)
                    {
                        BtcAttestStore.SaveCoin(ARecentCoin(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, 5_000 + i, 1_000), null);
                        BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(uid)!);
                    }
                };
            Assert.False(arriving.Judge(above).Said.Ok);
            var (written, read, allowed) = (0, 0L, 0); // asked after the block: its steps catch what is thrown in them
            VaultFigureReads.NotedForTests = vault =>
            {
                if (vault != uid) return;
                var (said, reads) = arriving.Judge(above);
                if (said.Ok) allowed++;
                read += reads;
                written++;
            };
            var (taken, why) = await InPeerBlock(NewKey(), requests);
            VaultFigureReads.NotedForTests = null;
            Assert.True(taken, why);
            if (writes == "requests") Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, uid).State));

            Assert.InRange(written, 40, int.MaxValue);
            Assert.Equal(0, allowed);
            Assert.InRange(read, 1, FiguresOfAVault);
            var after = arriving.Judge(above);
            Assert.InRange(after.Read, 1, FiguresOfAVault);
            Assert.Equal(arriving.Afresh(above), after.Said);
            Assert.Equal(0, arriving.Judge(above).Read);
        }

        /// <summary>
        /// A block takes coins from a vault, and a transfer arrives that they had covered. Beside the block it is judged as a moment earlier and
        /// goes into the pool. Neither this node's next block nor another's takes it from there, and the next that arrives is refused.
        /// </summary>
        [Fact]
        public async Task ATransferTakenBesideABlock_IsJudgedAgainBeforeItGoesIntoOne()
        {
            using var heights = new FixedRowHeights();
            var uid = await AVaultWithCoinsToFix();
            using var arriving = new Arriving();
            var spendable = VBTCService.AttestedOwnerSpendable(SmartContractStateTrei.GetSmartContractState(uid)!, Minter.Address, Tip + 1);
            var (small, most) = (Transfer(uid, 0.00001M, _other), Transfer(uid, spendable, _other));
            var gone = BtcAttestStore.CoinsOf(uid).MaxBy(c => c.ValueSats)!.Outpoint;
            var said = new List<(bool Ok, string Why)>(); // asked after the block: its steps catch what is thrown in them
            StateData.BlockStartStepForTests = _ =>
            {
                said.Add(arriving.Judge(small).Said);
                var (coin, was) = (BtcAttestStore.Coin(gone)!, BtcAttestStore.Coin(gone)!);
                coin.Status = VaultCoinStatus.Orphaned;
                BtcAttestStore.SaveCoin(coin, was);
                said.Add(arriving.Judge(most).Said);
            };
            var (taken, why) = await InPeerBlock(NewKey());
            StateData.BlockStartStepForTests = null;
            Assert.True(taken, why);
            Assert.Equal(2, said.Count);
            Assert.All(said, s => Assert.True(s.Ok, s.Why));

            async Task<List<string>> Proposed(params Transaction[] txs)
            {
                foreach (var tx in txs)
                {
                    tx.TransactionRating = TransactionRating.A;
                    TransactionData.GetPool().InsertSafe(tx);
                }
                try { return (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToList(); }
                finally { TransactionData.GetPool().DeleteAll(); }
            }
            Assert.Empty(await Proposed(most));
            Assert.Equal(new[] { small.Hash }, await Proposed(small));
            Assert.False((await Verify(most, Tip + 1)).Ok);
            Assert.False((await InPeerBlock(NewKey(), most)).Taken);
            Assert.False(arriving.Judge(most).Said.Ok);
            Assert.True((await InPeerBlock(NewKey(), small)).Taken);
        }

        /// <summary>However the writes of a block end, what is kept of the vaults they wrote ends with them, and the next write ends it at once again.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatIsKeptBesideABlocksWrites_EndsWithThem_AlsoWhenTheyAreCutOff(bool cutOff)
        {
            using var heights = new FixedRowHeights();
            var uid = await AVaultWithCoinsToFix();
            using var arriving = new Arriving();
            var above = Transfer(uid, 1_000M, _other);
            var next = 7_000;
            void WriteACoin() => BtcAttestStore.SaveCoin(ARecentCoin(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, next++, 1_000), null);
            void ReadAgain()
            {
                var (said, read) = arriving.Judge(above);
                Assert.InRange(read, 1, FiguresOfAVault);
                Assert.Equal(arriving.Afresh(above), said);
            }
            using var write = StateWriteContext.WritingAt(Tip);
            try
            {
                using var block = VaultFigureReads.ForABlocksWrites();
                WriteACoin();
                ReadAgain();                                        // first read between two writes
                WriteACoin();
                Assert.Equal(0, arriving.Judge(above).Read);
                using (VaultFigureReads.ForABlocksWrites()) WriteACoin(); // the block's, not one of its own
                BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!); // of every vault
                Assert.Equal(0, arriving.Judge(above).Read);
                if (cutOff) throw new IOException("cut off");
            }
            catch (IOException) when (cutOff) { }
            ReadAgain();
            Assert.Equal(0, arriving.Judge(above).Read);
            WriteACoin();
            ReadAgain();
            using (VaultFigureReads.ForABlocksWrites())
            {
                BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!); // nothing but what is of every vault
                Assert.Equal(0, arriving.Judge(above).Read);
            }
            ReadAgain();
            BtcWithdrawals.OnRewind(1, new Transaction { Hash = 6.ToString("x64") }, Tip);
            ReadAgain();
        }

        /// <summary>
        /// Only what the block's own work writes waits for its end. Another thread's write, a wipe or a restore, and a write of work that a
        /// block started and that goes on after it end what is kept at once.
        /// </summary>
        [Fact]
        public async Task OnlyTheBlocksOwnWritesWaitForItsEnd()
        {
            using var heights = new FixedRowHeights();
            var uid = await AVaultWithCoinsToFix();
            using var arriving = new Arriving();
            using var other = new Arriving();
            var above = Transfer(uid, 1_000M, _other);
            var next = 9_000;
            bool WriteACoin()
            {
                BtcAttestStore.SaveCoin(ARecentCoin(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, next++, 1_000), null);
                return true;
            }
            long Read() => arriving.Judge(above).Read;
            using var write = StateWriteContext.WritingAt(Tip);
            var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> goesOn;
            using (VaultFigureReads.ForABlocksWrites())
            {
                goesOn = Task.Run(async () => { await ended.Task; return WriteACoin(); });
                Assert.InRange(Read(), 0, FiguresOfAVault);
                await Task.Run(WriteACoin); // the block's, on another thread
                Assert.Equal(0, Read());
                other.Run(WriteACoin);
                Assert.InRange(Read(), 1, FiguresOfAVault);
                VBTCBridgeLockState.NoteChanged();
                Assert.InRange(Read(), 1, FiguresOfAVault);
                Assert.Equal(0, Read());
            }
            Assert.InRange(Read(), 1, FiguresOfAVault);
            Assert.Equal(0, Read());
            ended.SetResult(true);
            await goesOn;
            Assert.InRange(Read(), 1, FiguresOfAVault);
        }

        /// <summary>
        /// A step of a block, too, reads the vault as it is after its own writes, while the transactions that arrive are still judged by what was kept
        /// of it before them.
        /// </summary>
        [Fact]
        public async Task ABlocksOwnSteps_TakeNothingThatIsKeptForWhatArrives()
        {
            using var heights = new FixedRowHeights();
            var uid = await AVaultWithCoinsToFix();
            using var arriving = new Arriving();
            var above = Transfer(uid, 1_000M, _other);
            long OfAStep()
            {
                using var step = VaultFigureReads.Open();
                return BtcDepositMaturity.YoungSats(uid);
            }
            using var write = StateWriteContext.WritingAt(Tip);
            using (VaultFigureReads.ForABlocksWrites())
            {
                Assert.False(arriving.Judge(above).Said.Ok);
                var before = OfAStep();
                for (var i = 1; i <= 3; i++)
                {
                    BtcAttestStore.SaveCoin(ARecentCoin(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, 9_500 + i, 1_000), null);
                    Assert.Equal(0, arriving.Judge(above).Read);
                    Assert.Equal(before + 1_000 * i, OfAStep());
                }
            }
        }

        /// <summary>Several that arrive beside a block at once wait for one reading, whatever the block writes meanwhile.</summary>
        [Fact]
        public async Task SeveralThatArriveBesideABlock_TakeOneReading()
        {
            using var heights = new FixedRowHeights();
            var uid = await AVaultWithCoinsToFix();
            var above = Enumerable.Range(0, 6).Select(i => Transfer(uid, 1_000M + i, _other)).ToArray();
            using var write = StateWriteContext.WritingAt(Tip);
            using (VaultFigureReads.ForABlocksWrites())
            {
                BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(uid)!);
                var before = VaultFigureReads.ReadsForTests;
                var threads = above.Select(_ => new Arriving()).ToArray();
                try
                {
                    var checks = above.Select((tx, i) => Task.Run(() => threads[i].Judge(tx).Said.Ok)).ToArray();
                    for (var i = 0; i < 50; i++) BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(uid)!);
                    Assert.All(await Task.WhenAll(checks), Assert.False);
                }
                finally { foreach (var thread in threads) thread.Dispose(); }
                Assert.InRange(VaultFigureReads.ReadsForTests - before, 1, FiguresOfAVault);
            }
        }
    }
}
