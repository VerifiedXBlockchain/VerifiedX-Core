using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault made before the text of a read counted (Globals.ContractTextReadCountHeight) may count more than a read may from there on.
    /// A node that kept what the apply of its creation read, and one started since that reads it again, judge what names it alike.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>Forgets what this node keeps of vaults, as a start does.</summary>
        private static void ForgetVaults()
        {
            foreach (var kept in new[] { typeof(VBTCChainView), typeof(VBTCService) }.SelectMany(t => t.GetFields(BindingFlags.NonPublic | BindingFlags.Static))
                         .Where(f => f.FieldType.Name.StartsWith("ConcurrentDictionary") || f.FieldType.Name.StartsWith("TwoGenerationCache")))
                kept.FieldType.GetMethod("Clear")!.Invoke(kept.GetValue(null), null);
        }

        [Fact]
        public async Task AVaultWhoseReadCountsTooMuchFromTheHeight_IsJudgedAlike_ByANodeThatKeptItAndOneThatReadsItAgain()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.ContractTextReadCountHeight, Globals.StoredReadBudgetHeight, Globals.ContractBlockReadBudgetHeight, Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight);
            try
            {
                await S3CVaultAndANewPool();
                Globals.StoredReadBudgetHeight = Globals.ContractBlockReadBudgetHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = 1;
                Globals.ContractTextReadCountHeight = Tip + 2;
                var uid = FrostDkgAttestation.NewContractUid();
                var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress(), isS3C: true, snapshot: Signers.Select(s => s.Address)));
                var wordy = System.Text.RegularExpressions.Regex.Replace(source.Replace("return (ceremonyId)", "return (Long)").Replace("return (imageBase)", "return (Long)"), "let AssetName = .*", "let AssetName = Long");
                Assert.NotEqual(source, wordy);
                var body = NEW29_ContractCodeTests.Body("var Long = \"0123456789\"\r\n" + string.Concat(Enumerable.Repeat("Long = Long + Long\r\n", 18)) + wordy);
                var create = new VfxTx
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
                };
                create.Build();
                using (ContractClock.ForBlock(create.Timestamp, Tip + 1)) Assert.Null(LedgerIntegrityRules.ContractBodyAllowed(create, Tip + 1, inBlock: true));
                using (ContractClock.ForBlock(create.Timestamp, Tip + 2)) Assert.Contains("counts more than", LedgerIntegrityRules.ContractBodyAllowed(create, Tip + 2, inBlock: true));
                await Apply(Tip + 1, create);
                Globals.S3CVaultMoveHeight = Tip + 1;
                Assert.True(VBTCService.IsKnownVault(uid, Tip + 1));

                async Task Judged()
                {
                    var (ok, why) = await Verify(MoveBy(Minter, uid), Tip + 1);
                    Assert.True(ok, why);
                    using var clock = ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1);
                    using var scope = ContractReadScope.Begin(Tip + 1);
                    Assert.Equal(Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), VBTCService.ResolveContractSnapshot(uid).OrderBy(a => a, StringComparer.Ordinal));
                    Assert.Null(scope.Stopped);
                }
                await Judged();
                ForgetVaults();
                await Judged();
                SmartContractMain.DecompileForTests = read => Assert.NotEqual(body, read);                            // and from what it kept of that
                await Judged();
                SmartContractMain.DecompileForTests = null;
                ForgetVaults();
                Assert.NotNull(VBTCChainView.GetVault(uid));                                                             // and to this node itself, which signs for it
                Assert.NotEqual("", FrostDkgGuard.ResolveOnChainGroupPublicKey(uid));
            }
            finally { SmartContractMain.DecompileForTests = null; (Globals.S3CVaultMoveHeight, Globals.ContractTextReadCountHeight, Globals.StoredReadBudgetHeight, Globals.ContractBlockReadBudgetHeight, Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight) = prior; ForgetVaults(); }
        }
    }
}
