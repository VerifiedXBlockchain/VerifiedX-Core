using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The block a key made on another branch is watched from is found by the attested headers' times in memory, and is the one their rows
    /// give: through blocks, also past a Bitcoin reorganisation that left fewer blocks.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private async Task Carried(VfxTx tx)
        {
            var (ok, why) = await Verify(tx, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, tx);
        }

        /// <summary>A quiet day whose last blocks a shorter branch of more work then replaces: the headers above it are no longer active.</summary>
        private async Task QuietThenAShorterBranch()
        {
            var meta = BtcAttestStore.GetMeta()!;
            var quiet = meta.EventsThroughHeight + BtcAttestRules.QuietBlocks;
            _btc.MineEmpty((int)(quiet - _btc.Tip));
            for (var i = 0; i < 5; i++) _btc.MineEasy();
            _btc.MineEmpty(BtcAttestRules.Depth);
            await Carried(Signed(BtcBlockScanner.BuildQuiet(_btc.HeaderHexes(meta.TipHeight + 1, _btc.Tip), BtcAttestRules.EpochOf(Tip + 1), _btc.Header(quiet).Hash)));
            var branch = _btc.ForkAfter(quiet);
            branch.MineEmpty(5);
            await Carried(Signed(BtcBlockScanner.BuildHeaderReplacement(quiet, branch.HeaderHexes(quiet + 1, branch.Tip), BtcAttestRules.EpochOf(Tip + 1))));
            Assert.Equal(new[] { true, false, false, false }, Enumerable.Range(0, 4).Select(i => BtcAttestStore.Db.GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers).FindById(branch.Tip + i).Active));
            _btc = branch;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASiblingIsWatchedFromTheBlockTheHeaderRowsGive_AlsoPastAShorterBranch(bool fromTheHeight) => await WithSiblingRules(fromTheHeight, async () =>
        {
            BtcChainRules.OverrideForTests = BtcChainRules.RegtestWithEasyBlocks;
            _btc = new Btc(Checkpoint - 11) { Bits = 0x201fffffu }; // four times the work of an easy block
            _btc.MineEmpty(12);
            Globals.BitcoinCheckpointHeadersMainnet = string.Concat(_btc.HeaderHexes(Checkpoint - 11, Checkpoint));
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            // From the height its ceremony can be older than the due block here: its time lies among the headers attested before.
            var there = fromTheHeight ? Ceremony(vault.Uid, stillHere, 2, stillHere[1].Address, dueOnOtherBranch: 1) : default;
            _btc.Skip((uint)Math.Max(0, VerifiedXCore.Utilities.TimeUtil.GetTime() - 12 * 3600 - _btc.Header(_btc.Tip).Time));
            _btc.MineEasy(); // so long after the last block
            await QuietThenAShorterBranch();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var k0 = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            if (!fromTheHeight) there = Ceremony(vault.Uid, stillHere, 2, stillHere[1].Address);
            await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, stillHere[0].Address).Proof));

            long ByTheRows()
            {
                var (meta, db) = (BtcAttestStore.GetMeta()!, BtcAttestStore.Db);
                var from = Math.Max(meta.CheckpointHeight + 1, meta.EventsThroughHeight - BtcAttestRules.WatchBackBlocks + 1);
                from = Math.Max(meta.CheckpointHeight + 1, Math.Min(from, AttestedHeaderTimesTests.FirstSinceByRows(k0.RekeyDueSinceVfxHeight, db)));
                if (fromTheHeight)
                    from = Math.Max(meta.CheckpointHeight + 1, Math.Min(from, AttestedHeaderTimesTests.FirstTimedByRows(long.Parse(BtcVaultKeys.KeyUidTime(there.KeyUid)) - 4 * 3600, from, k0.WatchFromBitcoinHeight, db)));
                return from;
            }
            var tx = RekeyTx(vault.Uid, there.Proof);
            long Judged()
            {
                Assert.True(BtcRekey.TryParse(tx.Data, out var rekey, out _));
                Assert.Null(BtcVaultKeys.RekeyRefusal(rekey!, tx.Timestamp, Tip + 1, out var key));
                Assert.Equal(k0.ScriptHex, key!.SiblingOfScriptHex);
                return key.WatchFromBitcoinHeight;
            }
            var first = ByTheRows();
            Assert.Equal(first, Judged());
            await QuietThenAShorterBranch();
            Assert.Equal(ByTheRows(), Judged());
            await QuietThenAShorterBranch();
            var later = ByTheRows();
            Assert.Equal(later, Judged());
            // The headers a rule looks for lie past where a new key is watched from: the look-up decides the block.
            Assert.True(later < BtcAttestStore.GetMeta()!.EventsThroughHeight - BtcAttestRules.WatchBackBlocks + 1, $"watched from {first}, then {later}");
            await Mine(tx);
            Assert.Equal(later, BtcAttestStore.ScriptRowsForVault(vault.Uid).Single(k => k.KeyUID == there.KeyUid).WatchFromBitcoinHeight);
            return true;
        });
    }
}
