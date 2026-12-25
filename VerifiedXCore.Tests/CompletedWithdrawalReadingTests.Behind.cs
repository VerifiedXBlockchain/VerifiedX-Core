using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.DataEncoders;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.CompletedWithdrawalConfirmation;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin server that is behind has a coin still in the vault's balance that a withdrawal has taken out of it. However deep the withdrawal
    /// is on the others, whichever of them answers first and however few there are, the owner is never given the coin twice.
    /// </summary>
    public partial class CompletedWithdrawalReadingTests
    {
        private static readonly ConcurrentDictionary<int, BlockHeader> _mined = new();

        /// <summary>The header of the block at a height, from 900 on: each is mined on the one before it.</summary>
        private static string Header(int height)
        {
            lock (_mined)
            {
                for (var h = 900; h <= height; h++)
                    if (!_mined.ContainsKey(h)) _mined[h] = MinedOn(h == 900 ? uint256.Zero : _mined[h - 1].GetHash());
                return Hex(_mined[height]);
            }
        }

        private static BlockHeader MinedOn(uint256 before, uint bits = 0x207fffff, bool meets = true)
        {
            var header = Net.Consensus.ConsensusFactory.CreateBlockHeader();
            (header.HashPrevBlock, header.HashMerkleRoot, header.Bits) = (before, new uint256(RandomUtils.GetBytes(32)), new Target(bits));
            while (header.CheckProofOfWork() != meets) header.Nonce++;
            return header;
        }

        private static string Hex(BlockHeader header) => Encoders.Hex.EncodeData(header.ToBytes());

        /// <summary>The first is the fastest: it is asked first unless something is known against it.</summary>
        private static void Use(params BitcoinServer[] servers)
        {
            for (var i = 0; i < servers.Length; i++) servers[i].Settings.LastLatencyMs = 1_000 * i;
            Globals.ClientSettings = servers.Select(s => s.Settings).ToList();
        }

        private static async Task Probe(params BitcoinServer[] servers)
        {
            await ElectrumServerPool.ProbeAllAsync();
            for (var i = 0; i < servers.Length; i++) servers[i].Settings.LastLatencyMs = 1_000 * i;
        }

        private static readonly OwnerDepositCheck Left = new(OwnerDepositStatus.Checked, 0.9M);

        /// <summary>
        /// 0.1 of the vault's 1 BTC was withdrawn, and the server that answers first does not have that block yet. The 0.9 that are left can be spent
        /// and no more, whether servers give the vault's history or none does, whether the withdrawal had been read before,
        /// with two servers or three, and also until the next look at the servers' heights.
        /// </summary>
        [Theory]
        [InlineData(2, 10, 10, true, true, true)]
        [InlineData(2, 10, 10, true, true, false)]
        [InlineData(2, 10, 10, true, false, true)]
        [InlineData(2, 10, 10, false, true, true)]
        [InlineData(2, 10, 10, false, true, false)]
        [InlineData(2, 10, 10, false, false, true)]
        [InlineData(2, 10, 10, false, false, false)]
        [InlineData(2, 6, 6, true, true, true)]
        [InlineData(2, 6, 6, false, true, false)]
        [InlineData(3, 10, 10, true, true, false)]
        [InlineData(3, 10, 10, false, true, false)]
        [InlineData(2, 10, 50, false, true, false)] // (the withdrawal is older than that: both have it)
        public async Task AServerThatIsBehind_GivesNoCoinTwice(int servers, int blocks, int confirmations, bool histories, bool readBefore, bool probed)
        {
            Completed(Withdrawal(10, confirmations));
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var behind = new BitcoinServer(_server, blocks, confirmations > blocks ? 90_000_000 : 100_000_000) { NoHistory = !histories };
            using var third = new BitcoinServer(_server) { NoHistory = !histories };
            if (readBefore) Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            var all = new[] { behind, _server, third }.Take(servers).ToArray();
            Use(all);
            if (probed) await Probe(all);
            foreach (var need in new[] { 0.9M, 0.95M, 0.9M, 1M })
            {
                DepositBalanceLookup.ClearCache();
                var check = await OwnerNeeds(need, _vault);
                if (need <= 0.9M) Assert.Equal(Left, check);
                else Assert.True(check == Left || check == NotVerified, $"{need}: {check}");
            }
        }

        /// <summary>
        /// The others do not answer for a moment and the one that is behind is asked alone. By its history, or by what it says of the withdrawal, the coin is
        /// still in the vault. That there is no more than what is left is known once the others answer again.
        /// </summary>
        [Theory]
        [InlineData(2, true)]
        [InlineData(2, false)]
        [InlineData(3, true)]
        [InlineData(3, false)]
        public async Task TheOneThatIsBehindAlone_GivesNoCoinTwice(int servers, bool histories)
        {
            Completed(Withdrawal(10, 10));
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            using var behind = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = !histories };
            using var third = new BitcoinServer(_server) { NoHistory = !histories };
            var all = new[] { behind, _server, third }.Take(servers).ToArray();
            Use(all);
            await Probe(all);
            foreach (var other in all.Skip(1)) ElectrumServerPool.ReportFailure(other.Settings, "for a moment");
            foreach (var need in new[] { 0.9M, 0.95M })
            {
                DepositBalanceLookup.ClearCache();
                var check = await OwnerNeeds(need, _vault);
                Assert.Equal(need == 0.9M ? Left : NotVerified, check);
            }
            await Probe(all);
            var asked = _server.Asked.Count + third.Asked.Count;
            DepositBalanceLookup.ClearCache();
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            Assert.Equal(asked, _server.Asked.Count + third.Asked.Count); // what was read of the withdrawal is still known
        }

        /// <summary>The balance it gave while it was behind is remembered for a while. That it has caught up since does not make it one without the coin.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABalanceFromBeforeItCaughtUp_IsNotTakenWithTheWithdrawal(bool histories)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var behind = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = !histories };
            Use(behind, _server);
            Assert.Equal(1M, (await DepositBalanceLookup.GetConfirmedBalanceAsync(Vault.ToString())).ConfirmedBtc);
            behind.Confirm(withdrawal.Txid, 10);
            (behind.Tip, behind.Settings.TipHeight, behind.Balance) = (1_000, 1_000, 90_000_000);
            Assert.Equal(Left, await OwnerNeeds(0.95M, _vault));
        }

        /// <summary>
        /// No server gives the history. A server was behind at the last look at the heights and is not any more, so the height it had says nothing of the
        /// block the withdrawal is in. Until the next look and after it, the other one's balance still has the coin in it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneThatCaughtUpSinceTheLastLook_VouchesForNoOther(bool lookedAgain)
        {
            Completed(Withdrawal(10, 10));
            (_server.Balance, _server.NoHistory, _server.Claims) = (90_000_000, true, 988);
            using var behind = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = true };
            Use(behind, _server);
            await Probe(behind, _server);
            _server.Claims = null;
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            if (lookedAgain) await Probe(behind, _server);
            foreach (var away in new[] { false, true })
            {
                if (away) ElectrumServerPool.ReportFailure(_server.Settings, "for a moment");
                DepositBalanceLookup.ClearCache();
                var check = await OwnerNeeds(0.95M, _vault);
                Assert.True(check == Left || check == NotVerified, $"{away}: {check}");
            }
        }

        /// <summary>
        /// One server alone, whose balances are ten blocks behind the node it passes the question for confirmations on to. Without a history, or when it
        /// fails once to give it, that node's word is not taken for its balance.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ItsNodeIsAhead_AndItsBalanceIsNot(bool failsOnce)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Tip, _server.NodeTip, _server.Balance, _server.Hidden) = (990, 1_000, 100_000_000, withdrawal.Txid);
            if (failsOnce) _server.FailsOnce = "blockchain.scripthash.get_history";
            else _server.NoHistory = true;
            await Probe(_server);
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            }
            (_server.Tip, _server.Balance, _server.Hidden) = (1_000, 90_000_000, null);
            DepositBalanceLookup.ClearCache();
            Assert.Equal(Left, await OwnerNeeds(0.95M, _vault));
        }

        /// <summary>
        /// One of three is stuck on a block of its own at the height of the withdrawal's, which is not in it. The others, whose word it was, do not answer for a moment.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnotherBlockAtTheSameHeight_IsNotTheWithdrawals(bool histories)
        {
            var withdrawal = Withdrawal(10, 11);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var third = new BitcoinServer(_server) { NoHistory = !histories };
            using var stuck = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = !histories };
            stuck.Confirm(withdrawal.Txid, 0);
            Use(_server, third, stuck);
            await Probe(_server, third, stuck);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            foreach (var other in new[] { _server, third }) ElectrumServerPool.ReportFailure(other.Settings, "for a moment");
            DepositBalanceLookup.ClearCache();
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
        }

        /// <summary>A server that had the withdrawal, and is put back to a state from before it, is not taken by what it had.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneThatFellBack_IsAskedAgain(bool histories)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var other = new BitcoinServer(_server) { NoHistory = !histories };
            Use(_server, other);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            (_server.Tip, _server.Balance) = (980, 100_000_000);
            _server.Confirm(withdrawal.Txid, 0);
            await Probe(_server, other);
            ElectrumServerPool.ReportFailure(other.Settings, "for a moment");
            DepositBalanceLookup.ClearCache();
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
        }

        /// <summary>
        /// What was found of a server's blocks is not asked again, also when the look at the heights gives none, or a lower one for once. Another in step that has the
        /// block says so itself when the first is away.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public async Task WhatAServerHas_IsAskedOnce(int blocksApart)
        {
            for (var i = 0; i < 10; i++) Completed(Withdrawal(1, 10));
            (_server.Balance, _server.NoHistory, _server.Settings.TipHeight) = (90_000_000, true, null); // (no look at the heights yet)
            using var second = new BitcoinServer(_server, blocksApart, 90_000_000) { NoHistory = true };
            Use(_server, second);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            var asked = (_server.Asked.Count, _server.Places);
            Assert.Equal(10, _server.Places);
            for (var i = 0; i < 3; i++)
            {
                if (i == 0) _server.FailsOnce = "blockchain.headers.subscribe";
                _server.Claims = i == 1 ? 999 : null;
                await Probe(_server, second);
                DepositBalanceLookup.ClearCache();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            }
            Assert.Equal((asked, 0), ((_server.Asked.Count, _server.Places), second.Places));
            ElectrumServerPool.ReportFailure(_server.Settings, "for a moment");
            for (var i = 0; i < 2; i++)
            {
                DepositBalanceLookup.ClearCache();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
                Assert.Equal((10, 10), (second.Asked.Count, second.Places));
            }
        }

        /// <summary>
        /// Another server is the fastest by now, and gives the balances that are asked for ahead. It is asked once whether it has the withdrawals too, and from then on
        /// that balance is all it takes. One that gives no history is not asked again for a while, and the one that is known is used.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhenAnotherIsTheFastest_ItIsAskedOnceToo(bool givesAHistory)
        {
            Completed(Withdrawal(10, 10));
            _server.Balance = 90_000_000;
            using var second = new BitcoinServer(_server) { NoHistory = !givesAHistory };
            Use(_server, second);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            Use(second, _server);
            var (histories, balances) = (_server.Histories, 0);
            for (var i = 0; i < 4; i++)
            {
                ((System.Collections.IDictionary)typeof(DepositBalanceLookup).GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Clear(); // (30 seconds later)
                (second.Settings.LastLatencyMs, balances) = (0, _server.Balances + second.Balances);
                _ = await DepositBalanceLookup.GetConfirmedBalanceAsync(Vault.ToString()); // (ahead)
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
                Assert.Equal((histories, 1), (_server.Histories, second.Histories));
                if (givesAHistory && i > 0) Assert.Equal(balances + 1, _server.Balances + second.Balances);
            }
        }

        /// <summary>While a block is filled, a server is asked once about the vault's withdrawals, however many transactions wait on it.</summary>
        [Fact]
        public async Task WithoutAHistory_ManyThatWait_CostABlockNoMoreThanOne()
        {
            await InAPool(async () =>
            {
                (_server.Balance, _server.NoHistory) = (90_000_000, true);
                var withdrawal = Withdrawal(10, 10);
                var (uid, tx) = Pending(1, 0.95M, address: Vault, withdrawn: withdrawal);
                for (var i = 1; i < 25; i++) TransactionData.GetPool().InsertSafe(Send(uid, tx.FromAddress, 0.95M, nonce: i));
                Assert.Equal(Left, await OwnerNeeds(0.9M, uid));
                using var behind = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = true };
                using var too = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = true };
                Use(behind, too, _server);
                ElectrumServerPool.ReportFailure(_server.Settings, "for a moment");
                for (var pass = 0; pass < 2; pass++)
                {
                    var before = (behind.Asked.Count + too.Asked.Count, behind.Balances + too.Balances);
                    Assert.Empty(await TransactionData.ProcessTxPool());
                    Assert.InRange(behind.Asked.Count + too.Asked.Count - before.Item1, 1, 3); // the first look's two, and the second's
                    Assert.InRange(behind.Balances + too.Balances - before.Item2, 1, 2);
                    Assert.Equal(25, TransactionData.GetPool().Count());
                }
            });
        }

        /// <summary>The server that has the withdrawal gives no balance, or goes away between the two: another is asked for both.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhenItGivesNoBalance_AnotherIsAskedForBoth(bool histories)
        {
            Completed(Withdrawal(10, 10));
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var second = new BitcoinServer(_server) { NoHistory = !histories };
            Use(_server, second);
            _server.NoBalance = true;
            for (var i = 0; i < 2; i++)
            {
                DepositBalanceLookup.ClearCache();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            }
        }

        /// <summary>A block comes after the server was asked for its last one and before it says the confirmations: they are of the new one.</summary>
        [Fact]
        public async Task ABlockThatComesBetweenTheQuestions_IsNoticed()
        {
            var withdrawals = Enumerable.Range(0, 2).Select(_ => Withdrawal(5, 10)).ToList();
            withdrawals.ForEach(w => Completed(w));
            using var first = new BitcoinServer(_server) { NoHistory = true, Tip = 985, NodeTip = 1_000 }; // (it says enough, and has none in its own blocks)
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            Use(first, _server);
            _server.AfterAnswer = method =>
            {
                if (method != "blockchain.headers.subscribe" || _server.Tip > 1_000) return;
                _server.Tip++;
                withdrawals.ForEach(w => _server.Confirm(w.Txid, 11));
            };
            Assert.Equal(0M, await NotYetCountedAmountAsync(_vault, Height));
            Assert.Equal(1_001, _server.Tip);
        }

        /// <summary>While a block is filled: a transfer of more than is left is in none, one of what is left is in the first.</summary>
        [Theory]
        [InlineData(0.95, true)]
        [InlineData(0.95, false)]
        [InlineData(0.9, true)]
        [InlineData(0.9, false)]
        public async Task ABlockTakesNoMoreThanIsLeft(decimal amount, bool histories)
        {
            await InAPool(async () =>
            {
                (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
                var (uid, tx) = Pending(1, amount, address: Vault, withdrawn: Withdrawal(10, 10));
                Assert.Equal(Left, await OwnerNeeds(0.9M, uid));
                using var behind = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = !histories };
                Use(behind, _server);
                for (var pass = 0; pass < 3; pass++)
                {
                    if (pass == 1) await Probe(behind, _server);
                    DepositBalanceLookup.ClearCache();
                    var block = await TransactionData.ProcessTxPool();
                    if (amount > 0.9M) Assert.Empty(block);
                    else Assert.Equal(tx.Hash, Assert.Single(block).Hash);
                }
            });
        }

        // ── Which of the servers is behind ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// One server says a height that nobody else has, and it is false. The honest one is asked as before, and what an owner has is found, with a history and
        /// without. Also when the other showed blocks for its height at first, because the honest one was behind then.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task AFalseHeight_PutsNobodyAside(bool histories, bool wasBehind)
        {
            Completed(Withdrawal(10, 10));
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var claims = new BitcoinServer(_server) { NoHistory = !histories, Claims = 5_000_000 };
            if (wasBehind)
            {
                using var behind = new BitcoinServer(_server, 10, 100_000_000) { NoHistory = !histories };
                Use(claims, behind);
                await Probe(claims, behind);
                Assert.True(behind.Settings.IsLagging);
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            }
            Use(claims, _server);
            await Probe(claims, _server);
            Assert.Equal((false, false), (_server.Settings.IsLagging, claims.Settings.IsLagging));
            Assert.Equal(new[] { claims.Settings, _server.Settings }, ElectrumServerPool.GetCandidates());
            claims.NoBalance = true;                               // what is found is the honest one's
            for (var i = 0; i < 3; i++) { DepositBalanceLookup.ClearCache(); _ = await OwnerNeeds(0.9M, _vault); }
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
        }

        /// <summary>
        /// A server says a false height when nobody else answers, or shows four true blocks for it when the honest one is that far behind. Then it is right again, or gone.
        /// A third one that never answers changes nothing: what an owner has is found, with no server's height kept against another.
        /// </summary>
        [Theory]
        [InlineData("alone", false, false)]
        [InlineData("alone", true, true)]
        [InlineData("shown", false, true)]
        [InlineData("shown", true, false)]
        public async Task AFalseHeightSaidOnce_KeepsNoOwnerWaiting(string said, bool aThirdIsDead, bool gone)
        {
            Completed(Withdrawal(10, 100));
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            using var claims = new BitcoinServer(_server) { NoHistory = true, Claims = 5_000_000 };
            using var behind = new BitcoinServer(_server, 10, 90_000_000) { NoHistory = true };
            var dead = new BitcoinServer(_server) { NoHistory = true };
            dead.Dispose();
            BitcoinServer[] With(BitcoinServer honest) => aThirdIsDead ? new[] { claims, honest, dead } : new[] { claims, honest };
            if (said == "alone") _server.FailsOnce = "blockchain.headers.subscribe";
            var honest = said == "alone" ? _server : behind;
            Use(With(honest));
            await Probe(With(honest));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            if (gone) claims.Dispose();
            else claims.Claims = null;
            Use(With(_server));
            for (var i = 0; i < 3; i++)
            {
                await Probe(With(_server));
                DepositBalanceLookup.ClearCache();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            }
        }

        /// <summary>
        /// Of two servers one says a height that is too low, with a header on which the other's blocks do not follow: it makes it up, or is stuck on a block that is not in
        /// the chain any more. The honest one is asked as before.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public async Task AFalseLowHeight_PutsNobodyAside(bool histories, bool stuck)
        {
            Completed(Withdrawal(10, stuck ? 8 : 100));
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var low = stuck ? new BitcoinServer(_server, 9, 100_000_000) { NoHistory = !histories, Claims = 990 }
                : new BitcoinServer(_server) { NoHistory = !histories, Claims = 900, NoBalance = true };
            Use(low, _server);
            for (var i = 0; i < 3; i++)
            {
                await Probe(low, _server);
                Assert.False(_server.Settings.IsLagging);
                DepositBalanceLookup.ClearCache();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            }
        }

        /// <summary>
        /// The one that is right shows the blocks that the others do not have: with two servers, and when more are behind alike, so that no second has its height. The one
        /// behind then comes after it. It is not left out, as some questions take two servers' answers, and not marked any more once it has caught up.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(1, true)] // (a server that does not answer is not one that is in step)
        [InlineData(3, false)]
        public async Task TheOneThatIsRight_ShowsItsBlocks(int others, bool andOneIsDead)
        {
            var withdrawal = Withdrawal(1, 50);
            var dead = new BitcoinServer(_server);
            dead.Dispose();
            var behind = Enumerable.Range(0, others).Select(_ => new BitcoinServer(_server, 4, 0)).ToList();
            try
            {
                Use((andOneIsDead ? behind.Append(dead) : behind).Append(_server).ToArray());
                Assert.NotEqual(_server.Settings, ElectrumServerPool.GetCandidates()[0]);
                await Probe(behind.Append(_server).ToArray());
                Assert.All(behind, b => Assert.True(b.Settings.IsLagging));
                Assert.False(_server.Settings.IsLagging);
                Assert.Equal(_server.Settings, ElectrumServerPool.GetCandidates()[0]);
                Assert.Equal(others + 1, ElectrumServerPool.GetCandidates().Count);
                behind[0].Settings.Host = "localhost";             // (two hosts have to agree)
                Assert.Equal(46, await BitcoinTransactionService.GetAgreedConfirmations(withdrawal.Txid));

                // One that does not answer keeps its mark; one that has caught up loses it.
                behind[0].Dispose();
                await ElectrumServerPool.ProbeAllAsync();
                Assert.Equal((true, null), (behind[0].Settings.IsLagging, behind[0].Settings.TipHeight));
                behind[0].Settings.TipHeight = 1_000;
                ElectrumServerPool.ApplyTipLag(Globals.ClientSettings!);
                Assert.False(behind[0].Settings.IsLagging);
            }
            finally { behind.ForEach(b => b.Dispose()); }
        }

        /// <summary>Up to three blocks apart is in step, and nothing is asked for that.</summary>
        [Fact]
        public async Task ThreeBlocksApart_IsInStep()
        {
            using var second = new BitcoinServer(_server, 3, 0);
            Use(second, _server);
            _server.Shows = "";
            await Probe(second, _server);
            Assert.All(Globals.ClientSettings!, s => Assert.False(s.IsLagging));
        }

        /// <summary>What is shown counts only as blocks mined on the other's last one, each with its work.</summary>
        [Theory]
        [InlineData("nothing")]
        [InlineData("too few")]
        [InlineData("other blocks")]
        [InlineData("not in a row")]
        [InlineData("no work")]
        [InlineData("easier blocks")]
        [InlineData("no headers")]
        public async Task BlocksThatDoNotFollow_ProveNothing(string shown)
        {
            using var honest = new BitcoinServer(_server, 10, 0);
            _ = Header(1_000);
            var last = _mined[990].GetHash();
            string Mined(params (uint Bits, bool Meets)[] blocks)
            {
                var (hex, before) = ("", last);
                foreach (var (bits, meets) in blocks)
                {
                    var header = MinedOn(before, bits, meets);
                    (hex, before) = (hex + Hex(header), header.GetHash());
                }
                return hex;
            }
            const uint same = 0x207fffff;
            Assert.True(ElectrumServerPool.FollowOn(Header(990), Mined((same, true), (same, true), (same, true), (same, true))));
            _server.Shows = shown switch
            {
                "nothing" => "",
                "too few" => Header(991) + Header(992) + Header(993),
                "other blocks" => Header(981) + Header(982) + Header(983) + Header(984),
                "not in a row" => Header(991) + Header(992) + Header(994) + Header(995),
                "no work" => Mined((same, true), (same, true), (same, true), (0x1f00ffff, false)),
                "easier blocks" => Mined((0x1f7fffff, true), (same, true), (same, true), (same, true)),
                _ => new string('z', 4 * 160),
            };
            Use(honest, _server);
            await Probe(honest, _server);
            Assert.False(honest.Settings.IsLagging);
            Assert.Equal(0UL, _server.Settings.FailCount);
        }
    }
}
