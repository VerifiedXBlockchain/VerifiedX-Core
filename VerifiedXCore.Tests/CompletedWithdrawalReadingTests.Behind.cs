using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NBitcoin;
using NBitcoin.DataEncoders;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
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

        private static readonly ConcurrentDictionary<(int Fork, int Height), BlockHeader> _minedOnFork = new();

        /// <summary>The header of the block at a height, from 900 on: each is mined on the one before it. With a <paramref name="fork"/>, those from that height on are others.</summary>
        private static string Header(int height, int fork = int.MaxValue)
        {
            lock (_mined)
            {
                if (height >= fork)
                {
                    _ = Header(fork - 1);
                    for (var h = fork; h <= height; h++)
                        if (!_minedOnFork.ContainsKey((fork, h))) _minedOnFork[(fork, h)] = MinedOn((h == fork ? _mined[h - 1] : _minedOnFork[(fork, h - 1)]).GetHash());
                    return Hex(_minedOnFork[(fork, height)]);
                }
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

        /// <summary>
        /// The last block kept for the wallet to show is one that two servers reach: one that alone claims a later block does not decide, and one that is behind is left out. Of a
        /// single server its own is kept, with its name, its header's time and when it was asked; and it stays, with that time, when none answers.
        /// </summary>
        [Fact]
        public async Task TheLastBlockKept_IsOneThatServersInStepName()
        {
            using var heard = new HeardOfBitcoin();
            _server.Tip = 1_000;
            using var ahead = new BitcoinServer { Tip = 1_002 };
            using var behind = new BitcoinServer { Tip = 950 };
            var before = VerifiedXCore.Utilities.RunningTime.UtcNow;
            Use(ahead, _server, behind);
            await Probe(ahead, _server, behind);
            var tip = ElectrumServerPool.LastTip!;
            Assert.Equal((_server.Settings.Label, 1_000L), (tip.Server, tip.Height));
            Assert.InRange(tip.AtUtc, before, VerifiedXCore.Utilities.RunningTime.UtcNow);

            Use(_server);
            await Probe(_server);
            tip = ElectrumServerPool.LastTip!;
            Assert.Equal((1_000L, (long?)TimeOf(Header(1_000))), (tip.Height, tip.BlockTime));

            _server.FailsOnce = "blockchain.headers.subscribe";
            await Probe(_server);
            Assert.Same(tip, ElectrumServerPool.LastTip);

            // What waits at an address, as the servers themselves list it: a coin given to it, and a payment out of it that left nothing there.
            await Probe(_server);
            var address = Vault.ToString();
            BtcTx Paying(long sats)
            {
                var tx = Net.CreateTransaction();
                tx.Inputs.Add(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0));
                tx.Outputs.Add(Money.Satoshis(sats), Vault);
                return tx;
            }
            var (given, spent) = (Paying(50_000), Paying(60_000));
            var payment = Net.CreateTransaction();
            payment.Inputs.Add(new OutPoint(spent.GetHash(), 0));
            payment.Outputs.Add(Money.Satoshis(59_000), Dest);
            _server.Add(spent, 100);
            _server.Add(given, 50);
            _server.Add(payment, 40);
            _server.Add(Paying(70_000), 2); // not as deep as a report takes
            heard.AskTheServers();
            VaultAddressLookups.Of(address, 930, out var unanswered);
            await HeardOfBitcoin.Idle();
            var listed = VaultAddressLookups.Of(address, 930, out unanswered)!;
            Assert.False(unanswered);
            Assert.Equal(new[] { (951, given.GetHash().ToString(), true), (961, payment.GetHash().ToString(), false) }, listed.Transactions);
            Assert.Equal(1_000 - VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Depth, listed.Through);

            static uint TimeOf(string header) => VerifiedXCore.Bitcoin.Attestation.BtcHeader.TryParse(header, out var read) ? read!.Time : 0;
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
            var check = await OwnerNeeds(0.9M, _vault);
            Assert.True(check == Left || check == NotVerified, $"{check}"); // (what it said is taken until its next block is heard of, and is no shortfall)
            await Probe(_server);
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

        /// <summary>A server that had the withdrawal, and is put back to a state from before it, is not taken by what it had. Its own height tells, also when no other does.</summary>
        [Theory]
        [InlineData(true, "for a moment")]
        [InlineData(false, "for a moment")]
        [InlineData(true, "is dead")]
        [InlineData(false, "is dead")]
        [InlineData(true, "is not there")]
        [InlineData(false, "is not there")]
        public async Task OneThatFellBack_IsAskedAgain(bool histories, string theOther)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            using var other = new BitcoinServer(_server) { NoHistory = !histories };
            var all = theOther == "is not there" ? new[] { _server } : new[] { _server, other };
            Use(all);
            await Probe(all);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            (_server.Tip, _server.Balance) = (980, 100_000_000);
            _server.Confirm(withdrawal.Txid, 0);
            if (theOther == "is dead") other.Dispose();
            await Probe(all);
            if (theOther == "for a moment") ElectrumServerPool.ReportFailure(other.Settings, theOther);
            DepositBalanceLookup.ClearCache();
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
        }

        /// <summary>
        /// The history it gave before it was put back is remembered for a while. It vouches for none of its balances from then on, also not when a check in that while had it.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task AHistoryFromBeforeItWasPutBack_DoesNotVouchForIt(bool alone, bool checkedInBetween)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            _server.Balance = 90_000_000;
            using var other = new BitcoinServer(_server);
            var all = alone ? new[] { _server } : new[] { _server, other };
            Use(all);
            await Probe(all);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            var look = new VaultHistory(Vault.ToString());         // (a pass that is under way goes on with it)
            Assert.NotNull(await look.GetAsync());
            (_server.Tip, _server.Balance) = (980, 100_000_000);
            _server.Confirm(withdrawal.Txid, 0);
            await Probe(all);
            HalfAMinuteLater();
            if (!alone) ElectrumServerPool.ReportFailure(other.Settings, "for a while");
            if (checkedInBetween) _ = await NotYetCountedAmountAsync(_vault, Height, Vault.ToString(), history: look);
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
                DepositBalanceLookup.ClearCache();
            }
        }

        /// <summary>
        /// It is put back, and the look at the heights notices that, while a check is under way that goes by what it said before: by a history that is on its way or was
        /// there, or by what it said of one withdrawal until it is asked about the next. The owner is not given the coin twice, by this check or the next.
        /// </summary>
        [Theory]
        [InlineData("blockchain.scripthash.get_history")]
        [InlineData("blockchain.transaction.get")]
        [InlineData("blockchain.headers.subscribe")]
        [InlineData("blockchain.transaction.get_merkle")]
        public async Task PutBackWhileACheckIsUnderWay_GivesNoCoinTwice(string answered)
        {
            var (first, later) = (Withdrawal(10, 10), Withdrawal(1, 100));
            Completed(first);
            (_server.Balance, _server.NoHistory) = (90_000_000, answered is "blockchain.headers.subscribe" or "blockchain.transaction.get_merkle");
            await Probe(_server);
            if (answered == "blockchain.headers.subscribe")
            {
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault)); // the first is known to be deep there, and the check begins before anybody has noticed
                PutBack();
            }
            Completed(later);
            if (answered != "blockchain.headers.subscribe") _server.Balance = 89_000_000;
            _server.AfterAnswer = method =>
            {
                if (method != answered) return;
                _server.AfterAnswer = null;
                PutBack();
                Probe(_server).Wait();
            };
            HalfAMinuteLater();
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
                Assert.Null(_server.AfterAnswer);
            }
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.89M), await OwnerNeeds(0.89M, _vault));

            void PutBack()
            {
                (_server.Tip, _server.Balance) = (980, 99_000_000);
                _server.Confirm(first.Txid, 0);
                _server.Confirm(later.Txid, 80);
            }
        }

        /// <summary>
        /// A pass that fills a block looks at a vault once for all of its transactions. At the first of them the withdrawal could not be read; before the next the server is put
        /// back. Its history from before does not go with its balance from after: the pass asks another, or leaves the transaction for a later block.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PutBackBetweenTwoTransactionsOfAPass_GivesNoCoinTwice(bool alone)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            _server.Balance = 90_000_000;
            using var other = new BitcoinServer(_server);
            var all = alone ? new[] { _server } : new[] { _server, other };
            Use(all);
            await Probe(all);
            using (ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal))
            {
                foreach (var server in all) server.Body = _ => null;
                Assert.Equal(NotVerified, await OwnerNeeds(0.9M, _vault));
                Assert.Equal((1, 0), (_server.Histories, _server.Balances));
                foreach (var server in all) server.Body = null;
                (_server.Tip, _server.Balance) = (980, 100_000_000);
                _server.Confirm(withdrawal.Txid, 0);
                await Probe(all);
                Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
                Assert.Equal(alone ? NotVerified : Left, await OwnerNeeds(0.9M, _vault));
            }
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault)); // (the coin is in the vault there, and counts as such)
        }

        /// <summary>
        /// That a server was put back is told by a count, whatever time an answer has. A history from before does not count, also when it is dated an hour later. Without one from
        /// before, what it says since counts.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PutBack_IsNotToldByTheClock(bool historyBefore)
        {
            var withdrawal = Withdrawal(10, 100);
            Completed(withdrawal);
            _server.Balance = 90_000_000;
            await Probe(_server);
            if (historyBefore)
            {
                _server.Body = _ => null;
                Assert.Equal(NotVerified, await OwnerNeeds(0.9M, _vault)); // there is a history, and the withdrawal could not be read
                _server.Body = null;
                AnHourLater();
            }
            _server.Tip = 980;
            _server.Confirm(withdrawal.Txid, historyBefore ? 0 : 80);
            if (historyBefore) _server.Balance = 100_000_000;
            await Probe(_server);
            Assert.Equal(historyBefore ? NotVerified : Left, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));

            // (So is dated the history there is.)
            static void AnHourLater()
            {
                var hidden = BindingFlags.Static | BindingFlags.NonPublic;
                var histories = (Dictionary<string, DepositHistory>)typeof(DepositBalanceLookup).GetField("_histories", hidden)!.GetValue(null)!;
                foreach (var (address, history) in histories.ToList()) histories[address] = history with { AtUtc = history.AtUtc.AddHours(1) };
            }
        }

        /// <summary>Two servers are known to have the withdrawal. The one asked for the balance is put back meanwhile: the other is asked then, and the owner need not try again.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhenOneIsPutBack_TheOtherThatHasThemIsAsked(bool fillsABlock)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            using var other = new BitcoinServer(_server) { NoHistory = true };
            foreach (var order in new[] { new[] { other, _server }, new[] { _server, other } }) // (each is asked once, and has it)
            {
                Use(order);
                await Probe(order);
                HalfAMinuteLater();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
                ElectrumServerPool.ReportFailure(order[0].Settings, "for a moment");
                HalfAMinuteLater();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
                (order[0].Settings.CooldownUntilUtc, order[0].Settings.FailCount) = (DateTime.MinValue, 0);
            }
            HalfAMinuteLater();
            Use(_server, other); // (the first is asked first, however long either took until now)
            _server.AfterAnswer = method =>
            {
                if (method != "blockchain.scripthash.get_balance") return;
                _server.AfterAnswer = null;
                (_server.Tip, _server.Balance) = (980, 100_000_000);
                _server.Confirm(withdrawal.Txid, 0);
                SaidLastBlock(_server.Settings.Label, 980);
            };
            using var pass = fillsABlock ? ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal) : null;
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            Assert.Null(_server.AfterAnswer);
        }

        /// <summary>
        /// Several servers are put back at the same time, over and over. None is missed in the count, and a look that begins with a count finds noted on its server what
        /// the count has in it.
        /// </summary>
        [Fact]
        public async Task PutBacks_AreAllCounted_AndNotedOnTheServerFirst()
        {
            var (before, said, missed) = (PutBacks, 0L, 0L);
            var until = Environment.TickCount64 + 600;
            var several = Enumerable.Range(0, 4).Select(k => Task.Factory.StartNew(() =>
            {
                while (Environment.TickCount64 < until)
                {
                    SaidLastBlock($"server {k % 2}", 1_000);
                    var count = PutBacks;
                    Interlocked.Add(ref said, 2);
                    if (SaidLastBlock($"server {k % 2}", 980)) continue;
                    if (!PutBackSince($"server {k % 2}", count)) Interlocked.Increment(ref missed);
                }
            }, TaskCreationOptions.LongRunning)).ToArray();
            await Task.WhenAll(several);
            Assert.Equal((said, 0L), (PutBacks - before, missed));

            SaidLastBlock("alone", 1_000);
            SaidLastBlock("alone", 980);
            var stop = false;
            var looks = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
            {
                while (!Volatile.Read(ref stop))
                    if (!PutBackSince("alone", PutBacks - 2)) Interlocked.Increment(ref missed);
            }, TaskCreationOptions.LongRunning)).ToArray();
            for (until = Environment.TickCount64 + 600; Environment.TickCount64 < until;)
            {
                SaidLastBlock("alone", 1_000);
                SaidLastBlock("alone", 980);
            }
            Volatile.Write(ref stop, true);
            await Task.WhenAll(looks);
            Assert.Equal(0L, missed);
        }

        /// <summary>One look serves several transactions. When a withdrawal is found gone in between, the balance it has from before that is asked for again.</summary>
        [Fact]
        public async Task ABalanceOfTheSameLook_FromBeforeTheWithdrawalWasFound_IsAskedForAgain()
        {
            var look = new VaultHistory(Vault.ToString());
            _server.Balance = 100_000_000;
            foreach (var (btc, asked) in new[] { (1M, 1), (1M, 1), (0.9M, 2) })
            {
                if (asked == 2) _server.Balance = 90_000_000;
                look.Of = new Dictionary<string, BalancesFrom> { [_server.Settings.Label] = new(asked == 1 ? DateTime.MinValue : RunningTime.UtcNow, 0) };
                Assert.Equal((btc, asked), ((await look.BalanceAsync(null, null)).ConfirmedBtc, _server.Balances));
            }
        }

        /// <summary>That it was put back is first noticed when it is asked about a later withdrawal: what it had until then does not count either.</summary>
        [Fact]
        public async Task OneThatFellBack_IsNoticedWhenItIsAsked()
        {
            var first = Withdrawal(10, 10);
            Completed(first);
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            var later = Withdrawal(1, 100);
            Completed(later);
            (_server.Tip, _server.Balance) = (980, 99_000_000);
            _server.Confirm(first.Txid, 0);
            for (var i = 0; i < 3; i++)
            {
                DepositBalanceLookup.ClearCache();
                Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            }
            Assert.Equal(new OwnerDepositCheck(OwnerDepositStatus.Checked, 0.89M), await OwnerNeeds(0.89M, _vault));
        }

        /// <summary>It gave its balance while it was put back, and by now it has caught up again: that balance has the coin in it all the same.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABalanceFromWhileItWasPutBack_IsNotTakenWithTheWithdrawal(bool histories)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            await Probe(_server);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            (_server.Tip, _server.Balance) = (980, 100_000_000);
            await Probe(_server);
            DepositBalanceLookup.ClearCache();
            Assert.Equal(1M, (await DepositBalanceLookup.GetConfirmedBalanceAsync(Vault.ToString())).ConfirmedBtc);
            (_server.Tip, _server.Balance) = (1_000, 90_000_000);
            await Probe(_server);
            Assert.Equal(Left, await OwnerNeeds(0.95M, _vault));
        }

        /// <summary>In one of the last blocks a withdrawal can go out of it again: that it was there is taken until the server's height is another, and for ten minutes at most.</summary>
        [Theory]
        [InlineData(true, 1)]
        [InlineData(true, 0)]
        [InlineData(true, -3)]
        [InlineData(false, 1)]
        [InlineData(false, 0)]
        [InlineData(false, -3)]
        public async Task OneThatIsNotDeepThere_IsAskedAboutAgain(bool histories, int blocksLater)
        {
            var withdrawal = Withdrawal(10, 10);
            Completed(withdrawal);
            (_server.Balance, _server.NoHistory) = (90_000_000, !histories);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            using var second = new BitcoinServer(_server, 7, 90_000_000) { NoHistory = !histories }; // (three confirmations there)
            Use(second);
            Assert.Equal(histories ? Left : NotVerified, await OwnerNeeds(0.9M, _vault)); // (without a history it counts from six on)
            second.Balance = 100_000_000;
            second.Confirm(withdrawal.Txid, 0);
            second.Tip += blocksLater;
            if (blocksLater == 0) Later(TimeSpan.FromMinutes(11));
            await Probe(second);
            DepositBalanceLookup.ClearCache();
            Assert.Equal(NotVerified, await OwnerNeeds(0.95M, _vault));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault)); // (the coin is in the vault there, and counts as such)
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
                // With two ready servers both stay eligible. Break ties by rank even when their measured latencies swap.
                // A change of order between checks can cost more reads. Only unwatched vaults use this path, and the launch rules freeze them.
                too.Settings.IsLagging = true;
                ElectrumServerPool.ReportFailure(_server.Settings, "for a moment");
                for (var pass = 0; pass < 2; pass++)
                {
                    Assert.Equal(new[] { behind.Settings, too.Settings }, ElectrumServerPool.GetCandidates());
                    var before = (behind.Asked.Count + too.Asked.Count, behind.Balances + too.Balances);
                    Assert.Empty(await TransactionData.ProcessTxPool());
                    Assert.InRange(behind.Asked.Count + too.Asked.Count - before.Item1, pass == 0 ? 1 : 0, 2); // each is asked once, and the next block takes what they said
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

        // ── How far a check gets ──────────────────────────────────────────────────────────────────────────

        /// <summary>A server that is up and has none of the withdrawals in a block as far as it says: it gives no confirmations, or its index is behind.</summary>
        private BitcoinServer WithNone(IEnumerable<string> txids)
        {
            var server = new BitcoinServer(_server) { NoHistory = true };
            foreach (var txid in txids) server.Confirm(txid, 0);
            return server;
        }

        /// <summary>So much time goes by for what was found in the servers' blocks.</summary>
        private static void Later(TimeSpan by)
        {
            var hidden = BindingFlags.Static | BindingFlags.NonPublic;
            foreach (var blocks in ((System.Collections.IDictionary)typeof(CompletedWithdrawalConfirmation).GetField("_blocksOf", hidden)!.GetValue(null)!).Values)
            {
                var found = (ConcurrentDictionary<uint256, (DateTime AtUtc, int Confirmations, int Height)>)blocks!.GetType().GetField("Withdrawals")!.GetValue(blocks)!;
                foreach (var (withdrawal, was) in found) found[withdrawal] = was with { AtUtc = was.AtUtc - by };
            }
        }

        private static void HalfAMinuteLater() =>
            ((System.Collections.IDictionary)typeof(DepositBalanceLookup).GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!).Clear();

        /// <summary>
        /// The fastest server has none of the vault's withdrawals, and a check may not ask about all of them at once. What was heard is kept, also that one is not there: each check
        /// gets further than the last, and an owner who has the coins has an answer after a few.
        /// </summary>
        [Theory]
        [InlineData(62, true)]
        [InlineData(20, true)]
        [InlineData(10, false)]
        public async Task AServerWithoutThem_KeepsNoOwnerWaiting(int count, bool fillsABlock)
        {
            if (!fillsABlock) LookupAllowance.MostOfACheck = 10 * LookupAllowance.LeastOfARequest;
            var withdrawals = Enumerable.Range(0, count).Select(_ => Withdrawal(1, 100)).ToList();
            withdrawals.ForEach(w => Completed(w));
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            using var none = WithNone(withdrawals.Select(w => w.Txid));
            for (var looks = 1; ; looks++)
            {
                Use(none, _server);
                HalfAMinuteLater();
                using var pass = fillsABlock ? ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal) : null;
                if (await OwnerNeeds(0.9M, _vault) == Left) break;
                Assert.True(looks < 30, $"asked {none.Asked.Count} and {_server.Asked.Count}, {_server.Places}");
            }
        }

        /// <summary>
        /// The one server that is left has none of them, for as long as the others are away. What it said holds until it has another block, so also a check that takes some
        /// minutes to get through comes to its end, and does not begin anew each minute. The owner has what there is in any case.
        /// </summary>
        [Fact]
        public async Task TheOnlyOneLeft_IsAskedOnceForEachOfItsBlocks()
        {
            var withdrawals = Enumerable.Range(0, 150).Select(_ => Withdrawal(1, 100)).ToList();
            withdrawals.ForEach(w => Completed(w));
            _server.Balance = 300_000_000;
            for (var i = 0; i < 5 && (await Check()).NotCounted == null; i++) { }
            using var none = WithNone(withdrawals.Select(w => w.Txid));
            Use(none);
            await Probe(none);
            for (var looks = 1; ; looks++)
            {
                HalfAMinuteLater();
                Later(TimeSpan.FromMinutes(2));
                using var pass = ElectrumCheckScope.Enter(ElectrumCheckMode.BlockProposal);
                if (await OwnerNeeds(1.5M, _vault) == new OwnerDepositCheck(OwnerDepositStatus.Checked, 1.5M)) break;
                Assert.True(looks < 5, $"asked {none.Asked.Count}");
            }
            Assert.Equal(150, none.Asked.Count);
            none.Tip--;                                            // (what is in no block of its is in none of fewer)
            await Probe(none);
            _ = await OwnerNeeds(1.5M, _vault);
            Assert.Equal(150, none.Asked.Count);
            none.Tip += 2;
            await Probe(none);
            _ = await OwnerNeeds(1.5M, _vault);
            Assert.Equal(300, none.Asked.Count);
        }

        /// <summary>No server that answers has all of the withdrawals. The balance is of the one that has the most, whichever is the fastest: with it the least is unknown.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhenNoneHasThemAll_ItIsTheOneWithTheMost(bool theFirstIsMissing)
        {
            var withdrawals = Enumerable.Range(0, 20).Select(_ => Withdrawal(1, 100)).ToList();
            withdrawals.ForEach(w => Completed(w));
            _server.Balance = 90_000_000;
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            using var none = WithNone(withdrawals.Select(w => w.Txid));
            using var most = new BitcoinServer(_server) { NoHistory = true, Balance = 91_000_000 };
            most.Confirm(withdrawals[theFirstIsMissing ? 0 : 19].Txid, 0);
            Use(none, most);
            DepositBalanceLookup.ClearCache();
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            Assert.InRange(none.Asked.Count, 1, 2); // (it is left as soon as another can have more)
        }

        /// <summary>
        /// A transaction that waits for a block, with servers that take their time. The fastest has none of the withdrawals, and says so after 150 ms or 1.3 seconds, which is
        /// more than a vault may take of a block. The transaction is in one of the next blocks all the same.
        /// </summary>
        [Theory]
        [InlineData(9, 150)]
        [InlineData(1, 1_300)]
        public async Task ASlowServerWithoutThem_KeepsNobodyOutOfABlock(int count, int delayMs)
        {
            await InAPool(async () =>
            {
                var withdrawals = Enumerable.Range(0, count).Select(_ => Withdrawal(1, 100)).ToArray();
                _server.Balance = 90_000_000;
                var (uid, tx) = Pending(1, 0.9M, address: Vault, withdrawn: withdrawals);
                Assert.Equal(Left, await OwnerNeeds(0.9M, uid));
                using var none = WithNone(withdrawals.Select(w => w.Txid));
                none.AfterAnswer = method => { if (method == "blockchain.transaction.get") System.Threading.Thread.Sleep(delayMs); };
                using var good = new BitcoinServer(_server) { NoHistory = true, DelayMs = 250 };
                DepositBalanceLookup.ClearCache();
                for (var blocks = 1; ; blocks++)
                {
                    Use(none, good);
                    HalfAMinuteLater();
                    if ((await TransactionData.ProcessTxPool()).Any(t => t.Hash == tx.Hash)) break;
                    Assert.True(blocks < 10, $"in none; asked {none.Asked.Count} and {good.Asked.Count}, {good.Places}");
                }
            });
        }

        /// <summary>
        /// Both have all the withdrawals, and the one that was the faster gets slow while it is asked about them. The next block goes on with the other, and not at the slow one's
        /// pace with one withdrawal a block.
        /// </summary>
        [Fact]
        public async Task OneThatGetsSlow_IsLeftForTheOther()
        {
            await InAPool(async () =>
            {
                var withdrawals = Enumerable.Range(0, 12).Select(_ => Withdrawal(1, 100)).ToArray();
                _server.Balance = 90_000_000;
                var (uid, tx) = Pending(1, 0.9M, address: Vault, withdrawn: withdrawals);
                Assert.Equal(Left, await OwnerNeeds(0.9M, uid));
                using var slow = new BitcoinServer(_server) { NoHistory = true, DelayMs = 700 };
                using var good = new BitcoinServer(_server) { NoHistory = true, DelayMs = 50 };
                Use(slow, good);
                await DepositBalanceLookup.GetHistoryAsync(Vault.ToString(), bypassCache: true); // (both have refused it)
                Use(slow, good);
                (slow.Settings.LastLatencyMs, good.Settings.LastLatencyMs) = (40, 70);           // from here on as it is measured
                for (var blocks = 1; ; blocks++)
                {
                    HalfAMinuteLater();
                    if ((await TransactionData.ProcessTxPool()).Any(t => t.Hash == tx.Hash)) break;
                    Assert.True(blocks < 6, $"in none; asked {slow.Asked.Count} and {good.Asked.Count}");
                }
            });
        }

        /// <summary>The one that is in step is away, and the one behind it has all the withdrawals. What was found in its blocks before still holds, so it answers at once.</summary>
        [Fact]
        public async Task TheOneBehind_ThatHasThemAll_IsNotAskedAgain()
        {
            for (var i = 0; i < 40; i++) Completed(Withdrawal(1, 100));
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            using var behind = new BitcoinServer(_server, 10, 90_000_000) { NoHistory = true };
            Use(_server, behind);
            await Probe(_server, behind);
            Assert.True(behind.Settings.IsLagging);
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            FoundTtl = TimeSpan.Zero;
            ElectrumServerPool.ReportFailure(_server.Settings, "for a while");
            for (var i = 0; i < 2; i++)
            {
                HalfAMinuteLater();
                Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
                Assert.Equal((40, 40), (behind.Asked.Count, behind.Places));
            }
        }

        /// <summary>Sends of more than is left are refused, or wait, for a few questions each and not some for each of the vault's withdrawals.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASendOfMoreThanIsLeft_CostsAFewQuestions(bool isBehind)
        {
            var withdrawals = Enumerable.Range(0, 20).Select(_ => Withdrawal(1, 100)).ToList();
            withdrawals.ForEach(w => Completed(w));
            (_server.Balance, _server.NoHistory) = (90_000_000, true);
            using var second = isBehind ? new BitcoinServer(_server, 10, 90_000_000) { NoHistory = true } : WithNone(withdrawals.Select(w => w.Txid));
            await Probe(_server);
            for (var i = 0; i < 4; i++)
            {
                Use(_server, second);
                var before = Questions();
                var check = await OwnerNeeds(0.95M, _vault);
                Assert.True(check == Left || check == NotVerified, $"{check}");
                if (i > 0) Assert.InRange(Questions() - before, 0, 4);
            }

            int Questions() => new[] { _server, second }.Sum(s => s.Asked.Count + s.Places + s.Balances + s.Histories);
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
