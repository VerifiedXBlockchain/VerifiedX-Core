using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest10_PinnedSigningTests
    {
        /// <summary>
        /// The freeze is for vaults the chain does not watch. A watched vault's pinned withdrawal is still signed once the
        /// freeze holds, even when its request reads as one mined before the escrow height.
        /// </summary>
        [Fact]
        public async Task AWatchedVaultsWithdrawal_IsSignedAfterTheFreeze_WhateverItsEscrow()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000), Pay(vault.Script, 120_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = Assert.Single(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins);
            var pinned = BtcTx.Parse(pin.TxHex, Network.Main);

            Globals.BitcoinAttestationHeight = Tip + 1; // frozen from the next block; both heights are restored by the base class
            Globals.WithdrawalEscrowHeight = Tip + 1;   // the request now reads as one that took no escrow
            var (ok, why) = FrostSigningAuthorization.Authorize(Announce(vault.Uid, vault.Script, request.Hash, pinned, Signers[2].Address));
            Assert.True(ok, why);
        }
    }
}
