using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A rewind deeper than the signing wait removed a withdrawal request after its Bitcoin transaction was signed. The
    /// transaction confirms and the chain keeps the payment as made for nothing open; mined again, the request books it,
    /// but only while its requester still holds what it asked for, and a requester who moved its vBTC first kept both.
    /// From OrphanedPaymentBookingHeight a booking carries the requester's own signed request, and as many of the paying
    /// key's holders' word that they signed the payment for it as the key signs with, and books the payment against that
    /// requester whatever it holds now. Through VerifyTX, UpdateTreis and the carry.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private VfxTx TransferBack(string vault, decimal amount) =>
            SignedBy(_holder, Minter.Address, TransactionType.VBTC_V2_TRANSFER,
                new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = _holder.Address, ToAddress = Minter.Address, Amount = amount });

        /// <summary>The holders' word that they signed <paramref name="txid"/> of the vault for <paramref name="requestHash"/>.</summary>
        private static List<BtcPaymentBooking.Attestation> Vouch(string vault, string txid, string requestHash, IEnumerable<V> who) =>
            who.Select(v => new BtcPaymentBooking.Attestation
            {
                ValidatorAddress = v.Address,
                Signature = SignatureService.CreateSignature(BtcPaymentBookingAttest.Message(vault, txid, requestHash), v.Key, v.Pub),
            }).ToList();

        /// <summary>A watched vault whose key the four funded validators hold (three sign), funded as the other tests' is.</summary>
        private async Task<(string Uid, string Address, NBitcoin.Script Script)> StoredChainWithAVaultTheValidatorsHold()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 100_000));
            await Mine(Transfer(vault.Uid, 0.0005M));
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            StateTreiStatusService.SetSynced(Tip);
            return vault;
        }

        /// <summary>The requester's request is removed by a rewind, the requester moves its vBTC away, and the signed payment confirms.</summary>
        private async Task<(string Vault, VfxTx Request, string Txid)> APaymentForARequestTheRequesterNoLongerAffords()
        {
            var vault = await StoredChainWithAVaultTheValidatorsHold();
            var slot = await Snapshot();
            var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
            var signed = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);

            await Restore(slot);
            await Mine(TransferBack(vault.Uid, 0.0005M));                               // all it held on the vault, moved away
            var (again, _) = await Verify(request, Tip + 1);
            Assert.False(again, "the request was mined again though its requester no longer holds what it asks for");

            await MineAndReport(signed);
            var txid = signed.GetHash().ToString();
            Assert.Null(BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);         // kept, for nothing open
            return (vault.Uid, request, txid);
        }

        [Fact]
        public async Task APaymentForARequestARewindRemoved_IsBookedAgainstItsRequester_WhateverItHoldsNow()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                var booking = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));
                Assert.Equal(0M, await Spendable(vault, _holder));

                // Before the height: refused, and the owner carries the payment as before.
                Globals.OrphanedPaymentBookingHeight = Tip + 2;
                var (ok, why) = await Verify(booking, Tip + 1);
                Assert.False(ok);
                Assert.Contains("not accepted before their height", why);

                // From it: booked. The request stands, settled by that payment; its requester is debited below what it holds.
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(booking);
                var row = Row(request, vault);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(txid, row.SettledTxid);
                Assert.Equal(VBTCWithdrawalStatus.Completed, Request(request, vault).Status);
                Assert.Equal(row.Ref, BtcAttestStore.Payment(txid, vault)!.ClaimedByRef);
                Assert.Equal(_holder.Address, row.Requester);

                // What it receives on the vault from now on pays that debit off first.
                await Mine(Transfer(vault, 0.0004M));
                Assert.Equal(0.0001M, await Spendable(vault, _holder));

                // Once: the request itself is refused now, and so is a second booking of it or of the payment.
                Assert.False((await Verify(request, Tip + 1)).Item1);
                Assert.Contains("is already on this chain", (await Verify(BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3))), Tip + 1)).Item2);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        /// <summary>
        /// A booking names the request its paying key's holders signed for. A request someone writes afterwards to match a
        /// payment it saw (a throwaway address, its time set back) is not vouched for, nor is one vouched by too few holders,
        /// nor one signed by someone else.
        /// </summary>
        [Fact]
        public async Task ABooking_IsRefused_WithoutTheHoldersWord_ForAnotherRequest_OrMadeAfterThePaymentWasReported()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;

                // Too few of the paying key's holders (three sign), or none.
                Assert.Contains("2 of the paying key's holders", (await Verify(BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(2))), Tip + 1)).Item2);
                Assert.Contains("0 of the paying key's holders", (await Verify(BtcPaymentBooking.Create(request, vault, txid), Tip + 1)).Item2);
                // Others' word does not count: an outsider's signature, however many.
                Assert.Contains("0 of the paying key's holders", (await Verify(BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, new[] { NewKey(), NewKey(), NewKey() })), Tip + 1)).Item2);

                // A throwaway address's request for the same destination and amount, its time set back before the report:
                // the holders signed the payment for the real request, so their word does not name this one.
                var throwaway = NewKey();
                var fake = new VfxTx
                {
                    Timestamp = request.Timestamp - 60, FromAddress = throwaway.Address, ToAddress = throwaway.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = 0.0003M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
                };
                fake.Build();
                fake.Signature = SignatureService.CreateSignature(fake.Hash, throwaway.Key, throwaway.Pub);
                Assert.Contains("0 of the paying key's holders", (await Verify(BtcPaymentBooking.Create(fake, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3))), Tip + 1)).Item2);

                // Its signature is not the requester's.
                var forged = JsonConvert.DeserializeObject<VfxTx>(JsonConvert.SerializeObject(request))!;
                forged.Signature = SignatureService.CreateSignature(forged.Hash, Minter.Key, Minter.Pub);
                Assert.Contains("not signed by its requester", (await Verify(BtcPaymentBooking.Create(forged, vault, txid, Vouch(vault, txid, forged.Hash, Signers.Take(3))), Tip + 1)).Item2);

                // A request written after Bitcoin showed the payment.
                var later = RequestTx(vault, 0.0003M);
                later.Timestamp = BtcAttestStore.Payment(txid, vault)!.ReportTimestamp + 1;
                later.Build();
                later.Signature = SignatureService.CreateSignature(later.Hash, _holder.Key, _holder.Pub);
                Assert.Contains("was made after payment", (await Verify(BtcPaymentBooking.Create(later, vault, txid, Vouch(vault, txid, later.Hash, Signers.Take(3))), Tip + 1)).Item2);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        /// <summary>One booking of a payment a block, and a request is not both mined and booked in one block.</summary>
        [Fact]
        public async Task ABlock_BooksAPaymentOnce_AndDoesNotBothMineAndBookARequest()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                var booking = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));
                var again = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Skip(1).Take(3)));

                var state = new BtcAttestBlockRules.State();
                Assert.True(BtcAttestBlockRules.TryRegister(booking, state).Ok);
                Assert.Equal(BtcAttestBlockRules.OneBookingReason, BtcAttestBlockRules.TryRegister(again, state).Reason);
                Assert.Equal(BtcAttestBlockRules.RequestOnceReason, BtcAttestBlockRules.TryRegister(request, state).Reason);

                state = new BtcAttestBlockRules.State();                                 // in the other order too
                Assert.True(BtcAttestBlockRules.TryRegister(request, state).Ok);
                Assert.Equal(BtcAttestBlockRules.RequestOnceReason, BtcAttestBlockRules.TryRegister(booking, state).Reason);
                // And a proposal keeps one of them.
                Assert.Single(BtcAttestBlockRules.KeepOnePerBlock(new List<VfxTx> { booking, request, again }));
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        /// <summary>The key holders answering over HTTP, each signing its word as the validator at its address.</summary>
        private sealed class Holders : HttpMessageHandler
        {
            public readonly Dictionary<string, V> At = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var holder = At[request.RequestUri!.Host];
                var asked = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
                var signature = SignatureService.CreateSignature(BtcPaymentBookingAttest.Message((string)asked["SmartContractUID"]!, (string)asked["Txid"]!, (string)asked["RequestHash"]!), holder.Key, holder.Pub);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, holder.Address, Signature = signature })) };
            }
        }

        /// <summary>
        /// The validator that signed holds the request over the rewind (SignedRequestCarry). Its requester has moved what it
        /// held, so the request is not mined again; once Bitcoin shows the payment, the carry gathers the holders' word, sends
        /// a booking, and keeps the request until it stands; the booking is mined from the mempool, where it is rated.
        /// </summary>
        [Fact]
        public async Task TheCarry_BooksThePaymentOfARequestItCannotPutBack_WithTheHoldersWord()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            var priorAtHeight = VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.AtNetworkHeight;
            var priorBroadcast = VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Broadcast;
            var priorSignedFor = VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.SignedFor;
            var priorValidator = Globals.ValidatorAddress;
            var sent = new List<VfxTx>();
            try
            {
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.AtNetworkHeight = () => true;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Broadcast = tx => { sent.Add(tx); return Task.CompletedTask; };
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.SignedFor = _ => true;          // this validator gave a share for it
                Globals.OrphanedPaymentBookingHeight = 1;

                var vault = await StoredChainWithAVaultTheValidatorsHold();
                var slot = await Snapshot();
                var request = await MineStored(RequestTx(vault.Uid, 0.0003M));
                var signed = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);
                await Restore(slot);
                Assert.Contains(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Held(), h => h.TxHash == request.Hash);
                await Mine(TransferBack(vault.Uid, 0.0005M));

                // Nothing to book yet: the payment is not shown. The request is not put back either (its requester cannot pay it).
                Assert.Empty(await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync());

                await MineAndReport(signed);
                var txid = signed.GetHash().ToString();
                // This validator is a holder with its own record of the share; the others answer at their addresses.
                Globals.ValidatorAddress = Signers[0].Address;
                AccountData.GetAccounts().InsertSafe(new Account { Address = Signers[0].Address, PublicKey = Signers[0].Pub, PrivateKey = "0" + Signers[0].Key.secret.ToString("x") });
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, txid, Array.Empty<string>()));
                var holders = new Holders();
                // One holder has left the active set since it signed: it is asked at the address this node last knew for it.
                holders.At["10.0.7.9"] = Signers[3];
                Globals.NetworkValidators[Signers[3].Address] = new NetworkValidator { Address = Signers[3].Address, IPAddress = "10.0.7.9" };
                for (var i = 1; i < 2; i++)                                                  // one other holder still active; one with no address known
                {
                    var ip = $"10.0.7.{i}";
                    holders.At[ip] = Signers[i];
                    BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                    {
                        Height = Tip + i, Hash = $"reg{i}-{Guid.NewGuid():N}",
                        Transactions = new List<VfxTx> { new VfxTx { TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = Signers[i].Address, ToAddress = Signers[i].Address, Hash = $"reg{i}-{Guid.NewGuid():N}",
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = Signers[i].Address, IPAddress = ip, FrostPublicKey = Signers[i].Pub, IsS3C = false }) } },
                    });
                }
                // The one that left sent its exit: it is not in the active set any more.
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = Tip + 2, Hash = $"exit-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { new VfxTx { TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = Signers[3].Address, ToAddress = Signers[3].Address, Hash = $"exit-{Guid.NewGuid():N}",
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = Signers[3].Address }) } },
                });
                await Apply(Tip + Signers.Count);                                        // the registrations are below the tip now
                VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
                NodeHttp.PeerHandlerForTests = holders;

                var put = await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync();
                var booking = Assert.Single(sent);
                Assert.Equal(TransactionType.VBTC_V2_PAYMENT_BOOKED, booking.TransactionType);
                Assert.Equal(new[] { booking.Hash }, put);
                var pooled = TransactionData.GetPool().FindOne(x => x.Hash == booking.Hash)!;
                Assert.NotNull(pooled.TransactionRating);                                    // rated, so this node proposes it too
                Assert.Contains(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Held(), h => h.TxHash == request.Hash); // held until it stands

                await Mine(pooled);
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                Assert.Equal(txid, Row(request, vault.Uid).SettledTxid);
                Assert.Empty(await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync());
                Assert.DoesNotContain(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Held(), h => h.TxHash == request.Hash);
            }
            finally
            {
                NodeHttp.PeerHandlerForTests = null;
                Globals.NetworkValidators.TryRemove(Signers[3].Address, out _);
                Globals.ValidatorAddress = priorValidator;
                Globals.OrphanedPaymentBookingHeight = prior;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.AtNetworkHeight = priorAtHeight;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Broadcast = priorBroadcast;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.SignedFor = priorSignedFor;
            }
        }
    }
}
