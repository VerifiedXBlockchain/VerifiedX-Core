using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class CustomTestNetHeightsTests
    {
        [Fact]
        public void EachNetworkSelectsItsOwnGenesis()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ExpectedGenesisHash = "previous selection";
            Globals.ApplyNetworkHeights();
            Assert.Equal(Globals.MainnetGenesisHash, Globals.ExpectedGenesisHash);

            Globals.ExpectedGenesisHash = "previous selection";
            StartTestnetNode(new Config.Config { TestNet = true });
            Assert.Equal(Globals.TestnetGenesisHash, Globals.ExpectedGenesisHash);

            Globals.IsCustomTestNet = true;
            Globals.ExpectedGenesisHash = "previous selection";
            Globals.ApplyNetworkHeights();
            Assert.Equal(Globals.CustomTestNetGenesisHash, Globals.ExpectedGenesisHash);
        }

        private static IEnumerable<(string First, string Second)> LateRules(
            string mainnetGenesis, IReadOnlyDictionary<string, long> heights)
        {
            // The old chain keeps its historical activations. The release selects the new chain with block zero.
            if (string.IsNullOrEmpty(mainnetGenesis)) yield break;

            const string minimum = nameof(Globals.WithdrawalMinimumHeight);
            foreach (var (name, height) in heights)
                if (heights[minimum] > height) yield return (minimum, name);

            var pairs = new[]
            {
                (nameof(Globals.RecoverySameAccountHeight), nameof(Globals.CsReportV3RulesHeight)),
                (nameof(Globals.VaultPinBudgetHeight), nameof(Globals.DepthAtCreditHeight)),
                (nameof(Globals.KeyClassRecordedHeight), nameof(Globals.BitcoinAttestationRecordHeight)),
                (nameof(Globals.KeyClassRecordedHeight), nameof(Globals.DepthAtCreditHeight))
            };
            foreach (var (first, second) in pairs)
                if (heights[first] > heights[second]) yield return (first, second);
        }

        private static Dictionary<string, long> MainnetHeights()
        {
            var heights = RuleHeights().ToDictionary(field => field.Name, field => (long)field.GetValue(null)!);
            // Restore the two mainnet heights excluded only for the custom network.
            // The other exclusions are named in NotRuleHeights.
            heights.Add(nameof(Globals.SpecialBlockHeight), Globals.SpecialBlockHeight);
            heights.Add(nameof(Globals.V3Height), Globals.V3Height);
            // This activation is a property. RuleHeights enumerates fields.
            heights.Add(nameof(Globals.VbtcPrivacyDisableHeight), Globals.VbtcPrivacyDisableHeight);
            return heights;
        }

        private static IEnumerable<string> LateStarts(string genesis, IReadOnlyDictionary<string, long> heights) =>
            heights.Where(h => !string.IsNullOrEmpty(genesis) && h.Value > 1).Select(h => h.Key);

        [Fact]
        public void MainnetRulesStartInOrderOnceItsGenesisIsChosen()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            var heights = MainnetHeights();
            var late = LateStarts(Globals.MainnetGenesisHash, heights).Select(name => $"{name} = {heights[name]}").ToList();
            Assert.True(late.Count == 0, "Mainnet settings after the first block" + Environment.NewLine + string.Join(Environment.NewLine, late));
            Assert.Empty(LateRules(Globals.MainnetGenesisHash, heights));
        }

        [Fact]
        public void MainnetReadsItsConfiguredValuesAfterAChangeOfNetwork()
        {
            Globals.IsCustomTestNet = false;
            Globals.IsTestNet = true;
            Globals.ApplyNetworkHeights();
            Globals.IsTestNet = false;
            Globals.ApplyNetworkHeights();
            var heights = MainnetHeights();
            Assert.Equal(Globals.MainnetGenesisValidator, Globals.GenesisValidator);
            Assert.Equal(Globals.MainnetV4Height, heights[nameof(Globals.V4Height)]);
            Assert.Equal(Globals.MainnetV2ValHeight, heights[nameof(Globals.V2ValHeight)]);
            Assert.Equal(Globals.MainnetSpecialBlockHeight, heights[nameof(Globals.SpecialBlockHeight)]);
            Assert.Equal(Globals.MainnetVbtcPrivacyDisableHeight, heights[nameof(Globals.VbtcPrivacyDisableHeight)]);
            Assert.Equal(Globals.MainnetV2WithdrawalExpiryFixHeight, heights[nameof(Globals.V2WithdrawalExpiryFixHeight)]);
            Assert.Equal(Globals.MainnetV2WithdrawalOwnerAddBackFixHeight, heights[nameof(Globals.V2WithdrawalOwnerAddBackFixHeight)]);
            Assert.Equal(Globals.MainnetVbtcLegacyTransferBypassFixHeight, heights[nameof(Globals.VbtcLegacyTransferBypassFixHeight)]);
            Assert.Equal(Globals.MainnetV2TransferMultiHeight, heights[nameof(Globals.V2TransferMultiHeight)]);
            Assert.Equal(Globals.MainnetBridgeBurnBindingHeight, heights[nameof(Globals.BridgeBurnBindingHeight)]);
            Assert.Equal(Globals.MainnetBridgeIntraBlockGuardHeight, heights[nameof(Globals.BridgeIntraBlockGuardHeight)]);
            Assert.Equal(Globals.MainnetWithdrawalEscrowHeight, heights[nameof(Globals.WithdrawalEscrowHeight)]);
        }

        [Fact]
        public void ANewGenesisRequiresEveryMainnetRuleAtBlockZeroOrOne()
        {
            var genesis = new string('a', 64);
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 1L);
            Assert.Contains(nameof(Globals.VaultLedgerHeight), heights.Keys);
            Assert.Contains(nameof(Globals.V3Height), heights.Keys);
            Assert.Empty(LateStarts(genesis, heights));
            foreach (var name in heights.Keys.ToArray())
            {
                heights[name] = 2;
                Assert.Equal(name, Assert.Single(LateStarts(genesis, heights)));
                heights[name] = long.MaxValue;
                Assert.Equal(name, Assert.Single(LateStarts(genesis, heights)));
                Assert.Empty(LateStarts("", heights));
                heights[name] = 0;
            }
            Assert.Empty(LateStarts(genesis, heights));
        }

        [Theory]
        [InlineData(nameof(Globals.RecoverySameAccountHeight), nameof(Globals.CsReportV3RulesHeight))]
        [InlineData(nameof(Globals.VaultPinBudgetHeight), nameof(Globals.DepthAtCreditHeight))]
        [InlineData(nameof(Globals.KeyClassRecordedHeight), nameof(Globals.BitcoinAttestationRecordHeight))]
        [InlineData(nameof(Globals.KeyClassRecordedHeight), nameof(Globals.DepthAtCreditHeight))]
        public void APrerequisiteMayStartWithItsRuleButNeverAfterIt(string first, string second)
        {
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 0L);
            heights[nameof(Globals.DepthAtCreditHeight)] = heights[nameof(Globals.BitcoinAttestationRecordHeight)] = 11;
            heights[first] = heights[second] = 10;
            var genesis = new string('a', 64);
            Assert.Empty(LateRules(genesis, heights));
            heights[first]++;
            Assert.Empty(LateRules("", heights));
            Assert.Equal((first, second), Assert.Single(LateRules(genesis, heights)));
        }

        [Fact]
        public void EveryEarlierRuleShowsUpWhenTheWithdrawalMinimumIsLate()
        {
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 10L);
            const string minimum = nameof(Globals.WithdrawalMinimumHeight);
            heights[minimum]++;
            Assert.Empty(LateRules("", heights));
            var late = LateRules(new string('a', 64), heights).ToHashSet();
            foreach (var name in heights.Keys.Where(name => name != minimum))
                Assert.Contains((minimum, name), late);
        }
    }
}
