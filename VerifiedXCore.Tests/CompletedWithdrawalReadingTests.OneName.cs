using System;
using System.Collections.Generic;
using System.Linq;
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
        /// The last block and the balance come over one connection, also when the server tells of new blocks in between, and with them the server takes no longer in the pool's order than
        /// for one question. All questions about a withdrawal take one connection too.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatGoesTogether_ComesOverOneConnection(bool tellsOfNewBlocks)
        {
            Completed(Withdrawal(10, 10));
            (_server.Balance, _server.TellsOfNewBlocks, _server.DelayMs) = (90_000_000, tellsOfNewBlocks, 150);
            var balance = await DepositBalanceLookup.GetConfirmedBalanceAsync(Vault.ToString());
            Assert.Equal((0.9M, 1_000, 1), (balance.ConfirmedBtc, balance.Tip, _server.Connections));
            Assert.InRange(_server.Settings.LastLatencyMs!.Value, 140, 290);
            _server.NoHistory = true;
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            var (connections, places) = (_server.Connections, _server.Places);
            for (var i = 0; i < 3; i++) Completed(Withdrawal(1, 10));
            Assert.Equal(Left, await OwnerNeeds(0.9M, _vault));
            // For each of the three its confirmations, its body and its deposit's, and whether it is in a block there; and the balance anew.
            Assert.Equal((3 * 4 + 1, 3), (_server.Connections - connections, _server.Places - places));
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
    }
}
