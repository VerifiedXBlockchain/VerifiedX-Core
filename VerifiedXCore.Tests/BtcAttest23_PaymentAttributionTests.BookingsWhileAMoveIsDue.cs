using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>A block of bookings of payments against a vault's owner, whose vault is to move to another key and has many free coins. Through VerifyTX and UpdateTreis.</summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>
        /// The owner has asked for the vault's move and not finished it. What the owner holds is worked out for each booking less the fees of moving the vault's free
        /// coins: those are read once for the block, not again for each booking, and every booking settles its request.
        /// </summary>
        [Theory]
        [InlineData(10, 2_000)]
        [InlineData(100, 25_000)] // the most bookings a block carries
        public async Task ABlockOfTheOwnersBookings_OnAVaultToBeMoved_ReadsItsFreeCoinsOnce(int bookings, int free)
        {
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.S3CVaultMoveHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                VBTCValidatorRegistry.ForgetForTests();
                Globals.OrphanedPaymentBookingHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers, isS3C: true);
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

                var holders = await S3CValidatorsInTheRegistry();
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.S3CVaultMoveHeight, Globals.CoinsInValueOrderHeight) = (1, 1, 1, 1, 1);
                FreeCoins(vault.Uid, free, 600, "small");
                FreeCoins(vault.Uid, 1, 100_000_000, "large");
                var move = VBTCService.BuildS3CVaultMoveTx(vault.Uid, Minter.Address, holders.Select(v => v.Address));
                move.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                await Mine(move);
                Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);
                var block = requests.Select((r, i) => BtcPaymentBooking.Create(r, vault.Uid, signed[i].GetHash().ToString(),
                    Vouch(vault.Uid, signed[i].GetHash().ToString(), r.Hash, Signers.Take(3)))).ToArray();
                foreach (var booking in block)
                {
                    var (ok, why) = await Verify(booking, Tip + 1);
                    Assert.True(ok, why);
                }
                Assert.False(BlockWithdrawalCap.Over(block, Tip + 1));

                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1, block);

                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, vault.Uid).State));
                // The vault's young coins, its free coins for the fees, and a few coins for each booking.
                var read = counts.Documents(BtcAttestStore.Coins);
                Assert.True(read <= 4L * free + 50L * bookings, $"{bookings} bookings, {free:N0} free coins: {read:N0} coin rows read");
            }
            finally { (Globals.OrphanedPaymentBookingHeight, Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.S3CVaultMoveHeight, Globals.CoinsInValueOrderHeight) = prior; }
        }

        /// <summary>Free coins of the vault under its key, counted in its totals as a Bitcoin report leaves them.</summary>
        private static void FreeCoins(string vault, int count, long sats, string tag)
        {
            BtcAttest19_EscapeTests.SeedCoins(vault, BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, count, _ => sats, tag: tag);
            var total = BtcAttestStore.Total(vault);
            total.UnspentSats += count * sats;
            BtcAttestStore.Db.GetCollection<VaultDepositTotalRow>(BtcAttestStore.Totals).Upsert(total);
            BtcAttestStore.NoteWritten();
        }

        /// <summary>Three funded validators for self-custody vaults, registered in the blocks the registry reads: whom an owner can name as the next holders of its vault's key.</summary>
        private static async Task<List<V>> S3CValidatorsInTheRegistry()
        {
            var validators = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
            for (var i = 0; i < 15; i++) await Apply(Tip + 1);
            for (var i = 0; i < validators.Count; i++)
            {
                var (v, height) = (validators[i], Tip - 10 + i);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = height, Hash = $"s3c{height}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx>
                    {
                        new()
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"s3c-{height}",
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.9", FrostPublicKey = v.Pub, IsS3C = true }),
                        },
                    },
                });
            }
            VBTCValidatorRegistry.InvalidateCache();
            return validators;
        }
    }
}
