using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A leader left a holder that withheld its share out for one transaction, for an hour, and one run names a few such holders:
    /// with many withdrawals open it had forgotten the names by the time it came back to each. What a holder did is now
    /// remembered for every key it holds a share of (<see cref="HoldersLeftOut"/>).
    /// </summary>
    public partial class BtcAttest10_PinnedSigningTests
    {
        /// <summary>This node as the key holder <paramref name="me"/>, at the network's height, every holder reachable.</summary>
        private async Task AsLeader(string me, IReadOnlyCollection<V> holders, Func<Task> body)
        {
            var (priorValidator, priorSynced) = (Globals.ValidatorAddress, Globals.IsChainSynced);
            (Globals.ValidatorAddress, Globals.IsChainSynced) = (me, true);
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            foreach (var s in holders)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            try { await body(); }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced) = (priorValidator, priorSynced);
                HoldersLeftOut.Clock = () => DateTime.UtcNow;
                foreach (var s in holders) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }

        /// <summary>One pass of the leader's loop at a height where every open withdrawal's turn has come to it.</summary>
        private static Task<List<string>> Pass(string me)
        {
            BtcWithdrawalSigner.ForgetAttempts();
            return BtcWithdrawalSigner.TickAsync(me, Tip + 1_000);
        }

        private static FrostCeremonyOutcome Withheld(params string[] by)
        {
            var outcome = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2SharesWithheld, "s", "withheld");
            outcome.Withholders = by.ToList();
            return outcome;
        }

        private static FrostCeremonyOutcome GaveABadShare(params string[] by)
        {
            var outcome = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2InvalidShares, "s", "does not verify");
            outcome.InvalidShareHolders = by.ToList();
            return outcome;
        }

        /// <summary>
        /// Six of sixteen holders withhold their shares, one a session, which is more than one run names, and eight withdrawals are
        /// open on two vaults the sixteen hold. The run that meets them first ends with four of them named; the next names the
        /// other two and signs; every run after that signs at its first session. Before, each run began with all sixteen again and
        /// none of the eight was signed. The same holds for holders whose shares do not verify.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HoldersThatWithholdTheirShares_AreLeftOutOfEveryOpenWithdrawal_OnEveryVaultTheyHold(bool badShares)
        {
            await Start();
            var holders = Signers.Concat(Enumerable.Range(0, 12).Select(_ => NewKey())).ToList();
            var vaults = new[] { await CreateVault(Tip + 1, keyHolders: holders), await CreateVault(Tip + 1, keyHolders: holders) };
            await Report(_btc.Mine(vaults.SelectMany(v => Enumerable.Range(0, 4).Select(i => Pay(v.Script, 150_000 + i))).ToArray()));
            foreach (var vault in vaults)
                for (var i = 0; i < 4; i++) await Request(vault.Uid, 0.001M);
            Assert.Equal(8, BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Pinned).Count());

            var me = holders[0].Address;
            var withhold = holders.Skip(1).Take(6).Select(h => h.Address).ToList();
            var sessions = new List<(string Sighash, bool Signed)>();
            var signed = new List<string>();
            var signature = Convert.ToHexString(new Key().SignTaprootKeySpend(uint256.One, TaprootSigHash.Default).ToBytes()).ToLowerInvariant();
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) =>
            {
                var one = withhold.FirstOrDefault(w => asked.Any(v => v.ValidatorAddress == w));
                sessions.Add((sighash, one == null));
                return Task.FromResult(one != null ? badShares ? GaveABadShare(one) : Withheld(one)
                    : FrostCeremonyOutcome.Ok(new FrostSigningResult { SchnorrSignature = signature, MessageHash = sighash, SignatureValid = true }, "s", input));
            };
            BitcoinTransactionService.BroadcastHexForTests = hex =>
            {
                signed.Add(NBitcoin.Transaction.Parse(hex, Network.Main).GetHash().ToString());
                return Task.FromResult<(string?, string?)>((signed.Last(), null));
            };
            try
            {
                await AsLeader(me, holders, async () =>
                {
                    Assert.Equal(8, (await Pass(me)).Count);
                    Assert.Equal(7, signed.Distinct().Count());
                    Assert.Equal(6, sessions.Count(s => !s.Signed));                                // each of the six cost one session, once
                    Assert.Equal(13, sessions.Count);
                });
            }
            finally { BitcoinTransactionService.CeremonyForTests = null; FrostSignatureStore.Clear(); }
        }

        /// <summary>
        /// One withdrawal alone, and six of sixteen holders that fail its sessions one at a time: 'w' gives no share, 'b' gives one
        /// that does not verify. Whichever they do, the first run names four and the second the other two, and signs.
        /// </summary>
        [Theory]
        [InlineData("wwwwww")]
        [InlineData("bbbbbb")]
        [InlineData("bwbwbw")]
        public async Task OneWithdrawal_IsSignedInTheSecondRun_HoweverSixHoldersFailTheirShare(string does)
        {
            await Start();
            var holders = Signers.Concat(Enumerable.Range(0, 12).Select(_ => NewKey())).ToList();
            var vault = await CreateVault(Tip + 1, keyHolders: holders);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            await Request(vault.Uid, 0.001M);
            var me = holders[0].Address;
            var failing = holders.Skip(1).Take(6).Select((h, i) => (h.Address, Does: does[i])).ToList();
            var sessions = new List<string>();
            var signed = 0;
            var signature = Convert.ToHexString(new Key().SignTaprootKeySpend(uint256.One, TaprootSigHash.Default).ToBytes()).ToLowerInvariant();
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) =>
            {
                var one = failing.FirstOrDefault(f => asked.Any(v => v.ValidatorAddress == f.Address));
                sessions.Add(one.Address ?? "");
                return Task.FromResult(one.Address == null
                    ? FrostCeremonyOutcome.Ok(new FrostSigningResult { SchnorrSignature = signature, MessageHash = sighash, SignatureValid = true }, "s", input)
                    : one.Does == 'b' ? GaveABadShare(one.Address) : Withheld(one.Address));
            };
            BitcoinTransactionService.BroadcastHexForTests = hex =>
            {
                signed++;
                return Task.FromResult<(string?, string?)>((NBitcoin.Transaction.Parse(hex, Network.Main).GetHash().ToString(), null));
            };
            try
            {
                await AsLeader(me, holders, async () =>
                {
                    Assert.Single(await Pass(me));
                    Assert.Equal(failing.Take(4).Select(f => f.Address), sessions);                 // no more sessions than one run opens
                    Assert.Equal(0, signed);
                    Assert.Single(await Pass(me));
                    Assert.Equal(failing.Select(f => f.Address).Append(""), sessions);              // each of the six cost one session, once
                    Assert.Equal(1, signed);
                });
            }
            finally { BitcoinTransactionService.CeremonyForTests = null; FrostSignatureStore.Clear(); }
        }

        /// <summary>
        /// How long: an hour the first time, twice as long each time the holder does it again, at most a day; and when it was asked
        /// again for a day and did not, as if it never had.
        /// </summary>
        [Fact]
        public async Task AHolderNamedAgain_IsLeftOutTwiceAsLong_UntilItWasAskedForADayWithoutFault()
        {
            Assert.Equal(new[] { 1.0, 2, 4, 8, 16, 24, 24 }, Enumerable.Range(1, 7).Select(n => HoldersLeftOut.LeftOutFor(n).TotalHours));
            Assert.Equal(24, HoldersLeftOut.LeftOutFor(int.MaxValue).TotalHours);

            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            await Request(vault.Uid, 0.001M);
            var (me, named) = (Signers[0].Address, Signers[1].Address);
            var withholds = true;
            var asked = false;
            BtcWithdrawalSigner.CeremonyForTests = (signers, _) =>
            {
                asked = signers.Any(v => v.ValidatorAddress == named);
                var outcome = asked && withholds ? Withheld(named) : FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, "s", "not signed here");
                return Task.FromResult((false, "", "", "not signed", (FrostCeremonyOutcome?)outcome));
            };
            await AsLeader(me, Signers, async () =>
            {
                var now = DateTime.UtcNow;
                HoldersLeftOut.Clock = () => now;
                async Task<bool> AskedAfter(double hours)
                {
                    now += TimeSpan.FromHours(hours);
                    Assert.Single(await Pass(me));
                    return asked;
                }
                Assert.True(await AskedAfter(0));              // named: an hour
                Assert.False(await AskedAfter(0.9));
                Assert.True(await AskedAfter(0.2));            // named again: two
                Assert.False(await AskedAfter(1.9));
                Assert.True(await AskedAfter(0.2));            // and again: four
                Assert.False(await AskedAfter(3.9));
                withholds = false;
                Assert.True(await AskedAfter(0.2));            // asked again from here, without fault
                Assert.True(await AskedAfter(23));
                withholds = true;
                Assert.True(await AskedAfter(1));              // a day later it is the first time again
                Assert.False(await AskedAfter(0.9));
                Assert.True(await AskedAfter(0.2));
            });
        }

        private static FrostCeremonyOutcome CannotJustNow(string holder)
        {
            var outcome = Withheld(holder);
            outcome.UnavailableHolders = new List<string> { holder };
            return outcome;
        }

        /// <summary>
        /// A holder that says it cannot give its share just now (its disk did not take the record of it, say): the run goes on without it
        /// and signs, and the next withdrawal's run asks it again and signs with it.
        /// </summary>
        [Fact]
        public async Task AHolderThatCannotGiveItsShareJustNow_IsAskedAgainInTheNextRun()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000), Pay(vault.Script, 150_001)));
            await Request(vault.Uid, 0.001M);
            await Request(vault.Uid, 0.001M);
            var (me, holder) = (Signers[0].Address, Signers[1].Address);
            var asked = new List<bool>();
            var signed = 0;
            var signature = Convert.ToHexString(new Key().SignTaprootKeySpend(uint256.One, TaprootSigHash.Default).ToBytes()).ToLowerInvariant();
            BitcoinTransactionService.CeremonyForTests = (sighash, signers, input) =>
            {
                asked.Add(signers.Any(v => v.ValidatorAddress == holder));
                return Task.FromResult(asked.Count == 1 ? CannotJustNow(holder)
                    : FrostCeremonyOutcome.Ok(new FrostSigningResult { SchnorrSignature = signature, MessageHash = sighash, SignatureValid = true }, "s", input));
            };
            BitcoinTransactionService.BroadcastHexForTests = hex =>
            {
                signed++;
                return Task.FromResult<(string?, string?)>((NBitcoin.Transaction.Parse(hex, Network.Main).GetHash().ToString(), null));
            };
            try
            {
                await AsLeader(me, Signers, async () =>
                {
                    await Pass(me);
                    Assert.Equal(2, signed);
                    Assert.Equal(new[] { true, false, true }, asked);       // the session it could not sign, the same run without it, the next run
                });
            }
            finally { BitcoinTransactionService.CeremonyForTests = null; FrostSignatureStore.Clear(); }
        }

        /// <summary>
        /// Said again within a day, it counts as a share not given, as it does for a holder that failed a session otherwise lately: an hour, then
        /// twice as long. After a day without fault the first time is free again.
        /// </summary>
        [Fact]
        public async Task AHolderThatSaysSoAgainWithinADay_IsLeftOutAsOneThatGaveNoShare()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            await Request(vault.Uid, 0.001M);
            var (me, holder) = (Signers[0].Address, Signers[1].Address);
            Func<FrostCeremonyOutcome>? fails = () => CannotJustNow(holder);
            var asked = false;
            BtcWithdrawalSigner.CeremonyForTests = (signers, _) =>
            {
                asked = signers.Any(v => v.ValidatorAddress == holder);
                var outcome = asked && fails != null ? fails() : FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, "s", "not signed here");
                return Task.FromResult((false, "", "", "not signed", (FrostCeremonyOutcome?)outcome));
            };
            await AsLeader(me, Signers, async () =>
            {
                var now = DateTime.UtcNow;
                HoldersLeftOut.Clock = () => now;
                async Task<bool> AskedAfter(double hours)
                {
                    now += TimeSpan.FromHours(hours);
                    Assert.Single(await Pass(me));
                    return asked;
                }
                Assert.True(await AskedAfter(0));              // the first time: not held against it
                Assert.True(await AskedAfter(0));              // again: an hour
                Assert.False(await AskedAfter(0.9));
                Assert.True(await AskedAfter(0.2));            // and again: two
                Assert.False(await AskedAfter(1.9));
                fails = null;
                Assert.True(await AskedAfter(0.2));
                Assert.True(await AskedAfter(25));             // forgotten
                fails = () => CannotJustNow(holder);
                Assert.True(await AskedAfter(1));
                fails = () => Withheld(holder);
                Assert.True(await AskedAfter(0));              // no share, and no word of why: an hour
                fails = () => CannotJustNow(holder);
                Assert.False(await AskedAfter(0.9));
                Assert.True(await AskedAfter(0.2));            // one named lately is not excused: two
                Assert.False(await AskedAfter(1.9));
            });
        }

        /// <summary>Six of sixteen holders say so one at a time, whenever they are asked: each costs at most two sessions, and the third run signs.</summary>
        [Fact]
        public async Task HoldersThatKeepSayingSo_CostAtMostTwoSessionsEach()
        {
            await Start();
            var holders = Signers.Concat(Enumerable.Range(0, 12).Select(_ => NewKey())).ToList();
            var vault = await CreateVault(Tip + 1, keyHolders: holders);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            await Request(vault.Uid, 0.001M);
            var me = holders[0].Address;
            var failing = holders.Skip(1).Take(6).Select(h => h.Address).ToList();
            var (lost, signed, runs) = (new List<string>(), 0, 0);
            var signature = Convert.ToHexString(new Key().SignTaprootKeySpend(uint256.One, TaprootSigHash.Default).ToBytes()).ToLowerInvariant();
            BitcoinTransactionService.CeremonyForTests = (sighash, asked, input) =>
            {
                var one = failing.FirstOrDefault(f => asked.Any(v => v.ValidatorAddress == f));
                if (one != null) lost.Add(one);
                return Task.FromResult(one != null ? CannotJustNow(one)
                    : FrostCeremonyOutcome.Ok(new FrostSigningResult { SchnorrSignature = signature, MessageHash = sighash, SignatureValid = true }, "s", input));
            };
            BitcoinTransactionService.BroadcastHexForTests = hex =>
            {
                signed++;
                return Task.FromResult<(string?, string?)>((NBitcoin.Transaction.Parse(hex, Network.Main).GetHash().ToString(), null));
            };
            try
            {
                await AsLeader(me, holders, async () =>
                {
                    while (signed == 0 && runs < 10) { runs++; await Pass(me); }
                    Assert.Equal((1, 3), (signed, runs));
                    Assert.All(lost.GroupBy(h => h), h => Assert.InRange(h.Count(), 1, 2));
                });
            }
            finally { BitcoinTransactionService.CeremonyForTests = null; FrostSignatureStore.Clear(); }
        }

        /// <summary>A holder that was only slow is left out of that key's signing, not of another's, and for an hour however often.</summary>
        [Fact]
        public async Task AHolderThatWasSlow_IsLeftOutOfThatKeyAlone_ForAnHour()
        {
            await Start();
            var (first, second) = (await CreateVault(Tip + 1, keyHolders: Signers), await CreateVault(Tip + 1, keyHolders: Signers));
            await Report(_btc.Mine(Pay(first.Script, 150_000), Pay(second.Script, 150_000)));
            await Request(first.Uid, 0.001M);
            await Request(second.Uid, 0.001M);
            var (me, slow) = (Signers[0].Address, Signers[1].Address);
            var asked = new List<bool>();
            BtcWithdrawalSigner.CeremonyForTests = (signers, _) =>
            {
                asked.Add(signers.Any(v => v.ValidatorAddress == slow));
                var outcome = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, "s", "too few");
                if (asked.Count is 1 or 5) outcome.SlowHolders = new List<string> { slow };          // slow on the first vault's key only
                return Task.FromResult((false, "", "", "too few", (FrostCeremonyOutcome?)outcome));
            };
            await AsLeader(me, Signers, async () =>
            {
                var now = DateTime.UtcNow;
                HoldersLeftOut.Clock = () => now;
                foreach (var hours in new[] { 0, 0.5, 0.6, 0.9, 0.2 })
                {
                    now += TimeSpan.FromHours(hours);
                    Assert.Equal(2, (await Pass(me)).Count);
                }
                Assert.Equal(new[] { true, true, false, true, true, true, false, true, true, true }, asked);
            });
        }

        /// <summary>
        /// When the rest would be fewer than the key signs with, it is likely this node's own connection: nobody is held to it. This
        /// node is never left out, whatever a session said of it.
        /// </summary>
        [Fact]
        public async Task NobodyIsNamed_WhenTooManyFailAtOnce_AndThisNodeNever()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            await Request(vault.Uid, 0.001M);
            var addresses = Signers.Select(s => s.Address).ToList();
            var me = addresses[0];
            var named = new Queue<string[]>(new[] { addresses.Skip(1).ToArray(), new[] { me }, Array.Empty<string>() });
            var asked = new List<int>();
            BtcWithdrawalSigner.CeremonyForTests = (signers, _) =>
            {
                asked.Add(signers.Count);
                return Task.FromResult((false, "", "", "withheld", (FrostCeremonyOutcome?)Withheld(named.Dequeue())));
            };
            await AsLeader(me, Signers, async () =>
            {
                for (var i = 0; i < 3; i++) Assert.Single(await Pass(me));
                Assert.Equal(new[] { 4, 4, 4 }, asked);
            });
        }

        /// <summary>
        /// Six holders of a key that signs with four, and so many of them left out that some have to be asked again. Each letter
        /// is what a holder beside this node does: 's' signs; 'f' signs, but gave no share the first time it was asked; 'r' opens no
        /// session, ever; 'w' gave no share the first time and opens no session after; 'l' signs, but was slow in the first run.
        /// One that takes no part does not keep its place: another is asked the next time, and the payout is signed within the
        /// runs given. Before, the same four were asked for an hour.
        /// </summary>
        [Theory]
        [InlineData("ssffr", 4)]
        [InlineData("sswwf", 4)]
        [InlineData("ssfrr", 4)]
        [InlineData("slfww", 4)]
        public async Task WhenHoldersLeftOutAreNeeded_EachHasItsTurn(string does, int withinRuns)
        {
            await Start();
            var holders = Signers.Concat(Enumerable.Range(0, 2).Select(_ => NewKey())).ToList();
            var vault = await CreateVault(Tip + 1, keyHolders: holders);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            await Request(vault.Uid, 0.001M);
            var me = holders[0].Address;
            var part = holders.Skip(1).Select((h, i) => (h.Address, Does: does[i])).ToDictionary(h => h.Address, h => h.Does);
            const int signsWith = 4;
            Assert.Equal(signsWith, BtcVaultKeys.MinSigners(BtcVaultKeys.KeyRow(vault.Uid)!));
            var asks = new List<string>();
            var ends = new List<bool>();
            BtcWithdrawalSigner.CeremonyForTests = (signers, _) =>
            {
                FrostCeremonyOutcome outcome;
                var asked = signers.Select(v => v.ValidatorAddress).Where(part.ContainsKey).ToList();
                asks.Add(string.Concat(holders.Skip(1).Select(h => asked.Contains(h.Address) ? part[h.Address] : '-')));
                var noShare = ends.Count == 0 ? asked.Where(a => part[a] is 'f' or 'w').ToArray() : Array.Empty<string>();
                var silent = asked.Where(a => part[a] == 'r' || (ends.Count > 0 && part[a] == 'w') || (ends.Count == 0 && part[a] == 'l')).ToList();
                if (noShare.Length > 0) outcome = Withheld(noShare);
                else outcome = FrostCeremonyOutcome.Fail(signers.Count - silent.Count < signsWith ? FrostCeremonyFailureCode.StartInsufficientResponses : FrostCeremonyFailureCode.CoordinatorException, "s", "not signed here");
                outcome.SlowHolders = silent;
                ends.Add(noShare.Length == 0 && signers.Count - silent.Count >= signsWith);
                return Task.FromResult((false, "", "", "not signed", (FrostCeremonyOutcome?)outcome));
            };
            await AsLeader(me, holders, async () =>
            {
                while (ends.Count < 8 && !ends.Contains(true)) Assert.Single(await Pass(me));
                Assert.True(ends.Count <= withinRuns && ends.Last(), string.Join(" ", asks));
            });
        }
    }
}
