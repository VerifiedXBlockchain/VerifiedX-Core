using System;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The vBTCb V6 EIP-712 digests Core builds (domain "6"; TM-B2) equal the ones ethers v6 builds, the library the
    /// contract's Hardhat tests sign with. Reference values: ethers.TypedDataEncoder.hash over the same domain and values.
    /// </summary>
    public class VbtcbTypedDataV6Tests
    {
        private const long ChainId = 8453;
        private const string Contract = "0x1111111111111111111111111111111111111111";
        private const string To = "0x2222222222222222222222222222222222222222";

        private static byte[] Hex(string h) => Convert.FromHexString(h[2..]);

        [Fact]
        public void TheV6Mint_NamesTheLocksVfxBlock_AsTheContractReadsIt()
        {
            var digest = VbtcbTypedData.MintDigestV6(To, 400_000, "lock-1", 123, 123, "0x" + string.Concat(System.Linq.Enumerable.Repeat("ab", 32)), ChainId, Contract);
            Assert.Equal(Hex("0x16c54bf9854f64a9b7c48ca61e7ac37b6108ad208afc717f5ade6040e55bfdeb"), digest);
            // The same mint in the V4 form is another digest: a signature for one contract version is worthless to the other.
            Assert.NotEqual(VbtcbTypedData.MintDigest(To, 400_000, "lock-1", 123, ChainId, Contract), digest);
        }

        [Fact]
        public void TheV6ValidatorChange_AsTheContractReadsIt()
        {
            var digest = VbtcbTypedData.ProposeValidatorChangeDigest(
                new[] { "0x3333333333333333333333333333333333333333", "0x4444444444444444444444444444444444444444" },
                new[] { "0x5555555555555555555555555555555555555555" }, 7200, 9, ChainId, Contract);
            Assert.Equal(Hex("0xf91a4dcdd945d5a025e95c9d1bd2ba277e9af5b90a56f92d9c76ce1675018424"), digest);
        }

        [Fact]
        public void TheV6Refund_IsTheV5RefundUnderDomainSix()
        {
            var burn = "0x" + string.Concat(System.Linq.Enumerable.Repeat("cd", 32));
            Assert.Equal(Hex("0x14872e5e2a8c45ca13da352e36580986f7273313fe7fcf62a7b2634e389a1671"),
                VbtcbTypedData.RefundDigest(To, 5_000, burn, ChainId, Contract, VbtcbTypedData.MessageVersionV6));
        }

        [Fact]
        public void TheVersionABlockWorksWith_FollowsTheV6Height()
        {
            var prior = Globals.BaseBridgeV6Height;
            try
            {
                Globals.BaseBridgeV6Height = 1_000;
                Assert.Equal(VbtcbTypedData.MessageVersion, VbtcbTypedData.ExpectedVersion(999));
                Assert.Equal(VbtcbTypedData.MessageVersionV6, VbtcbTypedData.ExpectedVersion(1_000));
                Assert.False(VbtcbTypedData.IsExpected(VbtcbTypedData.MessageVersion, 1_000));
            }
            finally { Globals.BaseBridgeV6Height = prior; }
        }
    }
}
