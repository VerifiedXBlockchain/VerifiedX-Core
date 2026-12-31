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

        /// <summary>
        /// Launch values a new chain can start with, for the rules that cannot start with its first block. ValidatorSeatsTests.LaunchValues
        /// runs the node's own functions at these.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, long> LaunchExample = new Dictionary<string, long>
        {
            [nameof(Globals.V4Height)] = 1,
            [nameof(Globals.ValidatorBondGrandfatherHeight)] = 400, // the founders have registered
            [nameof(Globals.SeatAnchorHeight)] = 400,
            [nameof(Globals.ValidatorBondHeight)] = 500,
            [nameof(Globals.SlashableMessageV2Height)] = 500,
            [nameof(Globals.EvidenceRecordHeight)] = 500,
            [nameof(Globals.ReleaseProofHeight)] = 500,
            [nameof(Globals.VrfSeedHeight)] = 501,
            [nameof(Globals.VrfMixHeight)] = 501,
            [nameof(Globals.SeatPopulationHeight)] = 600,
        };

        /// <summary>Mainnet's heights as the node applies them, with every rule at <paramref name="start"/> but those of <see cref="LaunchExample"/>.</summary>
        private static Dictionary<string, long> LaunchHeights(long start = 1)
        {
            Globals.IsCustomTestNet = Globals.IsTestNet = false;
            foreach (var field in RuleHeights()) field.SetValue(null, start);
            Globals.V3Height = Globals.VbtcPrivacyDisableHeight = start;
            Globals.SpecialBlockHeight = 0;
            foreach (var (name, height) in LaunchExample) typeof(Globals).GetField(name)!.SetValue(null, height);
            Globals.ApplyNetworkHeights();

            var heights = MainnetHeights();
            // ApplyNetworkHeights reloads these eleven from compile-time constants. Model the release
            // values only for those inputs. Keep every height adjusted by the node, including the burns.
            foreach (var name in ConfiguredMainnetHeights().Keys)
                heights[name] = name == nameof(Globals.SpecialBlockHeight) ? 0 : LaunchExample.TryGetValue(name, out var chosen) ? chosen : start;
            return heights;
        }

        /// <summary>Every setting of a new chain at once, at the values the launch check accepts, with this block 0 and the anchor of its membership chain. All of Globals is put back at the end.</summary>
        internal sealed class AllLaunchSettings : IDisposable
        {
            private readonly CustomTestNetHeightsTests _prior = new();
            internal Models.CasterMembershipRecord Anchor { get; }

            internal AllLaunchSettings(string genesis)
            {
                try
                {
                    var heights = LaunchHeights();
                    foreach (var (name, height) in heights)
                        if (name == nameof(Globals.VbtcPrivacyDisableHeight)) Globals.VbtcPrivacyDisableHeight = height;
                        else typeof(Globals).GetField(name)!.SetValue(null, height);
                    Globals.ExpectedGenesisHash = genesis;
                    Anchor = Services.CasterMembershipStore.BuildGenesisRecord(Services.CasterMembershipStore.GenesisBoundaryMargin);
                    Globals.MembershipAnchorRecordHash = Anchor.RecordHash;
                    Globals.MembershipAnchorRecordJson = Newtonsoft.Json.JsonConvert.SerializeObject(Anchor);
                    Assert.Equal(heights, MainnetHeights());
                    Assert.Empty(InvalidStarts(genesis, heights));
                    Assert.Empty(LateRules(genesis, heights));
                    Assert.Null(NoFirstSeats(genesis, heights));
                    Assert.Null(NoFirstCommittee(genesis));
                }
                catch
                {
                    _prior.Dispose(); // nobody gets this object to put the settings back with
                    throw;
                }
            }

            public void Dispose() => _prior.Dispose();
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
            // Rules that read blocks before their own start. A node signs no text of the second form at or below its tip at start + the
            // restart floor, so on a chain that starts with it nobody signs the first blocks: it starts after the floor of block 0.
            var signed = heights[nameof(Globals.SlashableMessageV2Height)];
            // Who may produce is read at the seed's anchor, from those registered before it: the anchor lies above the founders' block.
            var seed = heights[nameof(Globals.VrfSeedHeight)];
            var firstSeed = staged && grandfather < long.MaxValue - Globals.VrfAnchorLagBlocks ? grandfather + Globals.VrfAnchorLagBlocks + 1 : long.MaxValue;
            static bool Outside(long height, long from, long to) => height < from || height > to || height == long.MaxValue;
            foreach (var (name, height) in heights)
            {
                var invalid = name switch
                {
                    nameof(Globals.SpecialBlockHeight) => height != 0, // off
                    // The first validator starts without peers only on the block before it (ValidatorService.StartValidating).
                    nameof(Globals.V4Height) => height != 1,
                    nameof(Globals.SlashableMessageV2Height) => Outside(height, Services.SigningRecord.RestartFloorBlocks + 1, bond),
                    nameof(Globals.EvidenceRecordHeight) or nameof(Globals.ReleaseProofHeight) => height > signed || height == long.MaxValue,
                    nameof(Globals.VrfSeedHeight) => Outside(height, firstSeed, seats),
                    // Each block's proof is over its seed, so no block carries one before there are seeds.
                    nameof(Globals.VrfMixHeight) => Outside(height, Math.Max(firstSeed, seed), seats),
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
            Assert.Null(NoFirstCommittee(Globals.MainnetGenesisHash));
        }

        /// <summary>
        /// Why a new chain of this release has no committee from its start, or null. The committee is read from the chain, which begins with
        /// the anchor record: the release pins its hash and ships the record, so that every producer can carry it (Services.MembershipChain).
        /// It names the seeds, as the record they sign together at block 0 does (Services.BootstrapCoordinationService), from that one's height or
        /// one of the next. A node takes the chain's in the place of its own with the first block (Services.CasterMembershipStore.FollowChain), but
        /// what replaces a committee takes effect after it: from a record that begins far ahead none could, and the chain would stop with its term.
        /// Every start of a chain with the same seeds pins a height of its own: records name no chain, so on the same first record
        /// those the committee of an earlier try signed would be this chain's too, for anyone who kept them to hand in.
        /// </summary>
        private static string? NoFirstCommittee(string genesis)
        {
            if (string.IsNullOrEmpty(genesis)) return null;
            if (!Services.MembershipChain.Configured) return "no membership anchor is pinned";
            if (Services.MembershipChain.ShippedAnchor() is not { } anchor) return "the pinned membership anchor is not shipped with the release";
            var first = new Models.Block { Height = Globals.MembershipChainHeight };
            first.MembershipRun = new() { first.Height >= Globals.MembershipRunFormHeight ? Services.MembershipRecordForm.Unsigned(anchor) : anchor };
            if (Services.MembershipChain.RunRefusal(first) is { } refusal) return $"the first block cannot carry the membership anchor: {refusal}";
            var from = anchor.EffectiveFromHeight;
            return from is >= Services.CasterMembershipStore.GenesisBoundaryMargin and <= 2 * Services.CasterMembershipStore.GenesisBoundaryMargin
                && anchor.RecordHash == Services.CasterMembershipStore.BuildGenesisRecord(from).RecordHash ? null : NotTheSeeds;
        }

        [Fact]
        public void ANewChainPinsItsMembershipAnchorAndShipsIt()
        {
            LaunchHeights();
            var (anchor, other) = (Services.CasterMembershipStore.BuildGenesisRecord(32), Services.CasterMembershipStore.BuildGenesisRecord(33));
            Assert.Equal("no membership anchor is pinned", CommitteeOf("", null));
            Assert.Equal("no membership anchor is pinned", CommitteeOf("", anchor));
            Assert.Equal("the pinned membership anchor is not shipped with the release", CommitteeOf(anchor.RecordHash, null));
            Assert.Equal("the pinned membership anchor is not shipped with the release", CommitteeOf(anchor.RecordHash, other));
            Assert.Null(CommitteeOf(anchor.RecordHash, anchor));
        }

        /// <summary>A shipped record that hashes to the pin is not enough: it has to be the seeds' own (no casters named: theirs), from the height they give it or one of the next.</summary>
        [Theory]
        [InlineData(32, null, null)]
        [InlineData(1, null, NotTheSeeds)]
        [InlineData(31, null, NotTheSeeds)]
        [InlineData(33, null, null)] // the next try's
        [InlineData(64, null, null)]
        [InlineData(65, null, NotTheSeeds)]
        [InlineData(7_841_361, null, NotTheSeeds)] // as a record left from another chain
        [InlineData(32, "a,b,c", NotTheSeeds)]
        [InlineData(32, "", "the first block cannot carry the membership anchor: the anchor has no casters")]
        [InlineData(32, "a,b|c", "the first block cannot carry the membership anchor: the anchor's")]
        public void ANewChainStartsFromTheRecordItsSeedsMake(long effective, string? casters, string? why)
        {
            LaunchHeights();
            var anchor = casters == null ? Services.CasterMembershipStore.BuildGenesisRecord(effective)
                : Anchor(effective, casters.Split(',', StringSplitOptions.RemoveEmptyEntries));
            var refused = CommitteeOf(anchor.RecordHash, anchor);
            if (why == null) Assert.Null(refused);
            else Assert.StartsWith(why, refused);
        }

        private const string NotTheSeeds = "the membership anchor is not a first record of this release's seeds, from block 32 to 64";

        private static string? CommitteeOf(string pinned, Models.CasterMembershipRecord? shipped)
        {
            Globals.MembershipAnchorRecordHash = pinned;
            Globals.MembershipAnchorRecordJson = shipped == null ? "" : Newtonsoft.Json.JsonConvert.SerializeObject(shipped);
            Assert.Null(NoFirstCommittee(""));
            return NoFirstCommittee(new string('a', 64));
        }

        internal static Models.CasterMembershipRecord Anchor(long effective, params string[] casters)
        {
            var record = new Models.CasterMembershipRecord
            {
                RecordSeq = 0, EffectiveFromHeight = effective, PrevRecordHash = "GENESIS", ChangeType = "Genesis",
                Casters = casters.Select(address => new Models.CasterInfo { Address = address }).ToList(),
            };
            record.RecordHash = Services.CasterMembershipStore.ComputeRecordHash(record);
            return record;
        }

        /// <summary>
        /// The earliest founders' block. A node registers by itself only after it has waited up to 90 seconds for its address, up to five
        /// minutes for peers and ten new blocks (ValidatorService.SendVBTCV2RegistrationTx), about 50 blocks in all: twice that.
        /// </summary>
        private const long EarliestFoundersBlock = 100;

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
            if (first < EarliestFoundersBlock) return "the first validators have not registered yet";
            if (bond <= first || seats <= bond || seats == long.MaxValue) return "the first validators, their bonds and the seats do not follow one another";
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
        [InlineData(2, 14, 2, 103, 0, false)]            // before a node can have registered by itself
        [InlineData(99, 500, 99, 600, 0, false)]
        [InlineData(100, 500, 100, 600, 0, true)]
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
            var heights = LaunchHeights(start);
            var genesis = new string('a', 64);
            foreach (var (name, height) in LaunchExample) Assert.Equal(height, heights[name]);
            Assert.Equal(502, heights[nameof(Globals.SlashBurnHeight)]);
            Assert.Empty(InvalidStarts(genesis, heights));
            Assert.Empty(LateRules(genesis, heights));
            Assert.Null(NoFirstSeats(genesis, heights));
        }

        /// <summary>
        /// Four rules read blocks before their own start, so a new chain starts none of them at block 0 or 1 but the first, which has to
        /// be exactly 1. ValidatorSeatsTests.LaunchValues shows what the node does at the values refused and accepted here.
        /// </summary>
        [Theory]
        [InlineData(nameof(Globals.V4Height), 1, 1)]
        [InlineData(nameof(Globals.SlashableMessageV2Height), 14, 500)]
        [InlineData(nameof(Globals.VrfSeedHeight), 501, 600)]
        [InlineData(nameof(Globals.VrfMixHeight), 501, 600)]
        public void ARuleThatReadsEarlierBlocksStartsOnlyWhereTheyExist(string name, long first, long last)
        {
            var genesis = new string('a', 64);
            foreach (var height in new[] { 0, 1, first - 1, first, last, last + 1, long.MaxValue })
            {
                var heights = LaunchHeights();
                heights[name] = height;
                // These two follow it, so that only the height under test is off.
                if (name == nameof(Globals.SlashableMessageV2Height)) heights[nameof(Globals.EvidenceRecordHeight)] = heights[nameof(Globals.ReleaseProofHeight)] = Math.Min(height, last);
                if (name == nameof(Globals.VrfSeedHeight)) heights[nameof(Globals.VrfMixHeight)] = last;
                var refused = InvalidStarts(genesis, heights).ToList();
                if (height >= first && height <= last) Assert.True(refused.Count == 0, $"{name} = {height}: {string.Join(", ", refused)}");
                else Assert.Contains(name, refused);
                Assert.Empty(InvalidStarts("", heights));
            }
        }

        [Fact]
        public void NoBlockCarriesAProofBeforeThereAreSeeds()
        {
            var heights = LaunchHeights();
            heights[nameof(Globals.VrfSeedHeight)] = 550;
            heights[nameof(Globals.VrfMixHeight)] = 549;
            Assert.Equal(nameof(Globals.VrfMixHeight), Assert.Single(InvalidStarts(new string('a', 64), heights)));
            heights[nameof(Globals.VrfMixHeight)] = 550;
            Assert.Empty(InvalidStarts(new string('a', 64), heights));
        }

        /// <summary>With every setting at the start the rules that read earlier blocks are named too, not only the stages.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void EveryRuleAtTheStartIsRefused(long start)
        {
            var heights = MainnetHeights().Keys.ToDictionary(name => name, _ => start);
            heights[nameof(Globals.SpecialBlockHeight)] = 0;
            var expected = new List<string> { nameof(Globals.SlashableMessageV2Height), nameof(Globals.VrfSeedHeight), nameof(Globals.VrfMixHeight) };
            if (start == 0) expected.Add(nameof(Globals.V4Height));
            Assert.Equal(expected.OrderBy(name => name), InvalidStarts(new string('a', 64), heights).OrderBy(name => name));
        }

        [Fact]
        public void TheFirstSeatsMayFollowTheInitialBondsWithoutDelayingUnrelatedRules()
        {
            var heights = LaunchHeights();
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
            var heights = LaunchHeights(0);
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
            var heights = LaunchHeights();
            Assert.Contains(nameof(Globals.VaultLedgerHeight), heights.Keys);
            Assert.Contains(nameof(Globals.V3Height), heights.Keys);
            Assert.Empty(InvalidStarts(genesis, heights));
            // The first block at which each of these is too late. Every other rule is late at block 2.
            var tooLate = new Dictionary<string, long>
            {
                [nameof(Globals.ValidatorBondGrandfatherHeight)] = 500, [nameof(Globals.ValidatorBondHeight)] = 600,
                [nameof(Globals.SlashableMessageV2Height)] = 501, [nameof(Globals.EvidenceRecordHeight)] = 501, [nameof(Globals.ReleaseProofHeight)] = 501,
                [nameof(Globals.SlashBurnHeight)] = 503, [nameof(Globals.ElectionSlashBurnHeight)] = 503, [nameof(Globals.KeyShareHoldHeight)] = 503,
                [nameof(Globals.FinalitySlashBurnHeight)] = 601, [nameof(Globals.VrfSeedHeight)] = 601, [nameof(Globals.VrfMixHeight)] = 601,
            };
            // Others are measured by these four, so more than the one that is off is named.
            var measuredBy = new[] { nameof(Globals.ValidatorBondGrandfatherHeight), nameof(Globals.ValidatorBondHeight), nameof(Globals.SeatPopulationHeight), nameof(Globals.VrfSeedHeight) };
            void Refused(string name)
            {
                var refused = InvalidStarts(genesis, heights).ToList();
                if (measuredBy.Contains(name)) Assert.Contains(name, refused);
                else Assert.Equal(name, Assert.Single(refused));
                Assert.Empty(InvalidStarts("", heights));
            }
            foreach (var name in heights.Keys.ToArray())
            {
                var original = heights[name];
                if (name is not nameof(Globals.SeatAnchorHeight) and not nameof(Globals.SeatPopulationHeight))
                {
                    heights[name] = tooLate.TryGetValue(name, out var late) ? late : 2;
                    Refused(name);
                }
                heights[name] = long.MaxValue;
                Refused(name);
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
            var heights = LaunchHeights(0);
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
