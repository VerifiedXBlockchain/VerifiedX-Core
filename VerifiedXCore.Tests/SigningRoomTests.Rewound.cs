using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class SigningRoomTests
    {
        /// <summary>
        /// A withdrawal row a deep rewind took away after its ceremony started was read as "nothing to refuse", and Round 2
        /// gave the share. A missing row is refused at Round 2 as sign/start refuses it. Driven on a vault the chain does not
        /// watch with that vault's own refusal set aside, so the row check behind it is what is tested.
        /// </summary>
        [Fact]
        public async Task BeforeTheFreeze_AnUnwatchedVaultsWithdrawalRewoundAway_GetsNoShareAtRoundTwo()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true;   // the row check behind the refusal (reset by the base class)
            var start = await Taken(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false));
            VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!.DeleteMany(r => r.TransactionHash == legacy.Request);

            Assert.Contains("not found", FrostSigningAuthorization.WithdrawalNoLongerSignable(legacy.Request, legacy.Uid));
            var (code, body) = await Round2(start, Minter);
            Assert.True(code == HttpStatusCode.Conflict, $"{(int)code} {body}");
            Assert.Contains("not found", body);
            Assert.False(FrostSessionStorage.SigningSessions[start.SessionId].NonceConsumed);
        }
    }
}
