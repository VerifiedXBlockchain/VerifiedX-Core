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
                await ApplyThrough(605);
                var next = new Block { Height = 606, Hash = Hex(606), PrevHash = Hex(605), StateRoot = "root606", Timestamp = 1_800_000_606L, Transactions = new List<Transaction>() };
                BlockchainData.GetBlocks().InsertSafe(next);
                Assert.False(await StateData.UpdateTreis(next));
            }
            finally { (Globals.FinalityEnforceHeight, Globals.CheckpointPins) = prior; }
        }

        [Fact]
        public void CheckpointPins_AreEmptyOnEveryNetwork_AndBlockValidationAsksThem()
        {
            Assert.Empty(Globals.CheckpointPinsMainnet);
            Assert.Empty(Globals.CheckpointPinsTestnet);
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "Services", "BlockValidatorService.cs"))) dir = dir.Parent;
            Assert.NotNull(dir);
            var source = File.ReadAllText(Path.Combine(dir!.FullName, "VerifiedXCore", "Services", "BlockValidatorService.cs"));
            Assert.Contains("Finality.CheckpointPinRefusal(block.Height, block.Hash)", source);
        }
    }
}
