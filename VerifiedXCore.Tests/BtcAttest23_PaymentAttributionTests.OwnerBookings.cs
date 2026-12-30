using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>Several bookings of payments against a vault's owner in one block. Through VerifyTX and UpdateTreis.</summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private VfxTx ANewVault()
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress(), isS3C: false, snapshot: Signers.Select(k => k.Address));
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Build();
            return tx;
        }

        /// <summary>
        /// A block carries bookings of payments against a vault's owner, each followed by a new vault. What the owner holds is worked out for each booking from
        /// the vault's coins that are too young to count, and their waits from the coins the vault spent: those are read once for the block, not again after each new vault's key.
        /// </summary>
        [Fact]
        public async Task ABlockOfTheOwnersBookings_EachBesideANewVault_ReadsTheVaultsCoinsOnce()
        {
            const int bookings = 4, spent = 1_000;
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                Globals.OrphanedPaymentBookingHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await MineAndReport(Enumerable.Range(0, bookings + 1).Select(i => Pay(vault.Script, 60_000 + i)).ToArray());
                foreach (var applied in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(applied);
                StateTreiStatusService.SetSynced(Tip);
                var slot = await Snapshot();
                var requests = new List<VfxTx>();
                for (var i = 0; i < bookings; i++)
                    requests.Add(await MineStored(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                        new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.0003M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") })));
                var signed = requests.Select(r => BtcTx.Parse(Assert.Single(Row(r, vault.Uid).Pins).TxHex, Network.Main)).ToArray();
                await Restore(slot);                                                          // the requests are gone, their payments confirm
                await MineAndReport(signed);
                BtcAttest19_EscapeTests.SeedChange(vault.Uid, 1, spent, 1);
                var block = requests.Select((r, i) => (Booking: BtcPaymentBooking.Create(r, vault.Uid, signed[i].GetHash().ToString(), Vouch(vault.Uid, signed[i].GetHash().ToString(), r.Hash, Signers.Take(3))), New: ANewVault()))
                    .SelectMany(p => new[] { p.Booking, p.New }).ToArray();
                foreach (var booking in block.Where(t => t.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED))
                {
                    var (ok, why) = await Verify(booking, Tip + 1);
                    Assert.True(ok, why);
                }

                var reads = await BridgeStoreReads.OpenAttestation().DuringAsync(() => Apply(Tip + 1, block));

                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, vault.Uid).State));
                // Two look-ups: the vault's coins of the last days, and those it spent in them.
                Assert.Equal(2, reads.Count(r => r.Collection == BtcAttestStore.Coins && r.Records >= spent));
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }
    }
}
