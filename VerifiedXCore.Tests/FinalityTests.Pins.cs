using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From FinalityEnforceHeight each release's checkpoint pins name blocks of this network's chain (weak subjectivity):
    /// block validation refuses a block at a pinned height with another hash, and block application stops a rebuild whose
    /// stored chain parts from a pin.
    /// </summary>
    public partial class FinalityTests
    {
        [Fact]
        public void ABlockAtAPinnedHeight_IsThisNetworksOnlyWithThePinnedHash()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.CheckpointPins);
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Globals.CheckpointPins = new List<CheckpointPin> { new(610, Hex(610)) };
                Assert.Null(Finality.CheckpointPinRefusal(610, Hex(610)));
                Assert.Null(Finality.CheckpointPinRefusal(611, Hex(9_611)));
                Assert.Contains("not this network's", Finality.CheckpointPinRefusal(610, Hex(9_610)));
                Globals.FinalityEnforceHeight = 700;
                Assert.Null(Finality.CheckpointPinRefusal(610, Hex(9_610))); // below the enforce height, as before
            }
            finally { (Globals.FinalityEnforceHeight, Globals.CheckpointPins) = prior; }
        }

        [Fact]
        public async Task ARebuildOfAStoredChainWithoutThePinnedBlock_Stops()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.CheckpointPins);
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Globals.CheckpointPins = new List<CheckpointPin> { new(605, Hex(9_605)) };
                await ApplyThrough(604);
                var pinned = new Block { Height = 605, Hash = Hex(605), PrevHash = Hex(604), StateRoot = "root605", Timestamp = 1_800_000_605L, Transactions = new List<Transaction>() };
                BlockchainData.GetBlocks().InsertSafe(pinned);
                Assert.False(await StateData.UpdateTreis(pinned));
            }
            finally { (Globals.FinalityEnforceHeight, Globals.CheckpointPins) = prior; }
        }

        /// <summary>A stored chain that ends at a pinned height with another block stops at that block itself.</summary>
        [Fact]
        public async Task ARebuildEndingAtAPinnedHeightWithAnotherBlock_Stops()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.CheckpointPins);
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Globals.CheckpointPins = new List<CheckpointPin> { new(606, Hex(9_606)) };
                await ApplyThrough(605);
                var last = new Block { Height = 606, Hash = Hex(606), PrevHash = Hex(605), StateRoot = "root606", Timestamp = 1_800_000_606L, Transactions = new List<Transaction>() };
                BlockchainData.GetBlocks().InsertSafe(last);
                Assert.False(await StateData.UpdateTreis(last));
            }
            finally { (Globals.FinalityEnforceHeight, Globals.CheckpointPins) = prior; }
        }

        /// <summary>A release that adds a pin below a node's tip stops a node whose stored chain parts from it at its next block.</summary>
        [Fact]
        public async Task APinAddedBelowTheTip_StopsAChainThatPartsFromIt()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.CheckpointPins);
            try
            {
                Globals.FinalityEnforceHeight = 600;
                await ApplyThrough(620);
                Globals.CheckpointPins = new List<CheckpointPin> { new(605, Hex(9_605)) };
                var next = new Block { Height = 621, Hash = Hex(621), PrevHash = Hex(620), StateRoot = "root621", Timestamp = 1_800_000_621L, Transactions = new List<Transaction>() };
                Assert.Contains("block 605 is pinned", Finality.PinnedChainRefusal(next));
                BlockchainData.GetBlocks().InsertSafe(next);
                Assert.False(await StateData.UpdateTreis(next));

                Globals.CheckpointPins = new List<CheckpointPin> { new(605, Hex(605)) };
                Assert.Null(Finality.PinnedChainRefusal(next));
            }
            finally { (Globals.FinalityEnforceHeight, Globals.CheckpointPins) = prior; }
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void CheckpointPins_AreEmptyOnEveryNetwork_AndBlockValidationAsksThem()
        {
            Assert.Empty(Globals.CheckpointPinsMainnet);
            Assert.Empty(Globals.CheckpointPinsTestnet);
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "Services", "BlockValidatorService.cs"))) dir = dir.Parent;
            Assert.NotNull(dir);
            var source = File.ReadAllText(Path.Combine(dir!.FullName, "VerifiedXCore", "Services", "BlockValidatorService.cs"));
            Assert.Contains("Finality.PinnedChainRefusal(block)", source);
        }
    }
}
