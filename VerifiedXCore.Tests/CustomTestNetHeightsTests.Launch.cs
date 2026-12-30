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
            // This activation is a property. RuleHeights enumerates fields.
            heights.Add(nameof(Globals.VbtcPrivacyDisableHeight), Globals.VbtcPrivacyDisableHeight);
            return heights;
        }

        [Fact]
        public void MainnetRulesStartInOrderOnceItsGenesisIsChosen()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            Assert.Empty(LateRules(Globals.MainnetGenesisHash, MainnetHeights()));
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
