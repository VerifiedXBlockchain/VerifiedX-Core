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
                if (name != nameof(Globals.SpecialBlockHeight) && name != nameof(Globals.SeatAnchorHeight)
                    && heights[minimum] > height) yield return (minimum, name);

            var pairs = new[]
            {
                (nameof(Globals.SeatAnchorAgeHeight), nameof(Globals.SeatPopulationHeight)),
                (nameof(Globals.RecoverySameAccountHeight), nameof(Globals.CsReportV3RulesHeight)),
                (nameof(Globals.VaultPinBudgetHeight), nameof(Globals.DepthAtCreditHeight)),
                (nameof(Globals.CoinWaitsCountedHeight), nameof(Globals.DepthAtCreditHeight)),
                // Counting waits and doing the withdrawal work in turns must start together.
                (nameof(Globals.CoinWaitsCountedHeight), nameof(Globals.WithdrawalWorkInTurnsHeight)),
                (nameof(Globals.WithdrawalWorkInTurnsHeight), nameof(Globals.CoinWaitsCountedHeight)),
                (nameof(Globals.KeyClassRecordedHeight), nameof(Globals.BitcoinAttestationRecordHeight)),
                (nameof(Globals.KeyClassRecordedHeight), nameof(Globals.DepthAtCreditHeight))
            };
            // BlockHashV2Height and TransactionsAsWrittenHeight are no pair: TheBlockHashAndTheRoot_StartInEitherOrder.
            foreach (var (first, second) in pairs)
                if (heights[first] > heights[second]) yield return (first, second);
        }

        private static Dictionary<string, long> MainnetHeights()
        {
            var heights = RuleHeights().ToDictionary(field => field.Name, field => (long)field.GetValue(null)!);
            // The supply block and the seat anchor are settings, not activations.
            heights.Add(nameof(Globals.SeatAnchorHeight), Globals.SeatAnchorHeight);
            heights.Add(nameof(Globals.SpecialBlockHeight), Globals.SpecialBlockHeight);
            heights.Add(nameof(Globals.V3Height), Globals.V3Height);
            // This activation is a property. RuleHeights enumerates fields.
            heights.Add(nameof(Globals.VbtcPrivacyDisableHeight), Globals.VbtcPrivacyDisableHeight);
            return heights;
        }

        private static IEnumerable<string> InvalidStarts(string genesis, IReadOnlyDictionary<string, long> heights)
        {
            if (string.IsNullOrEmpty(genesis)) yield break;
            // ApplyNetworkHeights gives the bond two blocks before the burn rules can start.
            var bond = heights[nameof(Globals.ValidatorBondHeight)];
            var grandfather = heights[nameof(Globals.ValidatorBondGrandfatherHeight)];
            var anchor = heights[nameof(Globals.SeatAnchorHeight)];
            var seats = heights[nameof(Globals.SeatPopulationHeight)];
            // When the initial validators register after genesis, the first funding check is the block after bonding.
            var staged = grandfather > 0 && grandfather < bond && bond < seats && seats < long.MaxValue;
            var burn = staged || bond is 0 or 1 ? bond + 2 : 1;
            foreach (var (name, height) in heights)
            {
                var invalid = name switch
                {
                    nameof(Globals.SpecialBlockHeight) => height != 0, // off
                    // The first ordinary bond can be funded at bond + 1. The launch anchor stays at or before grandfathering.
                    nameof(Globals.SeatAnchorHeight) => height is 7_841_361 or long.MaxValue or < 0 || height > bond || height > grandfather,
                    nameof(Globals.ValidatorBondGrandfatherHeight) or nameof(Globals.ValidatorBondHeight)
                        or nameof(Globals.SeatPopulationHeight) => !staged && height > 1,
                    nameof(Globals.SlashBurnHeight) or nameof(Globals.ElectionSlashBurnHeight)
                        or nameof(Globals.KeyShareHoldHeight) => height > burn,
                    nameof(Globals.FinalitySlashBurnHeight) => height > (staged ? Math.Max(seats, burn) : burn),
                    // These follow the seats through ApplyNetworkHeights, even when configured for block one.
                    nameof(Globals.SeatRolesHeight) or nameof(Globals.DrawnCommitteeHeight) or nameof(Globals.FinalityVoteHeight)
                        or nameof(Globals.FinalityEnforceHeight) or nameof(Globals.FinalityLeastVotesHeight)
                        or nameof(Globals.TakeoverPayoutBoundHeight) or nameof(Globals.SeatRollCallHeight)
                        or nameof(Globals.FinalityVotersRenewedHeight) or nameof(Globals.EarlyTermEndHeight)
                        or nameof(Globals.SignedReserveWaitHeight) or nameof(Globals.ReserveSettlementHeight) or nameof(Globals.KeyHoldersBySeatHeight)
                        or nameof(Globals.BaseBridgeV6Height) or nameof(Globals.BaseListReferenceRuleHeight)
                        or nameof(Globals.BaseBurnFloorHeight) => height > 1 && (!staged || height != seats),
                    _ => height > 1
                };
                if (invalid) yield return name;
            }
        }

        [Fact]
        public void MainnetRulesStartInOrderOnceItsGenesisIsChosen()
        {
            Globals.IsTestNet = Globals.IsCustomTestNet = false;
            Globals.ApplyNetworkHeights();
            var heights = MainnetHeights();
            var late = InvalidStarts(Globals.MainnetGenesisHash, heights).Select(name => $"{name} = {heights[name]}").ToList();
            Assert.True(late.Count == 0, "Mainnet settings to choose before launch" + Environment.NewLine + string.Join(Environment.NewLine, late));
            Assert.Empty(LateRules(Globals.MainnetGenesisHash, heights));
            Assert.Null(NoFirstSeats(Globals.MainnetGenesisHash, heights));
        }

        /// <summary>
        /// Why a new chain with these heights has no seats until a bond is as old as Globals.SeatAgeBlocks, or null. Its first validators register in
        /// blocks, so the bonds start after the block that decides who they are, and the seats once those bonds were seen funded: in the
        /// block after the bonds start, dated back by the ceremony age (Services.ValidatorBond), where a date of 0 reads as not funded.
        /// </summary>
        private static string? NoFirstSeats(string genesis, IReadOnlyDictionary<string, long> heights)
        {
            if (string.IsNullOrEmpty(genesis)) return null;
            var (first, bond, seats) = (heights[nameof(Globals.ValidatorBondGrandfatherHeight)], heights[nameof(Globals.ValidatorBondHeight)], heights[nameof(Globals.SeatPopulationHeight)]);
            var (anchor, funded) = (heights[nameof(Globals.SeatAnchorHeight)], bond + 1 - Services.ValidatorBond.CeremonyAgeBlocks);
            if (first <= 1 || bond <= first || seats <= bond || seats == long.MaxValue) return "the first validators, their bonds and the seats do not follow one another";
            if (heights[nameof(Globals.SeatAnchorAgeHeight)] > seats) return "the seats start before the anchor counts as age";
            if (anchor >= seats || funded > anchor) return "the anchor is not between the funding of the first bonds and the seats";
            // Until the seats start the chain has no finality votes and no electors: no longer than a sign of life lasts.
            if (seats > Globals.SeatSignOfLifeBlocks) return "the seats start late";
            return funded == 0 ? "the first bonds are dated to block 0" : null;
        }

        [Theory]
        [InlineData(400, 500, 400, 600, 0, true)]
        [InlineData(400, 500, 400, 501, 0, true)]
        [InlineData(0, 0, 0, 0, 0, false)]               // every setting at the start: nobody has registered yet
        [InlineData(1, 1, 1, 1, 0, false)]
        [InlineData(400, 400, 400, 600, 0, false)]
        [InlineData(400, 500, 400, 500, 0, false)]
        [InlineData(400, 500, 600, 600, 0, false)]       // as an anchor left from another chain
        [InlineData(400, 500, 400, 600, 601, false)]
        [InlineData(400, 14_399, 400, 14_500, 0, false)] // dated to block 0
        [InlineData(400, 15_000, 400, 15_100, 0, false)] // dated to block 601, after the anchor
        [InlineData(400, 500, 400, 21_600, 0, true)]
        [InlineData(400, 500, 400, 21_601, 0, false)]
        [InlineData(400, 500, 400, 204_502, 0, false)]
        [InlineData(200_000, 200_100, 190_000, 200_200, 0, false)]
        [InlineData(400, 500, 400, long.MaxValue, 0, false)]
        public void ANewChainNeedsItsFirstValidatorsBeforeTheBondsAndTheSeatsAfterThem(long first, long bond, long anchor, long seats, long rule, bool seated)
        {
            var heights = MainnetHeights();
            (heights[nameof(Globals.ValidatorBondGrandfatherHeight)], heights[nameof(Globals.ValidatorBondHeight)], heights[nameof(Globals.SeatAnchorHeight)]) = (first, bond, anchor);
            (heights[nameof(Globals.SeatPopulationHeight)], heights[nameof(Globals.SeatAnchorAgeHeight)]) = (seats, rule);
            Assert.Equal(seated, NoFirstSeats(new string('a', 64), heights) == null);
            Assert.Null(NoFirstSeats("", heights));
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
            foreach (var (name, value) in ConfiguredMainnetHeights())
                Assert.Equal(value, heights[name]);
        }

        private static Dictionary<string, long> ConfiguredMainnetHeights() => new()
        {
            [nameof(Globals.V4Height)] = Globals.MainnetV4Height,
            [nameof(Globals.V2ValHeight)] = Globals.MainnetV2ValHeight,
            [nameof(Globals.SpecialBlockHeight)] = Globals.MainnetSpecialBlockHeight,
            [nameof(Globals.VbtcPrivacyDisableHeight)] = Globals.MainnetVbtcPrivacyDisableHeight,
            [nameof(Globals.V2WithdrawalExpiryFixHeight)] = Globals.MainnetV2WithdrawalExpiryFixHeight,
            [nameof(Globals.V2WithdrawalOwnerAddBackFixHeight)] = Globals.MainnetV2WithdrawalOwnerAddBackFixHeight,
            [nameof(Globals.VbtcLegacyTransferBypassFixHeight)] = Globals.MainnetVbtcLegacyTransferBypassFixHeight,
            [nameof(Globals.V2TransferMultiHeight)] = Globals.MainnetV2TransferMultiHeight,
            [nameof(Globals.BridgeBurnBindingHeight)] = Globals.MainnetBridgeBurnBindingHeight,
            [nameof(Globals.BridgeIntraBlockGuardHeight)] = Globals.MainnetBridgeIntraBlockGuardHeight,
            [nameof(Globals.WithdrawalEscrowHeight)] = Globals.MainnetWithdrawalEscrowHeight,
        };

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void TheMainnetHeightsAfterApplyingTheLaunchSettingsAreAccepted(long start)
        {
            Globals.IsCustomTestNet = Globals.IsTestNet = false;
            foreach (var field in RuleHeights()) field.SetValue(null, start);
            Globals.V3Height = Globals.VbtcPrivacyDisableHeight = Globals.SeatAnchorHeight = start;
            Globals.SpecialBlockHeight = 0;
            Globals.ApplyNetworkHeights();

            var heights = MainnetHeights();
            // ApplyNetworkHeights reloads these eleven from compile-time constants. Model the release
            // values only for those inputs. Keep every height adjusted by the node, including the burns.
            foreach (var name in ConfiguredMainnetHeights().Keys)
                heights[name] = name == nameof(Globals.SpecialBlockHeight) ? 0 : start;
            var genesis = new string('a', 64);
            Assert.Equal(start + 2, heights[nameof(Globals.SlashBurnHeight)]);
            Assert.Empty(InvalidStarts(genesis, heights));
            Assert.Empty(LateRules(genesis, heights));
        }

        [Fact]
        public void TheFirstSeatsMayFollowTheInitialBondsWithoutDelayingUnrelatedRules()
        {
            Globals.IsCustomTestNet = Globals.IsTestNet = false;
            foreach (var field in RuleHeights()) field.SetValue(null, 1L);
            Globals.V3Height = Globals.VbtcPrivacyDisableHeight = 1;
            Globals.ValidatorBondGrandfatherHeight = 400;
            Globals.ValidatorBondHeight = 500;
            Globals.SeatAnchorHeight = 400;
            Globals.SeatPopulationHeight = 600;
            Globals.ApplyNetworkHeights();
            var heights = MainnetHeights();
            foreach (var name in ConfiguredMainnetHeights().Keys)
                heights[name] = name == nameof(Globals.SpecialBlockHeight) ? 0 : 1;
            var genesis = new string('a', 64);
            Assert.Empty(InvalidStarts(genesis, heights));
            Assert.Empty(LateRules(genesis, heights));
            foreach (var late in new[] { 401L, 500L, 501L, 550L })
            {
                heights[nameof(Globals.SeatAnchorHeight)] = late;
                Assert.Equal(nameof(Globals.SeatAnchorHeight), Assert.Single(InvalidStarts(genesis, heights)));
            }
            heights[nameof(Globals.SeatAnchorHeight)] = 400;
            heights[nameof(Globals.VaultLedgerHeight)] = 600;
            Assert.Equal(nameof(Globals.VaultLedgerHeight), Assert.Single(InvalidStarts(genesis, heights)));
        }

        [Fact]
        public void TheSupplyBlockIsOffAndTheSeatAnchorMustBeChosenForThisChain()
        {
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 0L);
            var genesis = new string('a', 64);
            Assert.Contains(nameof(Globals.SeatAnchorHeight), heights.Keys);
            heights[nameof(Globals.SpecialBlockHeight)] = 1;
            Assert.Equal(nameof(Globals.SpecialBlockHeight), Assert.Single(InvalidStarts(genesis, heights)));
            heights[nameof(Globals.SpecialBlockHeight)] = 0;
            heights[nameof(Globals.SeatAnchorHeight)] = 7_841_361;
            Assert.Equal(nameof(Globals.SeatAnchorHeight), Assert.Single(InvalidStarts(genesis, heights)));
            Assert.Empty(InvalidStarts("", heights));
        }

        [Fact]
        public void ANewGenesisRejectsLateAndUnsetRules()
        {
            var genesis = new string('a', 64);
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 1L);
            heights[nameof(Globals.SpecialBlockHeight)] = 0;
            Assert.Contains(nameof(Globals.VaultLedgerHeight), heights.Keys);
            Assert.Contains(nameof(Globals.V3Height), heights.Keys);
            Assert.Empty(InvalidStarts(genesis, heights));
            foreach (var name in heights.Keys.ToArray())
            {
                var original = heights[name];
                if (name != nameof(Globals.SeatAnchorHeight))
                {
                    heights[name] = name is nameof(Globals.SlashBurnHeight) or nameof(Globals.ElectionSlashBurnHeight)
                        or nameof(Globals.FinalitySlashBurnHeight) or nameof(Globals.KeyShareHoldHeight) ? 4 : 2;
                    Assert.Equal(name, Assert.Single(InvalidStarts(genesis, heights)));
                }
                heights[name] = long.MaxValue;
                Assert.Equal(name, Assert.Single(InvalidStarts(genesis, heights)));
                Assert.Empty(InvalidStarts("", heights));
                heights[name] = original;
            }
            Assert.Empty(InvalidStarts(genesis, heights));
        }

        [Theory]
        [InlineData(nameof(Globals.SeatAnchorAgeHeight), nameof(Globals.SeatPopulationHeight))]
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

        /// <summary>
        /// A new main network needs both the block hash over each field with its length (Globals.BlockHashV2Height) and the root over the
        /// transactions as they are written (Globals.TransactionsAsWrittenHeight) from its start, as every rule, but neither needs the other before
        /// it. The hash covers the root and the number of transactions in both its forms. The older form joins the time and the number, so
        /// a digit can go from one to the other; the number is then more than twice what it was, or less than half of it, and a tree over
        /// so many transactions has another depth and another root. No digit goes from the number to the producer's address or back: no
        /// address starts with one. A chain in each order: TransactionsAsWrittenTests.TheRootAndTheBlockHash_StartInEitherOrder.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 0)]
        public void TheBlockHashAndTheRoot_StartInEitherOrder(long hash, long root)
        {
            var genesis = new string('a', 64);
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 0L);
            (heights[nameof(Globals.BlockHashV2Height)], heights[nameof(Globals.TransactionsAsWrittenHeight)]) = (hash, root);
            Assert.Empty(LateRules(genesis, heights));
            Assert.Empty(InvalidStarts(genesis, heights));
            foreach (var name in new[] { nameof(Globals.BlockHashV2Height), nameof(Globals.TransactionsAsWrittenHeight) })
                Assert.Equal(name, Assert.Single(InvalidStarts(genesis, new Dictionary<string, long>(heights) { [name] = long.MaxValue })));
        }

        [Fact]
        public void CoinWaitsStartWithWithdrawalTurnsAndNoLaterThanDepthAtCredit()
        {
            const string waits = nameof(Globals.CoinWaitsCountedHeight);
            const string turns = nameof(Globals.WithdrawalWorkInTurnsHeight);
            const string depth = nameof(Globals.DepthAtCreditHeight);
            var genesis = new string('a', 64);
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 0L);
            heights[depth] = 1;
            Assert.Empty(LateRules(genesis, heights));
            heights[waits] = 1;
            Assert.Equal((waits, turns), Assert.Single(LateRules(genesis, heights)));
            heights[turns] = 1;
            Assert.Empty(LateRules(genesis, heights));
            heights[waits] = 0;
            Assert.Equal((turns, waits), Assert.Single(LateRules(genesis, heights)));
            heights[waits] = 1;
            heights[depth] = 0;
            Assert.Equal((waits, depth), Assert.Single(LateRules(genesis, heights)));
            Assert.Empty(LateRules("", heights));
        }

        [Fact]
        public void EveryEarlierRuleShowsUpWhenTheWithdrawalMinimumIsLate()
        {
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => 10L);
            const string minimum = nameof(Globals.WithdrawalMinimumHeight);
            heights[minimum]++;
            Assert.Empty(LateRules("", heights));
            var late = LateRules(new string('a', 64), heights).ToHashSet();
            foreach (var name in heights.Keys.Where(name => name != minimum && name != nameof(Globals.SpecialBlockHeight)
                && name != nameof(Globals.SeatAnchorHeight)))
                Assert.Contains((minimum, name), late);
        }
    }
}
