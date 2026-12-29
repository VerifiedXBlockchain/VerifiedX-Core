using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.CompletedWithdrawalConfirmation;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin server's name can stand for several machines, and one machine can be put back to an earlier state. Which it is, and as of which block, the server says itself with
    /// each balance: one from before the withdrawal's block has the coin still in it, whatever the same name said a moment ago.
    /// </summary>
    public partial class CompletedWithdrawalReadingTests
    {
        /// <summary>
        /// One name stands for two machines, one of them some blocks behind, and each connection reaches the other one. The coin is never given twice, and an owner of what is left has
        /// an answer after a few tries.
        /// </summary>
        [Theory]
        [InlineData(1, true, 0)]
        [InlineData(1, true, 1)]
        [InlineData(3, true, 0)]
        [InlineData(3, true, 1)]
        [InlineData(8, true, 0)]
        [InlineData(8, true, 1)]
        [InlineData(10, false, 0)]
        [InlineData(10, false, 1)]
        public async Task OneNameForTwoMachines_GivesNoCoinTwice(int apart, bool histories, int first)
        {
            var withdrawal = Withdrawal(10, histories ? apart : 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var behind = new BitcoinServer(_server, apart, 100_000_000) { NoHistory = !histories };
            var both = new[] { _server, behind };
            using var name = new BitcoinServer { Machines = first == 0 ? both : both.Reverse().ToArray() };
            Use(name);
            var said = new List<OwnerDepositCheck>();
            for (var i = 0; i < 16; i++)
            {
                HalfAMinuteLater();
                if (i % 5 == 4) DepositBalanceLookup.ClearCache();
                if (i % 7 == 3) await Client(name).GetServerVersion(); // (someone else is served by the next one)
                var most = await OwnerNeeds(0.95M, _vault);
                Assert.True(most.Status == OwnerDepositStatus.Unverifiable || most.DepositBalance <= 0.9M, $"{i}: {most}");
                HalfAMinuteLater();
                said.Add(await OwnerNeeds(0.9M, _vault));
            }
            Assert.All(said, c => Assert.True(c == Left || c == NotVerified, $"{c}"));
            Assert.Contains(Left, said);

            static Client Client(BitcoinServer server) => new(server.Settings);
        }

        /// <summary>
        /// Bitcoin has forked, and the two machines of a name are on different branches: the withdrawal is in a block of the one and in none of the other's. The other is at the same
        /// height or some blocks apart, or was left on the branch that was given up while the first went on, however far. The heights are no help. The coin is never given twice, and an
        /// owner of what is left has an answer after a few tries.
        /// </summary>
        [Theory]
        [InlineData(1, 1_000, true, 0)]
        [InlineData(1, 1_000, true, 1)]
        [InlineData(2, 1_000, true, 0)]
        [InlineData(2, 1_000, true, 1)]
        [InlineData(1, 1_001, true, 0)]
        [InlineData(2, 1_001, true, 1)]
        [InlineData(1, 1_002, true, 0)]
        [InlineData(3, 998, true, 0)]
        [InlineData(3, 998, true, 1)]
        [InlineData(3, 999, true, 0)]
        [InlineData(4, 998, true, 0)]
        [InlineData(10, 991, true, 0)]
        [InlineData(10, 991, false, 0)]
        [InlineData(10, 991, false, 1)]
        [InlineData(10, 992, false, 1)]
        [InlineData(6, 995, false, 0)]
        public async Task TwoMachinesOnTwoBranches_GiveNoCoinTwice(int confirmations, int otherTip, bool histories, int first)
        {
            var withdrawal = Withdrawal(10, confirmations);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var other = new BitcoinServer(_server) { Balance = 100_000_000, Tip = otherTip, Fork = 1_000 - confirmations + 1, NoHistory = !histories };
            other.Confirm(withdrawal.Txid, 0);
            var both = new[] { _server, other };
            using var name = new BitcoinServer { Machines = first == 0 ? both : both.Reverse().ToArray() };
            Use(name);
            var said = new List<OwnerDepositCheck>();
            for (var i = 0; i < 16; i++)
            {
                HalfAMinuteLater();
                if (i % 5 == 4) DepositBalanceLookup.ClearCache();
                if (i % 7 == 3) await new Client(name.Settings).GetServerVersion(); // (someone else is served by the next one)
                var most = await OwnerNeeds(0.95M, _vault);
                Assert.True(most.Status == OwnerDepositStatus.Unverifiable || most.DepositBalance <= 0.9M, $"{i}: {most}");
                HalfAMinuteLater();
                said.Add(await OwnerNeeds(0.9M, _vault));
            }
            Assert.All(said, c => Assert.True(c == Left || c == NotVerified, $"{c}"));
            Assert.Contains(Left, said);
        }

        /// <summary>Which balance goes with which history, for every fork of one or two blocks, each block the withdrawal can be in and every pair of machines: none that has the coin still in it.</summary>
        [Fact]
        public void EveryForkOfTwoBlocks_GivesNoCoinTwice()
        {
            const int fork = 100;
            var (without, goes) = (0, 0);
            foreach (var length in new[] { 1, 2 })
            {
                var machines = Enumerable.Range(fork - 1, 8).Select(h => (Other: false, Tip: new LastBlock(h, $"a{h}", $"a{h - 1}")))
                    .Concat(Enumerable.Range(fork, length).Select(h => (Other: true, Tip: new LastBlock(h, $"b{h}", h == fork ? $"a{h - 1}" : $"b{h - 1}")))).ToList();
                foreach (var (inOther, height) in Enumerable.Range(fork - 1, 6).Select(h => (false, h)).Concat(Enumerable.Range(fork, length).Select(h => (true, h))))
                {
                    bool Has((bool Other, LastBlock Tip) machine) => machine.Tip.Height >= height && (height < fork || machine.Other == inOther);
                    foreach (var balance in machines)
                    {
                        foreach (var history in machines.Where(Has))
                        {
                            var taken = new BalancesFrom(default, height, history.Tip).Has(default, balance.Tip);
                            Assert.False(taken && !Has(balance), $"withdrawal in {(inOther ? "b" : "a")}{height}, history of {history.Tip.Hash}, balance of {balance.Tip.Hash}");
                            if (!Has(balance)) without++;
                            if (taken) goes++;
                            if (balance == history) Assert.True(taken);
                        }
                        // Without a history a withdrawal counts from six blocks on: it is in none of a branch that is given up.
                        Assert.False(!inOther && new BalancesFrom(default, height).Has(default, balance.Tip) && !Has(balance), $"withdrawal in {(inOther ? "b" : "a")}{height}, balance of {balance.Tip.Hash}");
                    }
                }
            }
            Assert.True(without > 50 && goes > 100, $"{without} {goes}");
        }

        /// <summary>
        /// The server of the history has a new block with the withdrawal and does not say so yet, while the other machine of its name has another block there. That history goes with no
        /// balance. When the block is said a moment later, the next check has an answer.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task ABlockThatIsNotSaidYet_GivesNoCoinTwice(int first)
        {
            var withdrawal = Withdrawal(10, 1);
            Completed(withdrawal);
            (_server.Balance, _server.Said) = (90_000_000, 999);
            using var other = new BitcoinServer(_server) { Balance = 100_000_000, Fork = 1_000 };
            other.Confirm(withdrawal.Txid, 0);
            using var name = new BitcoinServer { Machines = first == 0 ? new[] { _server, other } : new[] { other, _server } };
            Use(name);
            for (var i = 0; i < 16; i++)
            {
                if (i % 5 == 4) DepositBalanceLookup.ClearCache();
                if (i % 7 == 3) await new Client(name.Settings).GetServerVersion(); // (someone else is served by the next one)
                var most = await OwnerNeeds(0.95M, _vault);
                Assert.True(most.Status == OwnerDepositStatus.Unverifiable || most.DepositBalance <= 0.9M, $"{i}: {most}");
                HalfAMinuteLater();
            }

            DepositBalanceLookup.ClearCache();
            Use(_server);
            _server.AfterAnswer = method => { if (method == "blockchain.headers.subscribe") (_server.AfterAnswer, _server.Said) = (null, null); }; // (said right after the history)
            Assert.Equal(NotVerified, await OwnerNeeds(0.9M, _vault));
            Assert.Null(_server.Said);
            Assert.Equal((Left, true), (await OwnerNeeds(0.9M, _vault), _server.AfterAnswer == null));
        }

        /// <summary>A server gives the history and fails at its last block. It is not taken for one that refuses this vault's history: the next check asks it again.</summary>
        [Fact]
        public async Task FailedAtItsLastBlock_IsAskedForTheHistoryAgain()
        {
            Completed(Withdrawal(10, 3));
            (_server.Balance, _server.FailsOnce) = (90_000_000, "blockchain.headers.subscribe");
            Assert.Null(await DepositBalanceLookup.GetHistoryAsync(Vault.ToString()));
            Assert.Null(_server.FailsOnce);
            Assert.Equal((Left, 2), (await OwnerNeeds(0.9M, _vault), _server.Histories));
        }

        /// <summary>It gives the history and hangs at its last block: that has the time of one short answer, not of another history.</summary>
        [Fact]
        public async Task HangingAtItsLastBlock_IsGivenUpAfterTheTimeOfAShortAnswer()
        {
            Completed(Withdrawal(10, 3));
            _server.AfterAnswer = method => { if (method == "blockchain.headers.subscribe") System.Threading.Thread.Sleep(8_000); };
            var began = Environment.TickCount64;
            Assert.Null(await DepositBalanceLookup.GetHistoryAsync(Vault.ToString()));
            Assert.InRange(Environment.TickCount64 - began, 2_900, 6_500);
        }

        /// <summary>One server alone changes to another branch, at the same height, without having said a lower block. A history from before does not go with a balance from after.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ChangedToAnotherBranch_GivesNoCoinTwice(int confirmations)
        {
            var withdrawal = Withdrawal(10, confirmations);
            Completed(withdrawal);
            _server.Balance = 90_000_000;
            Use(_server);
            await Probe(_server);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            (_server.Balance, _server.Fork) = (100_000_000, 1_000 - confirmations + 1);
            _server.Confirm(withdrawal.Txid, 0);
            HalfAMinuteLater();
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            DepositBalanceLookup.ClearCache();
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
        }

        /// <summary>A block comes while a history is kept. It is mined on the one the withdrawal is in, or on the next, so that history still goes with the balance: nobody waits, and it is not asked for again.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task ABlockThatComesMeanwhile_KeepsNoOwnerWaiting(int confirmations)
        {
            var withdrawal = Withdrawal(10, confirmations);
            Completed(withdrawal);
            _server.Balance = 90_000_000;
            Use(_server);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            _server.Tip++;
            _server.Confirm(withdrawal.Txid, confirmations + 1);
            HalfAMinuteLater();
            Assert.Equal((Left, 1), (await OwnerNeeds(0.9M, _vault), _server.Histories));
        }

        /// <summary>Two blocks come while a history is kept: its last block and that of the balance name none in common. That holds one check up, and the next asks for the history anew, also when the vault has a deep withdrawal besides.</summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(1, true)]
        [InlineData(2, true)]
        public async Task TwoBlocksThatComeMeanwhile_HoldUpOneCheckAtMost(int confirmations, bool another)
        {
            if (another) Completed(Withdrawal(1, 20));
            var withdrawal = Withdrawal(10, confirmations);
            Completed(withdrawal);
            _server.Balance = 90_000_000;
            Use(_server);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            _server.Tip += 2;
            _server.Confirm(withdrawal.Txid, confirmations + 2);
            HalfAMinuteLater();
            Assert.Equal(NotVerified, await OwnerNeeds(0.9M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
        }

        /// <summary>The two machines are one block apart, and both have the withdrawal deep in their blocks. That their confirmations differ keeps nobody waiting.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task OneNameForTwoMachines_KeepsNoOwnerWaiting(int first)
        {
            for (var i = 0; i < 3; i++) Completed(Withdrawal(i == 0 ? 8 : 1, 10));
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            using var behind = new BitcoinServer(_server, 1, 90_000_000) { NoHistory = true };
            using var name = new BitcoinServer { Machines = first == 0 ? new[] { _server, behind } : new[] { behind, _server } };
            Use(name);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
        }

        /// <summary>It is put back to before the withdrawal, and nobody has looked at its height since. It says so itself with its balance: the next check does not wait for that look.</summary>
        [Theory]
        [InlineData(true, 20, false)]
        [InlineData(false, 20, false)]
        [InlineData(true, 11, false)]
        [InlineData(false, 11, false)]
        [InlineData(true, 20, true)]
        [InlineData(false, 20, true)]
        public async Task PutBackAndNotLookedAtYet_GivesNoCoinTwice(bool histories, int blocks, bool another)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var other = new BitcoinServer(_server) { NoHistory = !histories };
            var all = another ? new[] { _server, other } : new[] { _server };
            Use(all);
            await Probe(all);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            (_server.Tip, _server.Balance) = (1_000 - blocks, 100_000_000);
            _server.Confirm(withdrawal.Txid, 0);
            HalfAMinuteLater();
            if (another) Assert.Equal(Left, await OwnerNeeds(0.9M, _vault)); // (the other one is asked in its place at once)
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault)); // (alone, the coin is in the vault there, and counts as such)
        }

        /// <summary>
        /// Put back and noticed; it catches up between two looks at the heights, gives a history with the withdrawal, and is put back to the same state again. The next look finds it
        /// where it was at the last one.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task PutBackTwiceToTheSameState_GivesNoCoinTwice(bool historyRefusedLater, bool readBefore)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            _server.Balance = 90_000_000;
            Use(_server);
            await Probe(_server);
            if (readBefore) { Assert.Equal(Left, await OwnerNeeds(0.9M, _vault)); DepositBalanceLookup.ClearCache(); }
            PutBack();
            await Probe(_server);
            (_server.Tip, _server.Balance) = (1_000, 90_000_000);
            _server.Confirm(withdrawal.Txid, 10);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            PutBack();
            await Probe(_server);
            HalfAMinuteLater();
            if (historyRefusedLater) { DepositBalanceLookup.ClearCache(); _server.NoHistory = true; }
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));

            void PutBack()
            {
                (_server.Tip, _server.Balance) = (980, 100_000_000);
                _server.Confirm(withdrawal.Txid, 0);
            }
        }

        /// <summary>
        /// It goes back by three blocks, says there that it has the withdrawal in one of its last, and comes to its old height again on other blocks, which do not have it. Its balance is
        /// taken once two blocks have come after the withdrawal's: before that it could be on another branch.
        /// </summary>
        [Fact]
        public async Task BackAndUpToTheSameHeightOnOtherBlocks_GivesNoCoinTwice()
        {
            var withdrawal = Withdrawal(10, 8);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            using var second = new BitcoinServer(_server, 3, 90_000_000) { NoHistory = true }; // (at 997, with five confirmations)
            Use(second);
            await Probe(second);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            foreach (var (tip, confirmations, balance) in new[] { (994, 2, 90_000_000L), (995, 3, 90_000_000L), (997, 0, 100_000_000L) })
            {
                (second.Tip, second.Balance) = (tip, balance);
                second.Confirm(withdrawal.Txid, confirmations);
                HalfAMinuteLater();
                await Probe(second);
                Assert.Equal(confirmations > 2 ? Left : NotVerified, await OwnerNeeds(confirmations > 0 ? 0.9M : 0.95M, _vault));
            }
        }

        /// <summary>
        /// It gives a history with the withdrawal in one of its last blocks, says a last block from before that one, and comes to its old height again on other blocks. That history
        /// does not go with a balance from then: not when it was kept, and not in the look that has asked for it.
        /// </summary>
        [Theory]
        [InlineData(true, 994, 997)]
        [InlineData(false, 994, 997)]
        [InlineData(true, 994, 994)] // (its later blocks it had shown in the history alone)
        [InlineData(false, 994, 994)]
        [InlineData(true, 995, 997)]
        [InlineData(false, 995, 997)]
        public async Task AHistoryFromBeforeItWentBack_DoesNotGoWithALaterBalance(bool kept, int backTo, int saidBefore)
        {
            var withdrawal = Withdrawal(10, 6);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault)); // (what it pays is known from now on)
            using var second = new BitcoinServer(_server, 3, 90_000_000); // (at 997, with the withdrawal in block 995)
            Use(second);
            SaidLastBlock(second.Settings.Label, saidBefore);
            HalfAMinuteLater();
            if (kept)
            {
                Assert.Equal(995, (await DepositBalanceLookup.GetHistoryAsync(Vault.ToString()))!.Heights[withdrawal.Txid]);
                BackAndUp();
            }
            else
                second.AfterAnswer = method => { if (method == "blockchain.scripthash.get_history") { second.AfterAnswer = null; BackAndUp(); } };
            Assert.Equal(backTo < 995 ? NotVerified : Left, await OwnerNeeds(backTo < 995 ? 0.95M : 0.9M, _vault));
            Assert.Null(second.AfterAnswer);
            Assert.Equal(kept && backTo < 995 ? 2 : 1, second.Histories); // one that still holds is not asked for again

            void BackAndUp()
            {
                SaidLastBlock(second.Settings.Label, backTo);
                second.Balance = backTo < 995 ? 100_000_000 : 90_000_000;
                second.Confirm(withdrawal.Txid, backTo < 995 ? 0 : 3);
                SaidLastBlock(second.Settings.Label, 997);
            }
        }

        /// <summary>The look at the heights notes what a server says when it says it. While another one hangs it could have come up again.</summary>
        [Fact]
        public async Task ALowerBlock_IsNotedWhenItIsSaid_NotOnceAllHaveAnswered()
        {
            _server.DelayMs = 3_000;
            using var second = new BitcoinServer(_server, 3, 90_000_000);
            Use(second, _server);
            var before = PutBacks;
            var probe = ElectrumServerPool.ProbeAllAsync();
            var until = Environment.TickCount64 + 2_500;
            while (!PutBackSince(second.Settings.Label, before, 998) && Environment.TickCount64 < until) await Task.Delay(20);
            Assert.Equal((true, false, false), (PutBackSince(second.Settings.Label, before, 998), PutBackSince(_server.Settings.Label, before, 1_001), probe.IsCompleted));
            await probe;
            Assert.True(PutBackSince(_server.Settings.Label, before, 1_001));
        }

        /// <summary>However often a server's last block goes up and down, little is kept of it, and it tells what was said before from what was said since.</summary>
        [Fact]
        public void WhatIsKeptOfAServerThatGoesUpAndDown_HasAnEnd()
        {
            const string server = "up and down";
            var first = PutBacks;
            for (var tip = 1_000; tip < 1_200; tip++)
            {
                Assert.True(SaidLastBlock(server, tip + 1));
                var count = PutBacks;
                Assert.True(SaidLastBlock(server, tip));
                Assert.Equal((true, false, false), (PutBackSince(server, count, tip + 1), PutBackSince(server, count, tip), PutBackSince(server, PutBacks, tip + 1)));
                Assert.Equal((true, false), (PutBackSince(server, first, 1_001), PutBackSince(server, first, 1_000)));
            }
            var blocks = ((System.Collections.IDictionary)typeof(CompletedWithdrawalConfirmation).GetField("_blocksOf", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!)[server]!;
            Assert.InRange(((System.Collections.ICollection)blocks.GetType().GetField("Said")!.GetValue(blocks)!).Count, 2, 16);
        }

        /// <summary>
        /// One server alone. A deposit came since the balance that is remembered: a send that needs it is not refused by the old one, the server is asked anew. One of more than there is
        /// costs one more question, and while a block is filled one for the vault, however many wait on it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ADepositOfAMomentAgo_IsNotRefused(bool withdrawnFrom)
        {
            if (withdrawnFrom) Completed(Withdrawal(10, 10));
            _server.Balance = 90_000_000;
            Assert.Equal(Left, await OwnerNeeds(0.5M, _vault));
            _server.Balance = 190_000_000;
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 1.9M), await OwnerNeeds(1.5M, _vault));

            var asked = _server.Balances;
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
                for (var i = 0; i < 20; i++) Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 1.9M), await OwnerNeeds(2M, _vault));
            Assert.Equal(asked + 1, _server.Balances);

            // In a pass that began with the old balance, all that looks at the vault after the check goes by the new one too.
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
            {
                Assert.Equal(1.9M, (await VbtcOwnerDeposit.ReadAsync(_vault, Height, Vault.ToString())).Btc);
                _server.Balance = 290_000_000;
                Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 2.9M), await OwnerNeeds(2.5M, _vault));
                Assert.Equal(2.9M, (await VbtcOwnerDeposit.ReadAsync(_vault, Height, Vault.ToString())).Btc);
            }

            _server.NoBalance = true;
            Assert.Equal(NotVerified, await OwnerNeeds(3M, _vault)); // (an old balance is no refusal when there is no new one)
        }

        /// <summary>
        /// The last block and the balance come over one connection, also when the server tells of new blocks in between, and with them the server takes no longer in the pool's order than
        /// for one question. All questions about a withdrawal take one connection too.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatGoesTogether_ComesOverOneConnection(bool tellsOfNewBlocks)
        {
            Completed(Withdrawal(10, 10));
            (_server.Balance, _server.TellsOfNewBlocks, _server.DelayMs) = (90_000_000, tellsOfNewBlocks, 500);
            var balance = await DepositBalanceLookup.GetConfirmedBalanceAsync(Vault.ToString());
            Assert.Equal((0.9M, 1_000, 1), (balance.ConfirmedBtc, balance.Tip?.Height, _server.Connections));
            Assert.InRange(_server.Settings.LastLatencyMs!.Value, 490, 980);
            _server.NoHistory = true;
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            var (connections, places) = (_server.Connections, _server.Places);
            for (var i = 0; i < 3; i++) Completed(Withdrawal(1, 10));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            // For each of the three its confirmations, its body and its deposit's, and whether it is in a block there; and the balance anew.
            Assert.Equal((3 * 4 + 1, 3), (_server.Connections - connections, _server.Places - places));
        }

        /// <summary>Each of the two answers has the time one has: a slow server is not put aside because it is asked for both. One that gives none is given up after the time of one.</summary>
        [Theory]
        [InlineData(1_700, true)]
        [InlineData(8_000, false)]
        public async Task ASlowServer_HasItsTimeForEachAnswer(int msAnAnswer, bool answers)
        {
            (_server.Balance, _server.DelayMs) = (90_000_000, msAnAnswer);
            var began = Environment.TickCount64;
            Assert.Equal(answers ? 0.9M : null, (await DepositBalanceLookup.GetConfirmedBalanceAsync(Vault.ToString())) is { Answered: true } given ? given.ConfirmedBtc : (decimal?)null);
            Assert.InRange(Environment.TickCount64 - began, 2_900, 5_500);
            Assert.Equal(answers ? 0UL : 1UL, _server.Settings.FailCount);
        }

        /// <summary>Once that connection is lost no other is opened for the rest: it could reach another machine.</summary>
        [Fact]
        public async Task WhenTheConnectionIsLost_NothingIsAskedOverAnother()
        {
            using var client = new Client(_server.Settings) { OneConnection = true };
            Assert.Equal(1_000, (await client.GetTip())!.Height);
            _server.HangsUpOnHistory = true;
            _ = await client.GetHistory(Vault);
            Assert.False(client.LastCallAnswered);
            Assert.Null(await client.GetTip());
            Assert.Equal((false, "the connection is closed", 1), (client.LastCallAnswered, client.LastFailure, _server.Connections));

            // One that was given up, at its first question or later, opens none either.
            foreach (var questions in new[] { 0, 1 })
            {
                using var other = new Client(_server.Settings) { OneConnection = true };
                for (var i = 0; i < questions; i++) Assert.NotNull(await other.GetTip());
                if (questions == 0) (other.ConnectTimeout, other.RequestTimeout) = (TimeSpan.FromTicks(1), TimeSpan.FromTicks(1));
                if (questions == 0) Assert.Null(await other.GetTip());
                other.Dispose();
                (other.ConnectTimeout, other.RequestTimeout) = (TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
                Assert.Null(await other.GetTip());
                Assert.Equal("the connection is closed", other.LastFailure);
            }
        }

        /// <summary>The fastest server is stuck before a deep withdrawal, and is not known to be behind: what it says does not show it. Its history is asked for once, and not at each check.</summary>
        [Fact]
        public async Task TheHistoryOfTheFastestThatLacksIt_IsAskedOnce()
        {
            Completed(Withdrawal(10, 8));
            _server.Balance = 90_000_000;
            using var stuck = new BitcoinServer(_server, 9, 100_000_000) { Claims = 990 };
            Use(_server);
            await Probe(_server);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            for (var i = 0; i < 4; i++)
            {
                Use(stuck, _server);
                await Probe(stuck, _server);
                Assert.False(stuck.Settings.IsLagging);
                DepositBalanceLookup.ClearCache();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            }
            Assert.Equal((1, 1), (stuck.Histories, _server.Histories));
        }
    }
}
