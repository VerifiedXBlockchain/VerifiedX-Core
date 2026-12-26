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
    /// requester while it holds what the request asks for, never below zero. Through VerifyTX, UpdateTreis and the carry.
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

        /// <summary>
        /// A booking debits its requester as a request mined now would, and never below zero: while the requester holds less
        /// than the request, the booking is refused, and the payment stays made for nothing, the owner's to carry, as before
        /// booking existed. Once the requester holds it, the same booking is accepted and debited.
        /// </summary>
        [Fact]
        public async Task ABooking_IsRefusedWhileItsRequesterHoldsLessThanTheRequest_AndBookedOnceItHoldsIt()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                var booking = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));
                Assert.Equal(0M, await Spendable(vault, _holder));
                var ownerBefore = await Spendable(vault, Minter);

                // Before the height: refused, and the owner carries the payment as before.
                Globals.OrphanedPaymentBookingHeight = Tip + 2;
                var (ok, why) = await Verify(booking, Tip + 1);
                Assert.False(ok);
                Assert.Contains("not accepted before their height", why);

                // From it, with the requester holding nothing: refused by validation, and a block that carries it anyway
                // books nothing. The payment stays made for nothing and nobody's position goes below zero.
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                (ok, why) = await Verify(booking, Tip + 1);
                Assert.False(ok);
                Assert.Contains("less than the 0.0003 it asks for", why);
                await Apply(Tip + 1, booking);
                Assert.Null(BtcAttestStore.Payment(txid, vault)!.ClaimedByRef);
                Assert.Null(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault)));
                Assert.Null(VBTCWithdrawalRequest.GetByTransactionHash(request.Hash, vault));
                Assert.Equal(0M, await Spendable(vault, _holder));
                Assert.Equal(ownerBefore, await Spendable(vault, Minter));

                // Holding some of it is not enough either.
                await Mine(Transfer(vault, 0.0002M));
                Assert.Contains("less than the 0.0003 it asks for", (await Verify(booking, Tip + 1)).Why);

                // Holding all of it: booked. The request stands, settled by that payment, and its requester is debited.
                await Mine(Transfer(vault, 0.0002M));
                await Mine(booking);
                var row = Row(request, vault);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(txid, row.SettledTxid);
                Assert.Equal(VBTCWithdrawalStatus.Completed, Request(request, vault).Status);
                Assert.Equal(row.Ref, BtcAttestStore.Payment(txid, vault)!.ClaimedByRef);
                Assert.Equal(_holder.Address, row.Requester);
                Assert.Equal(0.0001M, await Spendable(vault, _holder));

                // Once: the request itself is refused now, and so is a second booking of it or of the payment.
                Assert.False((await Verify(request, Tip + 1)).Item1);
                Assert.Contains("is already on this chain", (await Verify(BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3))), Tip + 1)).Item2);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        /// <summary>
        /// A booking's debit counts with the block's other debits of its requester: validated alone against the state before
        /// the block, a booking and a transfer away that together take more than the requester holds do not share a block,
        /// in either order. And a booking is judged again against the state it lands on: it books nothing when an earlier
        /// transaction of the block left the requester holding less.
        /// </summary>
        [Fact]
        public async Task ABooking_AndAnotherDebitOfItsRequester_CannotTogetherTakeMoreThanItHolds_InOneBlock()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                await Mine(Transfer(vault, 0.0004M));
                var booking = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));
                var moveAway = TransferBack(vault, 0.0002M);
                Assert.True((await Verify(booking, Tip + 1)).Ok);
                Assert.True((await Verify(moveAway, Tip + 1)).Ok);

                // Block validation's running debits refuse the second of the two, whichever comes first.
                foreach (var (first, second) in new[] { (booking, moveAway), (moveAway, booking) })
                {
                    var block = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
                    Assert.True(SameBlockDebitGuard.TryRegister(first, block).Ok);
                    var (ok, why) = SameBlockDebitGuard.TryRegister(second, block);
                    Assert.False(ok);
                    Assert.StartsWith(SameBlockDebitGuard.ReasonPrefix, why);
                }
                // Each alone is within what the requester holds.
                Assert.True(SameBlockDebitGuard.TryRegister(booking, new SameBlockDebitGuard.State { BlockHeight = Tip + 1 }).Ok);

                // The debit is read from the request as the booking rule reads it, whatever shape the requester signed: here
                // its vault's part is in Inputs while its ContractUID names another vault.
                var oddShape = SignedBy(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = "another-vault", Inputs = new[] { new { SCUID = vault, Amount = 0.0003M } }, BTCAddress = BtcDest, Amount = 0.0003M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") });
                var oddBlock = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
                Assert.True(SameBlockDebitGuard.TryRegister(BtcPaymentBooking.Create(oddShape, vault, txid), oddBlock).Ok);
                Assert.StartsWith(SameBlockDebitGuard.ReasonPrefix, SameBlockDebitGuard.TryRegister(moveAway, oddBlock).Reason);

                // Applied after the transfer, the booking books nothing.
                await Apply(Tip + 1, moveAway, booking);
                Assert.Null(BtcAttestStore.Payment(txid, vault)!.ClaimedByRef);
                Assert.Null(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault)));
                Assert.Equal(0.0002M, await Spendable(vault, _holder));
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        /// <summary>
        /// The vault's owner as requester is judged by its own figure, the attested deposit plus its owner ledger, as its
        /// request is: refused while that is below the request (the payment already lowered the deposit), booked once it
        /// covers it. Its ledger alone would read nothing either way.
        /// </summary>
        [Fact]
        public async Task AnOwnersBooking_IsJudgedByTheOwnersSpendable_RefusedBelowTheRequest_AndBookedWhenItCovers()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                var vault = await StoredChainWithAVaultTheValidatorsHold();             // 0.001 deposited, 0.0005 sent to the holder
                var slot = await Snapshot();
                var request = await MineStored(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.0003M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
                var signed = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);
                await Restore(slot);
                await MineAndReport(signed);
                var txid = signed.GetHash().ToString();
                Assert.Null(BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                var booking = BtcPaymentBooking.Create(request, vault.Uid, txid, Vouch(vault.Uid, txid, request.Hash, Signers.Take(3)));

                // The payment left the vault: the owner's figure is below the 0.0003 it asks for. Refused, and a block that
                // carries it anyway books nothing.
                var ownerBefore = await Spendable(vault.Uid, Minter);
                Assert.True(ownerBefore < 0.0003M, $"owner spendable {ownerBefore}");
                var (ok, why) = await Verify(booking, Tip + 1);
                Assert.False(ok);
                Assert.Contains("less than the 0.0003 it asks for", why);
                await Apply(Tip + 1, booking);
                Assert.Null(BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);
                Assert.Equal(ownerBefore, await Spendable(vault.Uid, Minter));

                // The holder sends its 0.0005 back: the owner's figure covers the request, while its ledger alone is zero.
                await Mine(TransferBack(vault.Uid, 0.0005M));
                Assert.True(await Spendable(vault.Uid, Minter) >= 0.0003M);
                Assert.Equal(0M, VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(vault.Uid), Minter.Address));
                await Mine(booking);
                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(txid, row.SettledTxid);
                Assert.Equal(Minter.Address, row.Requester);
                Assert.Equal(row.Ref, BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }

        /// <summary>
        /// A booking's debit keeps the vault's smallest position, as the request's would: one that would leave its requester
        /// holding less than the minimum is refused at admission (so the carry does not send it) and by every block.
        /// </summary>
        [Fact]
        public async Task ABooking_ThatLeavesItsRequesterBelowTheVaultsMinimumPosition_IsRefusedAtAdmissionAndInABlock()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            var gate = Globals.VaultMinimumPositionHeight;
            try
            {
                var (vault, request, txid) = await APaymentForARequestTheRequesterNoLongerAffords();
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                Globals.VaultMinimumPositionHeight = Tip + 1;
                await Mine(Transfer(vault, 0.00035M));                                     // 0.0003 asked, 0.00005 would be left
                var booking = BtcPaymentBooking.Create(request, vault, txid, Vouch(vault, txid, request.Hash, Signers.Take(3)));

                var (ok, why) = await TransactionValidatorService.VerifyTX(booking);
                Assert.False(ok);
                Assert.StartsWith(SameBlockDebitGuard.MinimumPositionPrefix, why);
                Assert.StartsWith(SameBlockDebitGuard.MinimumPositionPrefix, SameBlockDebitGuard.TryRegister(booking, new SameBlockDebitGuard.State { BlockHeight = Tip + 1 }).Reason);

                // Holding enough that nothing or the minimum is left, it is admitted.
                await Mine(Transfer(vault, 0.00005M));
                Assert.True((await TransactionValidatorService.VerifyTX(booking)).Item1);
            }
            finally
            {
                Globals.OrphanedPaymentBookingHeight = prior;
                Globals.VaultMinimumPositionHeight = gate;
            }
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

        /// <summary>A plain VFX payment of everything <paramref name="who"/> holds, less its fee, to the minter.</summary>
        private VfxTx SpendAllVfx(V who)
        {
            var balance = StateData.GetSpecificAccountStateTrei(who.Address)!.Balance;
            var tx = new VfxTx { Timestamp = TimeUtil.GetTime(), FromAddress = who.Address, ToAddress = Minter.Address, Amount = balance, Fee = 0M, Nonce = 0, TransactionType = TransactionType.TX };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Amount = balance - tx.Fee;
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, who.Key, who.Pub);
            return tx;
        }

        /// <summary>The key holders answering over HTTP, each signing its word as the validator at its address.</summary>
        private sealed class Holders : HttpMessageHandler
        {
            public readonly Dictionary<string, V> At = new();
            public int Asked;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref Asked);
                var holder = At[request.RequestUri!.Host];
                var asked = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
                var signature = SignatureService.CreateSignature(BtcPaymentBookingAttest.Message((string)asked["SmartContractUID"]!, (string)asked["Txid"]!, (string)asked["RequestHash"]!), holder.Key, holder.Pub);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, holder.Address, Signature = signature })) };
            }
        }

        /// <summary>
        /// The validator that signed holds the request over the rewind (SignedRequestCarry). Its requester has moved what it
        /// held, so the request is not mined again, and once Bitcoin shows the payment nothing is booked either: the requester
        /// cannot cover it. When the requester holds what it asked for again but can no longer pay the request's fee, the
        /// carry gathers the holders' word, sends a booking, and keeps the request until it stands; the booking is mined from
        /// the mempool, where it is rated. The same below and from CanonicalReadsHeight: the payments it offers to book are
        /// judged on the request's text as the booking carries it, whatever else its requester wrote there. With text the pool
        /// refuses beside its fields the request goes back in up to the age limit; past it the payment is booked at once.
        /// A mempool that takes nothing for now says nothing of the request: nothing is booked for it, and the request stays held.
        /// </summary>
        [Theory]
        [InlineData(false, "", false)]
        [InlineData(true, "", false)]
        [InlineData(true, "/Date(9999999999999999)/", false)]
        [InlineData(true, "/Date(9999999999999999)/", true)]
        public async Task TheCarry_BooksThePaymentOfARequestItCannotPutBack_WithTheHoldersWord(bool canonicalReads, string note, bool aged)
        {
            var priorDates = Globals.DataDatesAsTextHeight;
            var priorVree = Globals.VreeActivationHeight;
            var prior = Globals.OrphanedPaymentBookingHeight;
            var priorReads = Globals.CanonicalReadsHeight;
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
                Globals.CanonicalReadsHeight = canonicalReads ? 1 : long.MaxValue;
                Globals.DataDatesAsTextHeight = 1;
                Globals.VreeActivationHeight = aged ? 1 : priorVree;

                var vault = await StoredChainWithAVaultTheValidatorsHold();
                var slot = await Snapshot();
                var request = RequestTx(vault.Uid, 0.0003M, note, aged ? Globals.MaxTxAgeSeconds + 600 : 0);
                var (mined, whyNot) = await TransactionValidatorService.VerifyTX(request, false, true, false, null, false, Tip + 1, request.Timestamp + 5); // in its block, when it was new
                Assert.True(mined, whyNot);
                await Apply(Tip + 1, request);
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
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
                // The holders are asked through this node's short-request pool to validators, as every FROST peer request is.
                VerifiedXCore.Bitcoin.FROST.FrostPeerHttp.ShortHandlerForTests = holders;

                // Its requester holds nothing on the vault: the carry books nothing, and the payment stays made for nothing.
                Assert.Empty(await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync());
                Assert.Empty(sent);
                Assert.Null(BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);

                // It spends all its VFX, so the request cannot pay its fee and is not mined again, and it holds what the
                // request asks for on the vault again: now the payment is booked.
                await Mine(Transfer(vault.Uid, 0.0004M));
                async Task HeldWhileTheMempoolTakesNothing(bool heldTooLong)
                {
                    var (priorWaiting, asked) = (StoreCheckpoint.MostWaiting, holders.Asked);
                    var rows = DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Carried>(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CollectionName);
                    var row = rows.FindAll().Single(x => x.TxHash == request.Hash);
                    var heldAt = row.HeldAt;
                    if (heldTooLong) row.HeldAt -= VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ReportAfterSeconds + 60;
                    rows.Update(row);
                    try
                    {
                        StoreCheckpoint.MostWaiting = 0;
                        Assert.Empty(await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync());
                        Assert.Empty(await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync());
                    }
                    finally { StoreCheckpoint.MostWaiting = priorWaiting; }
                    row = Assert.Single(rows.FindAll().ToList(), x => x.TxHash == request.Hash);
                    if (!heldTooLong) Assert.StartsWith("The mempool takes nothing for now", row.LastRefusal);
                    if (!heldTooLong) Assert.Equal(asked, holders.Asked);                    // no holder is asked for its word on a booking
                    Assert.Empty(sent);
                    // Past its time the operator is told of it, once, though it is kept.
                    var told = TestStores.TimesInTheErrorLog($"Withdrawal request {request.Hash} (removed with block", heldTooLong ? 1 : 0);
                    Assert.Equal((heldTooLong, heldTooLong ? 1 : 0), (row.Reported, told));
                    row.HeldAt = heldAt;
                    rows.Update(row);
                }
                if (!aged)
                {
                    await HeldWhileTheMempoolTakesNothing(heldTooLong: false);
                    await Mine(SpendAllVfx(_holder));
                }
                await HeldWhileTheMempoolTakesNothing(heldTooLong: true);
                if (!aged)
                {
                    var (requestOk, requestWhy) = await Verify(request, Tip + 1);
                    Assert.False(requestOk);
                    Assert.Contains("balance of this account is less", requestWhy);
                }
                else TransactionData.GetPool().InsertSafe(request);                          // waiting since it was younger

                var put = await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync();
                var booking = Assert.Single(sent);
                Assert.Equal(TransactionType.VBTC_V2_PAYMENT_BOOKED, booking.TransactionType);
                Assert.Equal(new[] { booking.Hash }, put);
                var pooled = TransactionData.GetPool().FindOne(x => x.Hash == booking.Hash)!;
                Assert.NotNull(pooled.TransactionRating);                                    // rated, so this node proposes it too
                Assert.Null(TransactionData.GetPool().FindOne(x => x.Hash == request.Hash));
                // While its booking waits, and once that is mined, the request is not taken beside it.
                async Task NotBesideItsBooking()
                {
                    if (note != "") Assert.StartsWith(TransactionValidatorService.UnreadableDataPrefix, (await TransactionValidatorService.VerifyTX(request)).Item2);
                }
                await NotBesideItsBooking();
                Assert.Contains(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Held(), h => h.TxHash == request.Hash); // held until it stands

                await Mine(pooled);
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                Assert.Equal(txid, Row(request, vault.Uid).SettledTxid);
                TransactionData.GetPool().DeleteManySafe(x => x.Hash == booking.Hash);       // as applying its block does
                await NotBesideItsBooking();
                Assert.Empty(await VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.ResubmitDueAsync());
                Assert.DoesNotContain(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Held(), h => h.TxHash == request.Hash);
            }
            finally
            {
                VerifiedXCore.Bitcoin.FROST.FrostPeerHttp.ShortHandlerForTests = null;
                Globals.NetworkValidators.TryRemove(Signers[3].Address, out _);
                Globals.ValidatorAddress = priorValidator;
                Globals.OrphanedPaymentBookingHeight = prior;
                Globals.CanonicalReadsHeight = priorReads;
                Globals.DataDatesAsTextHeight = priorDates;
                Globals.VreeActivationHeight = priorVree;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.AtNetworkHeight = priorAtHeight;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Broadcast = priorBroadcast;
                VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.SignedFor = priorSignedFor;
            }
        }

        /// <summary>
        /// A booking records the request it books, so it asks the UniqueId question too, at the block's height: from
        /// WithdrawalUniqueIdUnpaddedHeight a booked request whose UniqueId has spaces at an end is refused; below it, as
        /// before, however far the node's own tip is past it.
        /// </summary>
        [Fact]
        public async Task FromTheUnpaddedHeight_ABookingOfARequestWithAPaddedUniqueId_IsRefused_JudgedAtTheBlocksHeight()
        {
            var (priorBooking, priorUnpadded) = (Globals.OrphanedPaymentBookingHeight, Globals.WithdrawalUniqueIdUnpaddedHeight);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                Globals.OrphanedPaymentBookingHeight = Tip + 1;
                var gate = Tip + 2;
                Globals.WithdrawalUniqueIdUnpaddedHeight = gate;
                var request = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.0003M, FeeRate = 10, UniqueId = "padded-" + Guid.NewGuid().ToString("N") + " " });
                var txid = new string('a', 64);
                var booking = BtcPaymentBooking.Create(request, vault.Uid, txid, Vouch(vault.Uid, txid, request.Hash, Signers.Take(3)));
                Globals.LastBlock = new VfxBlock { Height = gate + 50, Hash = Globals.LastBlock.Hash, Timestamp = Globals.LastBlock.Timestamp }; // the tip is past it

                var (_, below) = await Verify(booking, gate - 1);
                Assert.DoesNotContain("no spaces at either end", below);
                var (ok, why) = await Verify(booking, gate);
                Assert.False(ok);
                Assert.Contains("no spaces at either end", why);
            }
            finally { (Globals.OrphanedPaymentBookingHeight, Globals.WithdrawalUniqueIdUnpaddedHeight) = (priorBooking, priorUnpadded); }
        }
    }
}
