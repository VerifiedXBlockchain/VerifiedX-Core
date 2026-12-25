using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Packed contract code that unpacks and is then found faulty: what the first reader in a block met, the later ones are told, and nothing
    /// that is counted or decided depends on who read it first. Driven through VerifyTX at a height.
    /// </summary>
    public partial class ContractTextReadCountTests
    {
        /// <summary><paramref name="body"/> with a wrong checksum: it unpacks in full, and then fails.</summary>
        internal static string WithAWrongChecksum(string body)
        {
            var packed = Convert.FromBase64String(body);
            packed[^5] ^= 0x55;
            return Convert.ToBase64String(packed);
        }

        /// <summary>
        /// A mint of such code stands and counts as it did, alone and beside others. Code that is longer than a body may be is refused for that
        /// also where another reader has met its fault before the rule did.
        /// </summary>
        [Fact]
        public async Task PackedCodeWithAFaultAtItsEnd_CountsAndIsJudgedAlike_WhoeverReadItFirst()
        {
            await Start();
            Globals.ContractTextReadCountHeight = 1;
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            string Faulty(int characters, string uid) => WithAWrongChecksum(Pack(uid + new string(' ', characters)));
            string one = NewUid(), two = NewUid(), over = NewUid();
            var (first, second, tooLong) = (Faulty(1_000_000, one), Faulty(1_000_000, two), Faulty(LedgerIntegrityRules.MaxContractBodyChars + 100_000, over));
            long Counted(string body) => Reads * ContractReadWork.UnpackUnits(Convert.FromBase64String(body), 2 * LedgerIntegrityRules.MaxContractBodyChars);
            Assert.Equal(Counted(first), await CountedInABlock(height, now, Mint(one, first, owner)));
            Assert.Equal(Counted(first) + Counted(second), await CountedInABlock(height, now, Mint(one, first, owner), Mint(two, second, owner)));

            foreach (var readBefore in new[] { false, true })
            {
                LedgerIntegrityRules.ForgetStoredFeatureReads();
                using var block = ContractReadWork.BeginBlock();
                if (readBefore) Assert.Equal(LedgerIntegrityRules.CannotBeRead, LedgerIntegrityRules.NotTimelessBecause(tooLong));
                Assert.Equal(readBefore, ContractReadWork.FaultOfPacked(tooLong) != null);
                var (ok, why) = await TransactionValidatorService.VerifyTX(Mint(over, tooLong, owner), blockVerify: true, blockHeight: height, blockTimestamp: now);
                Assert.False(ok);
                Assert.Contains("Contract code is too large", why);
            }
        }

        /// <summary>Such code in state, from a mint of an earlier block, is unpacked once in a block however many of its transactions read it.</summary>
        [Fact]
        public async Task StoredPackedCodeWithAFaultAtItsEnd_IsUnpackedOnceInABlock()
        {
            await Start();
            Globals.ContractTextReadCountHeight = 1;
            var (height, now, owner) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            var uid = NewUid();
            var body = WithAWrongChecksum(Pack(uid + new string(' ', 1_000_000)));
            Stored(uid, body, owner);
            var moves = new[] { Casters[1], Casters[2] }.Select(to => Call("Transfer()", TransactionType.NFT_TX, uid, Plain(uid, owner), owner, to.Address)).ToArray();
            var unpacked = new ConcurrentDictionary<string, int>();
            SmartContractUtility.UnpackForTests = packed => unpacked.AddOrUpdate(Convert.ToBase64String(packed), 1, (_, n) => n + 1);
            try
            {
                using var block = ContractReadWork.BeginBlock();
                foreach (var move in moves) await TransactionValidatorService.VerifyTX(move, blockVerify: true, blockHeight: height, blockTimestamp: now);
                Assert.Equal(1, unpacked.GetValueOrDefault(body));
            }
            finally { SmartContractUtility.UnpackForTests = null; }
        }

        /// <summary>Nothing is kept of the faulty scraps a transaction can carry by the thousand: that would be more than they are.</summary>
        [Fact]
        public async Task ShortPackedCodeWithAFault_IsJudgedAlike_AndNothingIsKeptOfIt()
        {
            await Start();
            Globals.ContractTextReadCountHeight = 1;
            string Packed(int bytes, byte last) => Convert.ToBase64String(Enumerable.Repeat((byte)1, bytes - 1).Append(last).ToArray());
            var scraps = Enumerable.Range(0, 200).Select(i => Packed(63, (byte)i)).ToArray();
            var kept = Packed(64, 1);
            using var craft = CraftReads.Open();
            using var block = ContractReadWork.BeginBlock();
            var (ok, why) = await TransactionValidatorService.VerifyTX(PaymentCarrying(Casters[0], Casters[1], scraps.Append(kept).ToArray()), blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime());
            Assert.True(ok, why);
            Assert.Equal(201 * Reads * ContractReadWork.EachBodyUnits, block.Units);
            Assert.All(scraps, scrap => Assert.Null(ContractReadWork.FaultOfPacked(scrap)));
            Assert.NotNull(ContractReadWork.FaultOfPacked(kept));
        }

        /// <summary>
        /// Data a little too long and faulty at its end is judged by the step it is unpacked in: with both in one step, as here, the fault is met
        /// first, and with the end in a later step, its length. Blocks were judged so, and are.
        /// </summary>
        [Fact]
        public void TheStepDataIsUnpackedIn_TellsAFaultFromTooGreatALength()
        {
            const int step = 81_920;
            byte[] Faulty(int length) => Convert.FromBase64String(WithAWrongChecksum(Convert.ToBase64String(SmartContractUtility.Compress(new byte[length]))));
            Assert.Throws<System.IO.InvalidDataException>(() => SmartContractUtility.DecompressAtMost(Faulty(3 * step - 1), 2 * step + 1));
            Assert.Null(SmartContractUtility.DecompressAtMost(Faulty(3 * step + 1), 2 * step + 1));
        }

        /// <summary>Code is unpacked whole up to the most it may be, and given up past it, whatever its length is to the steps it is unpacked in.</summary>
        [Fact]
        public void UnpackingNoMoreThanAGivenLength_GivesAllOfIt_OrNothing()
        {
            var random = new Random(5);
            foreach (var length in new[] { 0, 1, 81_919, 81_920, 81_921, 131_072, 131_073, 163_840, 500_000, 2 * LedgerIntegrityRules.MaxContractBodyChars })
            {
                var text = new byte[length];
                random.NextBytes(text);
                var packed = SmartContractUtility.Compress(text);
                Assert.Equal(text, SmartContractUtility.DecompressAtMost(packed, length));
                Assert.Equal(text, SmartContractUtility.DecompressAtMost(packed, length + 1));
                if (length > 0) Assert.Null(SmartContractUtility.DecompressAtMost(packed, length - 1));
            }
        }
    }
}
