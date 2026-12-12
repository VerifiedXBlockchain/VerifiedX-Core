using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A report has no sender and pays no fee, and anyone can wrap a public one (mined, pending, or still short of its
    /// quorum) in new transactions. A copy costs a node its signature checks once at most: a copy of a mined quiet report
    /// is refused from state before any is checked, a copy with too few signers is refused before any is checked, and a
    /// signature already found valid is not checked again, also while another copy is being checked.
    /// </summary>
    public partial class BtcAttest03_ReportConsensusTests
    {
        private static VfxTx Rewrapped(string data, long secondsAgo) =>
            BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_REPORT, data, TimeUtil.GetTime() - secondsAgo);

        [Fact]
        public async Task CopiesOfAMinedQuietReport_AreRefusedBeforeAnySignatureIsChecked_AndTheNextQuietDayIsStillReported()
        {
            await Start();
            await CreateVault(H1 + 1);
            var height = H1 + 2;
            var q1 = Checkpoint + BtcAttestRules.QuietBlocks;
            _btc.MineEmpty(BtcAttestRules.QuietBlocks + BtcAttestRules.Depth);
            BtcReport Quiet() => BtcBlockScanner.BuildQuiet(_btc.HeaderHexes(First, q1 + BtcAttestRules.Depth), 0, _btc.Header(q1).Hash);
            var mined = Signed(Quiet());
            await Accepted(mined, height);
            await Apply(height++, mined);
            Assert.Equal(q1, Meta.EventsThroughHeight);

            // Wrapped anew, with the signatures it was mined with or with another set of its signers'.
            var copies = Enumerable.Range(1, 5).Select(i => Rewrapped(mined.Data, i)).Append(Signed(Quiet(), Signers.Skip(1))).ToList();
            foreach (var copy in copies)
            {
                var ((ok, why), checks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(copy));
                Assert.False(ok);
                Assert.Contains("names the hash of the last block of its range", why);
                Assert.Equal(0, checks);
                var ((inBlock, _), blockChecks) = await CountingChecks(() => Verify(copy, height));
                Assert.False(inBlock);
                Assert.Equal(0, blockChecks);
            }

            // The next quiet day is reported as before, its signatures checked.
            var q2 = q1 + BtcAttestRules.QuietBlocks;
            _btc.MineEmpty(BtcAttestRules.QuietBlocks);
            var next = Signed(BtcBlockScanner.BuildQuiet(_btc.HeaderHexes(Meta.TipHeight + 1, q2 + BtcAttestRules.Depth), 0, _btc.Header(q2).Hash));
            var ((nextOk, nextWhy), nextChecks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(next));
            Assert.True(nextOk, nextWhy);
            Assert.Equal(3, nextChecks);
            await Apply(height, next);
            Assert.Equal(q2, Meta.EventsThroughHeight);
        }

        [Fact]
        public async Task CopiesOfAMinedBackfillReport_CostNoSignatureCheck()
        {
            await Start();
            var a = await CreateVault(H1 + 1);
            var bAddress = NewTaprootAddress();
            var at = _btc.Mine(Pay(a.Script, 10_000), Pay(ScriptOf(bAddress), 11_000));
            _btc.MineEmpty(3);
            var height = H1 + 2;
            await Apply(height++, Signed(Forward(at)));
            var b = await CreateVault(height++, bAddress);
            Assert.True(BtcAttestStore.ScriptRowForVault(b.Uid)!.WatchFromBitcoinHeight <= at);
            var backfill = Signed(Assert.Single(BtcBlockScanner.BuildBackfill(_btc.Block(at), at, b.Uid, 0)));
            await Accepted(backfill, height);
            await Apply(height++, backfill);
            Assert.Equal(11_000, BtcAttestStore.Total(b.Uid).HeldSats);

            for (var i = 1; i <= 5; i++)
            {
                var copy = Rewrapped(backfill.Data, i);
                var ((ok, why), checks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(copy));
                Assert.False(ok);
                Assert.Contains("touches no vault coin", why);
                Assert.Equal(0, checks);
            }
        }

        [Fact]
        public async Task CopiesOfAReportShortOfItsQuorum_OrMadeUpToIt_CostAtMostTheMadeUpSignature_AndTheFullReportIsStillAdmitted()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Pay(vault.Script, 50_000));
            _btc.MineEmpty(3);
            var report = Forward(at);
            var real = Signers.Take(2).Select(v => Sign(v, report)).ToList();
            // The third signer's real key over something else: a full check, and not valid.
            var madeUp = new BtcReportSignature { ValidatorAddress = Signers[2].Address, Signature = SignatureService.CreateSignature("something else", Signers[2].Key, Signers[2].Pub) };
            string Carrying(IEnumerable<BtcReportSignature> signatures)
            {
                var r = Forward(at);
                r.Signatures = signatures.ToList();
                return r.ToCanonicalJson();
            }

            // Two of the three it needs: refused before either is checked, however often it is sent.
            for (var i = 1; i <= 3; i++)
            {
                var ((ok, why), checks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(Rewrapped(Carrying(real), i)));
                Assert.False(ok);
                Assert.Contains("3 of 4 are required", why);
                Assert.Equal(0, checks);
            }

            // Made up to the quorum: the first copy checks what it carries up to the made-up signature, every later one
            // only the made-up signature.
            var madeUpData = Carrying(real.Append(madeUp));
            var ((firstOk, firstWhy), firstChecks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(Rewrapped(madeUpData, 1)));
            Assert.False(firstOk);
            Assert.Contains($"the signature of {Signers[2].Address} is not valid", firstWhy);
            Assert.InRange(firstChecks, 1, 3);
            for (var i = 2; i <= 5; i++)
            {
                var ((ok, why), checks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(Rewrapped(madeUpData, i)));
                Assert.False(ok);
                Assert.Contains("is not valid", why);
                Assert.Equal(1, checks);
            }

            // The report with the third signer's real signature is admitted, checking only what was not found valid before.
            var full = Rewrapped(Carrying(real.Append(Sign(Signers[2], report))), 0);
            var ((fullOk, fullWhy), fullChecks) = await CountingChecks(() => TransactionValidatorService.VerifyTX(full));
            Assert.True(fullOk, fullWhy);
            Assert.Equal(3 - (firstChecks - 1), fullChecks);
            await Accepted(full, H1 + 2);
        }

        [Fact]
        public async Task CopiesOfANewReportCheckedTogether_CheckEachSignatureOnce()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            var at = _btc.Mine(Pay(vault.Script, 50_000));
            _btc.MineEmpty(3);
            var data = Signed(Forward(at)).Data;
            var copies = Enumerable.Range(0, 8).Select(i => Rewrapped(data, i)).ToList();

            // Each check is slowed so that every copy arrives while the first is still being checked.
            var (results, checks) = await CountingChecks(
                () => Task.WhenAll(copies.Select(c => Task.Run(() => TransactionValidatorService.VerifyTX(c)))), slowBy: 50);

            Assert.All(results, r => Assert.True(r.Item1, r.Item2));
            Assert.Equal(3, checks);
        }
    }
}
