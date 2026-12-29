using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// While a reserve's recovery goes on from block to block (Globals.BlockWriteLimitHeight) the reserve is frozen: what has not moved yet
    /// is out of reach of who holds its key, by the wallet, sent raw and in a block, and nobody hands it another contract.
    /// </summary>
    public partial class FundLoss03_ReserveRecoverTests
    {
        private const string BeingRecovered = "is being recovered";

        private static async Task<string?> Refusal(Transaction tx, long height)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height);
            return ok ? null : why;
        }

        /// <summary>A reserve the wallet made, with <paramref name="contracts"/> contracts and 50 VFX, and the keys of both its addresses.</summary>
        private static ReserveAccount.ReserveAccountInfo AWalletsReserve(string password, int contracts)
        {
            var info = ReserveAccount.CreateNewReserveAccount(password);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = info.Address, Balance = 50M, Nonce = 0, RecoveryAccount = info.RecoveryAddress });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = info.RecoveryAddress, Balance = 5M, Nonce = 0 });
            SmartContractStateTrei.GetSCST()!.InsertBulkSafe(Enumerable.Range(0, contracts).Select(i => new SmartContractStateTrei { SmartContractUID = $"{i:x32}:1700000000", OwnerAddress = info.Address, ContractData = "x", Nonce = 0 }).ToList());
            return info;
        }

        private static Transaction SignedBy(string privateKeyHex, string from, string to, TransactionType type, decimal amount, object? data = null)
        {
            var key = new PrivateKey("secp256k1", BigInteger.Parse(privateKeyHex.StartsWith('0') ? privateKeyHex : "0" + privateKeyHex, System.Globalization.NumberStyles.AllowHexSpecifier));
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from, ToAddress = to, Amount = amount.ToNormalizeDecimal(), Fee = 0M, Nonce = AccountStateTrei.GetNextNonce(from), TransactionType = type,
                UnlockTime = from.StartsWith("xRBX") ? TimeUtil.GetReserveTime(24) : null, Data = data as string ?? (data == null ? null : JsonConvert.SerializeObject(data)),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, key, "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
            return tx;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhileItsRecoveryGoesOn_AReserveSendsNothing_ByTheWallet_Raw_OrInABlock(bool rule) => await AtTheOverflowHeight(true, async height =>
        {
            const string password = "a password for this";
            var prior = (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.IsChainSynced);
            try
            {
                Globals.BlockWriteLimitHeight = rule ? height : long.MaxValue;
                Globals.ReserveRecoverReadsEveryRowHeight = Math.Min(Globals.ReserveRecoverReadsEveryRowHeight, height);
                Globals.IsChainSynced = true;
                var info = AWalletsReserve(password, 300);
                await Apply(await TheWalletsRecover(info.RestoreCode, info.Address, password), height);
                Globals.LastBlock = new Block { Height = height, Timestamp = TimeUtil.GetTime() };
                Assert.Equal(rule, ReserveRecovery.OpenOf(info.Address) != null);
                TransactionData.GetPool().DeleteAllSafe();

                // VFX that came to it after it was recovered; what is left of its contracts.
                Fund(info.Address);
                var payee = AccountData.GetHumanAddress(NewKey().Pub);
                var last = $"{299:x32}:1700000000";
                Assert.Equal(rule ? info.Address : info.RecoveryAddress, SmartContractStateTrei.GetSmartContractState(last)!.OwnerAddress);

                Transaction FromIt(TransactionType type, string to, object? data = null, decimal amount = 0M) => SignedBy(info.PrivateKey, info.Address, to, type, amount, data);
                var payment = FromIt(TransactionType.TX, payee, amount: 1M);
                var all = new[]
                {
                    payment, FromIt(TransactionType.NFT_TX, payee, new[] { new { Function = "Transfer()", ContractUID = last, ToAddress = payee, Data = "x", Locators = "NA", MD5List = "NA" } }),
                    FromIt(TransactionType.VBTC_V2_TRANSFER, payee, new { Function = "TransferVBTCV2()", ContractUID = last, FromAddress = info.Address, ToAddress = payee, Amount = 0.1M }),
                    FromIt(TransactionType.RESERVE, "Reserve_Base", new { Function = "CallBack()", Hash = new string('a', 64) }), FromIt(TransactionType.ADNR, "Adnr_Base", new { Function = "AdnrCreate()", Name = "aname" }),
                    FromIt(TransactionType.RESERVE, "Reserve_Base", new { Function = "Recover()", RecoveryAddress = info.RecoveryAddress, RecoverySigScript = "s", SignatureTime = TimeUtil.GetTime() }),
                };
                foreach (var tx in all)
                    if (rule) Assert.Contains(BeingRecovered, await Refusal(tx, height + 1));
                    else Assert.DoesNotContain(BeingRecovered, await Refusal(tx, height + 1) ?? "");
                if (!rule) Assert.Null(await Refusal(payment, height + 1));

                // By the wallet, whose own record knows the balance, and raw.
                var ofTheWallet = ReserveAccount.GetReserveAccountSingle(info.Address);
                ofTheWallet!.AvailableBalance = 10M;
                ReserveAccount.GetReserveAccountsDb()!.UpdateSafe(ofTheWallet);
                var wallet = JObject.Parse(await new VerifiedXCore.Controllers.RSV1Controller().SendReserveTransaction(JsonConvert.SerializeObject(new { FromAddress = info.Address, ToAddress = payee, Amount = 1M, DecryptPassword = password, UnlockDelayHours = 0 })));
                if (rule) Assert.Contains(BeingRecovered, (string?)wallet["Message"]);
                else Assert.DoesNotContain(BeingRecovered, (string?)wallet["Message"]);
                Assert.Equal(!rule, TransactionData.GetPool().Exists(t => t.FromAddress == info.Address));
                TransactionData.GetPool().DeleteAllSafe();
                var raw = JObject.Parse(await new VerifiedXCore.Controllers.TXV1Controller().SendRawTransaction(JsonConvert.SerializeObject(payment)));
                Assert.Equal(rule ? "Fail" : "Success", (string?)raw["Result"]);
                Assert.Equal(!rule, TransactionData.GetPool().Exists(t => t.Hash == payment.Hash));
                if (!rule) return;

                // Once all of it has moved the reserve is a reserve again, and can be recovered again.
                var at = height;
                while (ReserveRecovery.OpenOf(info.Address) != null) Assert.True(await StateData.UpdateTreis(new Block { Height = ++at, StateRoot = "root", Transactions = new List<Transaction>() }));
                Assert.InRange(at, height + 1, height + 3);
                Assert.Equal(info.RecoveryAddress, SmartContractStateTrei.GetSmartContractState(last)!.OwnerAddress);
                Assert.Null(await Refusal(payment, at + 1));
                Globals.LastBlock = new Block { Height = at, Timestamp = TimeUtil.GetTime() };
                await Apply(await TheWalletsRecover(info.RestoreCode, info.Address, password), at + 1);
                Assert.Equal(0M, Row(info.Address).Balance);
            }
            finally { (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.IsChainSynced) = prior; TransactionData.GetPool().DeleteAllSafe(); }
        });

        /// <summary>What anybody can send it: VFX, which stays for another Recover(). Not a contract, by any call that hands one over, or the recovery would come to no end.</summary>
        [Fact]
        public async Task NobodyHandsAReserveBeingRecovered_AnotherContract() => await AtTheOverflowHeight(true, async height =>
        {
            const string password = "a password for this";
            var prior = (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight);
            try
            {
                (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight) = (height, Math.Min(Globals.ReserveRecoverReadsEveryRowHeight, height));
                var info = AWalletsReserve(password, 300);
                var (other, otherPub) = NewKey();
                var sender = AccountData.GetHumanAddress(otherPub);
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = sender, Balance = 5M, Nonce = 0 });
                var hex = Convert.ToHexString(other.toString()).ToLowerInvariant();
                var contract = $"{new string('f', 32)}:1700000000";
                var handing = new[]
                {
                    SignedBy(hex, sender, info.Address, TransactionType.NFT_TX, 0M, new[] { new { Function = "Transfer()", ContractUID = contract, ToAddress = info.Address, Data = "x", Locators = "NA", MD5List = "NA" } }),
                    SignedBy(hex, sender, info.Address, TransactionType.SC_TX, 0M, new[] { new { Function = "Transfer()", ContractUID = contract, ToAddress = info.Address, Data = "x", Locators = "NA", MD5List = "NA" } }),
                    // A token's owner change is applied by the address its call names.
                    SignedBy(hex, sender, "Token_Base", TransactionType.FTKN_TX, 0M, new[] { new { Function = "TokenContractOwnerChange()", ContractUID = contract, FromAddress = sender, ToAddress = info.Address } }),
                    SignedBy(hex, sender, "Token_Base", TransactionType.TKNZ_TX, 0M, new { Function = "TokenContractOwnerChange()", ContractUID = contract, FromAddress = sender, ToAddress = info.Address }),
                };
                foreach (var tx in handing) Assert.DoesNotContain(BeingRecovered, await Refusal(tx, height) ?? "");
                await Apply(await TheWalletsRecover(info.RestoreCode, info.Address, password), height);
                Assert.NotNull(ReserveRecovery.OpenOf(info.Address));
                foreach (var tx in handing) Assert.Contains(BeingRecovered, await Refusal(tx, height + 1));
                Assert.Null(await Refusal(SignedBy(hex, sender, info.Address, TransactionType.TX, 1M), height + 1));
                Assert.Null(await Refusal(SignedBy(hex, sender, info.RecoveryAddress, TransactionType.TX, 1M), height + 1));
            }
            finally { (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight) = prior; TransactionData.GetPool().DeleteAllSafe(); }
        });
    }
}
