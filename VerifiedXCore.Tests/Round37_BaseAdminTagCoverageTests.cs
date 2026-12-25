using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Round 37: the vBTCb contract verifies a mint message and its admin messages with the same signers and scheme. Every
    /// admin message begins with a text tag and a mint message begins with its destination, so validators refuse to sign a
    /// mint (and the chain refuses a lock) whose destination begins with one of those tags. This pins that list to the
    /// contract source: every signed message other than the mint begins with a tag, and every tag is refused. A contract
    /// change that adds a message fails here until the list covers it. The guard is for the deployed V3 (kept as
    /// deploy/contracts/legacy/vBTCbV3.sol); V4 signs every message as EIP-712 typed data, so it has no packed message
    /// for a mint to be read as.
    /// </summary>
    public class Round37_BaseAdminTagCoverageTests
    {
        private static string ContractSource(params string[] relative)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(new[] { dir.FullName, "deploy", "contracts" }.Concat(relative).ToArray());
                if (File.Exists(candidate)) return File.ReadAllText(candidate);
            }
            throw new FileNotFoundException($"deploy/contracts/{string.Join("/", relative)} not found above the test directory");
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryAdminMessageTagOfTheContract_IsRefusedAsAMintDestination()
        {
            var source = ContractSource("legacy", "vBTCbV3.sol");
            var tags = Regex.Matches(source, @"abi\.encodePacked\(\s*""([A-Za-z_]+)""").Select(m => m.Groups[1].Value).Distinct().ToList();
            var signedMessages = Regex.Matches(source, @"\.toEthSignedMessageHash\(\)").Count;

            Assert.NotEmpty(tags);
            // One signed message is the mint (it begins with the destination); every other begins with a tag.
            Assert.Equal(tags.Count + 1, signedMessages);

            foreach (var tag in tags)
            {
                var hex = Convert.ToHexString(Encoding.ASCII.GetBytes(tag)).ToLowerInvariant();
                var destination = "0x" + (hex + new string('1', 40)).Substring(0, 40);
                Assert.True(BaseBridgeAttestationService.DestinationStartsWithAdminTag(destination), $"a destination beginning with \"{tag}\" is not refused");
            }
            Assert.False(BaseBridgeAttestationService.DestinationStartsWithAdminTag("0x" + new string('a', 40)));
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheV4Contract_SignsNoPackedMessage()
        {
            // V5, whose messages Core signs until Globals.BaseBridgeV6Height, at the version Core signs them under.
            var v5 = ContractSource("legacy", "vBTCbV5.sol");
            Assert.DoesNotContain("toEthSignedMessageHash", v5);
            Assert.Matches(@"MESSAGE_VERSION\s*=\s*" + VbtcbTypedData.MessageVersion + ";", v5);
            // V6, the current contract, signs nothing packed either.
            var v6 = ContractSource("vBTCb.sol");
            Assert.DoesNotContain("toEthSignedMessageHash", v6);
            Assert.Matches(@"MESSAGE_VERSION\s*=\s*6;", v6);
        }
    }
}
