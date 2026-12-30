using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARewindThatFreesASweepsInput_DoesNotChargeItTwice(bool noted)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var vault = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var script = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            FixedOnOneCoinEach(vault, 1, false, "payment", sats: 6_400);
            FixedOnOneCoinEach(vault, 1, true, "swept", noted, sats: 6_400);
            var sweep = BtcAttestStore.WithdrawalsOf(vault, VaultWithdrawalState.Pinned).Single(r => r.IsSweep);
            var input = sweep.Pins.Single().Inputs.Single();
            SeedCoins(vault, null, 3, _ => 6_400, tag: "early");
            SeedCoins(vault, script, BtcCanonicalWithdrawal.MaxInputs - 4, _ => 6_400, tag: "named");
            ReplaceTheKey(vault);
            long Check()
            {
                var fees = BtcWithdrawals.ReadSweepFeesAhead(vault, null, Tip, useTotals: false);
                Assert.Equal(fees, BtcWithdrawals.ReadSweepFeesAhead(vault, null, Tip));
                return fees;
            }
            var expected = Check();
            var spent = BtcAttestStore.Coin(input)!;
            spent.Status = VaultCoinStatus.Spent;
            spent.PinnedToRef = null;
            spent.SpentInHeight = 4_001;
            spent.SpentByTxid = new string('a', 64);
            BtcAttestStore.SaveCoin(spent, BtcAttestStore.Coin(input));
            Assert.Equal(expected, Check());

            BtcWithdrawals.OnRewind(4_000, new VerifiedXCore.Models.Transaction { Hash = new string('b', 64) }, Tip);
            Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(input)!.Status);
            Assert.Equal(expected, Check());
            var key = BtcAttestStore.ScriptRow(script)!;
            key.StrandedSinceVfxHeight = Tip;
            BtcAttestStore.SaveScript(key);
            Assert.True(Check() < expected);
            key.StrandedSinceVfxHeight = 0;
            BtcAttestStore.SaveScript(key);
            Assert.Equal(expected, Check());
        }

        [Fact]
        public async Task FreeSweepGroupsAreWalkedOncePerSet_AndPricedAtTheCurrentCeiling()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var vault = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var first = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            ReplaceTheKey(vault);
            var random = new System.Random(1288);
            SeedCoins(vault, first, 3 * BtcCanonicalWithdrawal.MaxInputs + 13,
                i => i % 9 == 0 ? 575 : random.Next(576, 900_000), tag: "random");
            SeedCoins(vault, null, 17, _ => random.Next(576, 50_000), tag: "early");
            var db = BtcAttestStore.Db;
            long Fees(bool totals) => BtcWithdrawals.ReadSweepFeesAhead(vault, db, Tip + 1, useTotals: totals);
            var lower = Fees(false);
            var before = BtcCanonicalWithdrawal.SweepWalksForTests;
            for (var i = 0; i < 20; i++)
            {
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = $"{i:x64}:0", SmartContractUID = "other", ScriptHex = first,
                    Status = VaultCoinStatus.Unspent, ValueSats = 5_000, CreatedInHeight = 1 }, null);
                Assert.Equal(lower, Fees(true));
            }
            Assert.Equal(1, BtcCanonicalWithdrawal.SweepWalksForTests - before);

            using var scope = VaultFigureReads.Open();
            long Check()
            {
                var walked = Fees(false);
                Assert.Equal(walked, BtcWithdrawals.SweepFeesAhead(vault, db, Tip + 1));
                return walked;
            }
            Assert.Equal(lower, Check());
            Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VerifiedXCore.Models.Transaction
            {
                FromAddress = Minter.Address, Hash = new string('7', 64), Height = Tip
            }, vault, "lock", 1m, 100_000_000, "dest", Tip));
            var higher = Fees(false);
            Assert.True(higher > lower);
            before = BtcCanonicalWithdrawal.SweepWalksForTests;
            Assert.Equal(higher, Fees(true));
            Assert.Equal(before, BtcCanonicalWithdrawal.SweepWalksForTests);
            Assert.Equal(higher, Check());
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = $"{999:x64}:0", SmartContractUID = vault, FreeOf = vault,
                Status = VaultCoinStatus.Unspent, ValueSats = 500_000, CreatedInHeight = 1 }, null);
            var after = Fees(false);
            Assert.NotEqual(higher, after);
            before = BtcCanonicalWithdrawal.SweepWalksForTests;
            Assert.Equal(after, Fees(true));
            Assert.Equal(after, Fees(true));
            Assert.Equal(1, BtcCanonicalWithdrawal.SweepWalksForTests - before);
            Assert.Equal(after, Check());

            var coin = BtcAttestStore.Coin($"{999:x64}:0")!;
            var pinned = BtcAttestStore.Coin(coin.Outpoint)!;
            pinned.Status = VaultCoinStatus.Pinned;
            pinned.PinnedToRef = "payment";
            BtcAttestStore.SaveCoinHolders(new[] { (pinned, coin) });
            Assert.Equal(higher, Check());
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
            {
                Ref = "payment", RequestHash = "request", SmartContractUID = vault, State = VaultWithdrawalState.Pinned,
                Requester = Minter.Address, AmountSats = coin.ValueSats, FeeRate = 1, RequestVfxHeight = Tip,
                Pins = new() { new VaultPin { Txid = new string('8', 64), Inputs = new() { coin.Outpoint },
                    FeeRate = 1, FeeSats = 200, DestinationSats = coin.ValueSats - 200, PinnedAtVfxHeight = Tip } }
            });
            Assert.Equal(after, Check());
            var key = BtcAttestStore.ScriptRow(first)!;
            key.StrandedSinceVfxHeight = Tip;
            BtcAttestStore.SaveScript(key);
            Assert.Equal(0, Check());
            key.StrandedSinceVfxHeight = 0;
            BtcAttestStore.SaveScript(key);
            Assert.Equal(after, Check());
        }

        [Fact]
        public async Task FreeSweepCoinsStayUntilTheirKeyChanges_EvenWhenTwoPinsTradePlaces()
        {
            using var heights = new FixedRowHeights();
            await Start();
            var vault = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            var first = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            ReplaceTheKey(vault);
            var second = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
            ReplaceTheKey(vault);
            const int n = BtcCanonicalWithdrawal.MaxInputs + 5;
            SeedCoins(vault, first, n, _ => 5_000, tag: "old");
            SeedCoins(vault, null, 1, _ => 5_000, tag: "early");
            SeedCoins(vault, second, n, _ => 6_000, tag: "later");
            using var counts = CountedAttestStore.Install();
            var db = BtcAttestStore.Db;
            var early = BtcAttestStore.FreeCoinsOf(vault).Single(c => c.ScriptHex == null);
            var named = BtcAttestStore.FreeCoinsOf(vault).First(c => c.ScriptHex == first);
            var other = BtcAttestStore.FreeCoinsOf(vault).First(c => c.ScriptHex == first && c.Outpoint != named.Outpoint);
            long Check(int read)
            {
                var fresh = BtcWithdrawals.ReadSweepFeesAhead(vault, db, Tip + 1, useTotals: false);
                counts.Reset();
                Assert.Equal(fresh, BtcWithdrawals.ReadSweepFeesAhead(vault, db, Tip + 1));
                Assert.Equal(read, counts.Documents(BtcAttestStore.Coins));
                return fresh;
            }
            (VaultCoinRow, VaultCoinRow) Pin(VaultCoinRow coin)
            {
                var next = BtcAttestStore.Coin(coin.Outpoint)!;
                next.Status = VaultCoinStatus.Pinned;
                next.PinnedToRef = "wait";
                return (next, coin);
            }
            var before = Check(2 * n + 1);
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = $"{999:x64}:0", SmartContractUID = "other", ScriptHex = first,
                Status = VaultCoinStatus.Unspent, ValueSats = 5000, CreatedInHeight = 1 }, null);
            // The unrelated coin shares the script, so a cold range also visits it before filtering by vault.
            Assert.Equal(before, Check(0));
            Assert.True(db.BeginTrans());
            try
            {
                BtcAttestStore.SaveCoinHolders(new[] { Pin(early) });
                Assert.NotEqual(before, Check(n + 1));
                Check(n + 1); // A load in this transaction stays private, including after the pin.
            }
            finally { Assert.True(db.Rollback()); }
            Assert.Equal(before, Check(0)); // The original set still belongs to the committed mark.
            BtcAttestStore.SaveCoinHolders(new[] { Pin(named) });
            Check(n + 1);
            BtcAttestStore.SaveCoinHolders(new[] { (named, BtcAttestStore.Coin(named.Outpoint)!), Pin(other) });
            Check(n + 1);
            BtcAttestStore.SaveCoin(other, BtcAttestStore.Coin(other.Outpoint));
            Assert.Equal(before, Check(n + 2));
            BtcAttestStore.RebuildKeyCoins();
            Assert.Equal(before, Check(2 * n + 2));
        }
    }
}
