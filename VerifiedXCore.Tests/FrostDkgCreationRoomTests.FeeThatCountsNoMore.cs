using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A creation is run as paid only while its fee counts with the validators: one that is too old, or whose block a branch left out,
    /// counts nowhere, and the creation that relied on it was refused by every full validator and ended.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        private static void InThisWallet(V owner, decimal held) =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x"), Balance = held });

        /// <summary>
        /// A fee the owner paid since the ceremony began takes the place of this creation's own while it counts, with the blocks to spare that
        /// a fee may take to be mined. One that is older counts nowhere, or not for long enough: the creation's own is sent, in full. So is
        /// what an earlier part does not pay, and of a part that counts no more nothing is taken off.
        /// </summary>
        [Theory]
        [InlineData(1, 1.0, 0.0)]
        [InlineData(40, 1.0, 0.0)]                                                              // counts for ten blocks more
        [InlineData(41, 1.0, 1.0)]
        [InlineData(50, 1.0, 1.0)]                                                              // the last block it counts in
        [InlineData(51, 1.0, 1.0)]
        [InlineData(80, 1.0, 1.0)]
        [InlineData(40, 0.5, 0.5)]
        [InlineData(80, 0.5, 1.0)]
        public async Task AnEarlierFee_TakesThePlaceOfTheCreationsOwn_OnlyWhileItCounts(int blocksOld, decimal earlier, decimal sent)
        {
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            foreach (var signedBefore in new[] { false, true })
            {
                var owner = NewKey();
                Holds(owner.Address, 10M);
                if (!signedBefore) InThisWallet(owner, 10M);
                using var chain = new Miner(owner.Address);
                var begunAt = Globals.LastBlock.Height;
                var parts = SignedFee(owner);
                foreach (var tx in parts) { tx.Timestamp -= 60; Signed(tx, owner); }
                await chain.Mine(true, parts.Take(earlier == 1M ? 2 : 1).ToArray());
                var own = SignedFee(owner);                                                     // another of the owner's nodes paid the earlier one
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + blocksOld - 1, Hash = "b-later" };  // the block it is in counts as the first

                Assert.True(await chain.Until(signedBefore ? DkgPriorityFee.SendAndWaitAsync(own, begunAt) : DkgPriorityFee.PayFromThisWalletAsync(owner.Address, begunAt)));
                Assert.Equal((signedBefore, earlier + sent), (signedBefore, chain.Paid));
                Assert.True(FrostSessionStorage.LeaderTicketNow(owner.Address) >= 1M, "it is run as paid, and no validator counts its fee");
                Assert.Empty(chain.Waiting());
            }
        }
    }
}
