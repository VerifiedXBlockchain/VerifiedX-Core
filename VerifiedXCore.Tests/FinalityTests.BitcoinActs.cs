using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From FinalityEnforceHeight a VerifiedX record is acted on outside the chain (a withdrawal's, an exit's or a sweep's
    /// Bitcoin payment signed, a lock's mint or a refund attested on Base) only once its block is final: one rule,
    /// Finality.BitcoinActRefusal, which every such act asks.
    /// </summary>
    public partial class FinalityTests
    {
        [Fact]
        public async Task ARecordIsPaidOrAttestedOnlyOnceItsBlockIsFinal()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await FinalThrough610();
                Assert.Null(Finality.BitcoinActRefusal(605));
                Assert.Contains("not final yet", Finality.BitcoinActRefusal(615));

                // A withdrawal deep enough by the old rule is still not signed before its block is final.
                Assert.Contains("not final yet", FrostSigningAuthorization.RequestNotSettled("wrh", 615, 632, (_, _) => true));
                Assert.Null(FrostSigningAuthorization.RequestNotSettled("wrh", 605, 632, (_, _) => true));

                // A lock's mint is not attested before its block is final, however deep: the tip moves on with no new
                // votes, so a lock above the final checkpoint passes the old depth and still waits for finality alone.
                await ApplyThrough(660);
                Assert.Equal(61, Finality.LastFinal()!.Epoch);
                Assert.True(660 - 615 >= BaseBridgeAttestationService.MintAttestationDepth);
                Assert.True(BaseBridgeAttestationService.InsideReorgWindow(new VBTCBridgeLockState { LockBlockHeight = 615 }));
                Assert.False(BaseBridgeAttestationService.InsideReorgWindow(new VBTCBridgeLockState { LockBlockHeight = 605 }));

                Globals.FinalityEnforceHeight = long.MaxValue;
                Assert.Null(Finality.BitcoinActRefusal(615));
                Assert.Null(FrostSigningAuthorization.RequestNotSettled("wrh", 615, 632, (_, _) => true));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        /// <summary>Every act on Bitcoin or Base for a VerifiedX record asks the finality rule: a new one must be added here.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryActOnBitcoinOrBase_AsksTheFinalityRule()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "Bitcoin"))) dir = dir.Parent;
            Assert.NotNull(dir);
            var expected = new (string File, int Calls)[]
            {
                ("VerifiedXCore/Bitcoin/FROST/FrostSigningAuthorization.cs", 2),   // unwatched vaults' withdrawals and exits; the leader's wait
                ("VerifiedXCore/Bitcoin/Attestation/BtcWithdrawals.cs", 1),        // a watched vault's pinned payment (withdrawal, exit, sweep)
                ("VerifiedXCore/Bitcoin/Attestation/BtcWithdrawalSigner.cs", 1),   // the signer's loop over pinned payments
                ("VerifiedXCore/Bitcoin/Services/BaseBridgeAttestationService.cs", 2), // a lock's mint and a refund on Base
            };
            foreach (var (file, calls) in expected)
            {
                var text = File.ReadAllText(Path.Combine(dir!.FullName, file));
                Assert.Equal(calls, text.Split("Finality.BitcoinActRefusal(").Length - 1);
            }
        }
    }
}
