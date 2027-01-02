using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What stays on a reserve and why, as its owner is told before a Recover() and after it, with signed transactions sent by the wallet
    /// and sent raw by somebody whose reserve is not in this wallet; and the Recover() after that, which a little VFX pays for.
    /// </summary>
    public partial class FundLoss03_ReserveRecoverTests
    {
        private const string Words = "a password for this";

        /// <summary>A reserve and its recovery address, and how a Recover() of it gets to the chain: by this wallet, or raw.</summary>
        private sealed class AReserve
        {
            public ReserveAccount.ReserveAccountInfo Info = null!;
            public bool Raw;
            public long Height;
            public string Address => Info.Address;
            /// <summary>Runs once a block is judged, before it is applied.</summary>
            public Func<Block, Task>? BeforeTheApply;

            /// <summary>The Recover() the owner sends, as it waits in the pool.</summary>
            public async Task<Transaction> Sends(string? take = null, string? leave = null)
            {
                if (!Raw) return await TheWalletsRecover(Info.RestoreCode, Address, Words, take, leave);
                // What to name, the preview says; signed with the two keys outside this node, and sent to it raw.
                var named = (await Previewed(Address, take, leave))["Tokens"] is JObject tokens
                    ? new RecoveryTokens(tokens["Take"]!.ToObject<string[]>()!, tokens["Leave"]!.ToObject<string[]>()!) : null;
                var at = TimeUtil.GetTime();
                var signed = SignedBy(Info.RecoveryPrivateKey, Info.RecoveryAddress, "-", TransactionType.TX, 0M);           // (for the key's public half)
                var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1", System.Numerics.BigInteger.Parse("0" + Info.RecoveryPrivateKey, System.Globalization.NumberStyles.AllowHexSpecifier));
                var sig = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(at, Info.RecoveryAddress, Address, named), key, "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
                Assert.NotNull(signed.Signature);
                var tx = SignedBy(Info.PrivateKey, Address, "Reserve_Base", TransactionType.RESERVE, 0M, named == null
                    ? new { Function = "Recover()", RecoveryAddress = Info.RecoveryAddress, RecoverySigScript = sig, SignatureTime = at }
                    : new { Function = "Recover()", RecoveryAddress = Info.RecoveryAddress, RecoverySigScript = sig, SignatureTime = at, Tokens = new { named.Take, named.Leave } });
                var answer = await SentRaw(tx);
                Assert.True((string?)answer["Result"] == "Success", (string?)answer["Message"]);
                return TransactionData.GetPool().FindOne(t => t.Hash == tx.Hash);
            }

            /// <summary>The next block, judged, applied and stored.</summary>
            public Task Mined(params Transaction[] txs) => MinedAt(TimeUtil.GetTime(), txs);

            /// <summary>The same with a time of its own: a block comes to this node some seconds after it was made.</summary>
            public async Task MinedAt(long time, params Transaction[] txs)
            {
                foreach (var tx in txs)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Height);
                    Assert.True(ok, why);
                    tx.Height = Height;
                }
                var block = new Block { Height = Height, Hash = $"b{Height}", PrevHash = $"b{Height - 1}", StateRoot = "root", Timestamp = time, Transactions = txs.ToList() };
                if (BeforeTheApply is { } between) await between(block);
                Assert.True(await StateData.UpdateTreis(block));
                BlockchainData.GetBlocks().InsertSafe(block);
                Globals.LastBlock = block;
                TransactionData.GetPool().DeleteAllSafe();
                Height++;
            }

            public async Task ToTheEnd() { for (var i = 0; ReserveRecovery.OpenOf(Address) != null; i++) { Assert.InRange(i, 0, 5); await Mined(); } }
        }

        /// <summary>Sent as a wallet of its own does: Data as the JSON it is. A peer takes it: a Recover() no peer took is not answered as sent.</summary>
        private static async Task<JObject> SentRaw(Transaction tx)
        {
            using var peers = new PeersTakeEverySend();
            var body = JObject.Parse(JsonConvert.SerializeObject(tx));
            if (tx.Data != null) body["Data"] = JToken.Parse(tx.Data);
            return JObject.Parse(await new TXV1Controller().SendRawTransaction(body));
        }

        private static async Task<JObject> Previewed(string reserve, string? take = null, string? leave = null)
        {
            var answer = JObject.Parse(await new RSV1Controller().GetRecoveryPreview(reserve, take, leave));
            Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
            return answer;
        }

        private static async Task<JObject> ReceiptOf(string hashOrAddress)
        {
            var answer = JObject.Parse(await new RSV1Controller().GetRecoveryReceipt(hashOrAddress));
            Assert.True((bool)answer["Success"]!, (string?)answer["Message"]);
            return answer;
        }

        private static string[] NotMoved(JObject answer) => answer["NotMoved"]!.Select(i => $"{i["Kind"]}|{i["Id"]}|{(decimal?)i["Amount"] ?? 0M}|{i["Outcome"]}|{i["Reason"]}").OrderBy(i => i, StringComparer.Ordinal).ToArray();
        private static string[] Steps(JObject answer) => answer["NextSteps"]!.Select(s => (string)s!).ToArray();

        /// <summary>A reserve with 50 VFX, an NFT, a token contract and vBTC, at the heights from which a recovery takes several blocks.</summary>
        private static async Task WithAReserve(bool raw, Func<AReserve, Task> run, bool recoveryHasARow = false) => await AtTheOverflowHeight(true, async height =>
        {
            var prior = (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.VaultLedgerHeight, Globals.CanonicalInputHeight, Globals.IsChainSynced);
            try
            {
                (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.VaultLedgerHeight, Globals.CanonicalInputHeight, Globals.IsChainSynced) =
                    (height, Math.Min(Globals.ReserveRecoverReadsEveryRowHeight, height), height - 1, Math.Min(Globals.CanonicalInputHeight, height), true);
                TransactionData.GetPool().DeleteAllSafe();
                var reserve = new AReserve { Info = ReserveAccount.CreateNewReserveAccount(Words), Raw = raw, Height = height };
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve.Address, Balance = 50M, Nonce = 0, RecoveryAccount = reserve.Info.RecoveryAddress });
                if (recoveryHasARow) StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve.Info.RecoveryAddress, Balance = 5M, Nonce = 0 });
                OwnedByTheReserve(reserve.Address);
                VaultLedgerStore.MoveAll(height - 1);
                for (var i = 0; raw && ReserveAccount.GetReserveAccountsDb()!.DeleteManySafe(a => a.Address == reserve.Address) == 0; i++) { Assert.InRange(i, 0, 200); await Task.Delay(20); }
                Assert.Equal(raw, ReserveAccount.GetReserveAccountSingle(reserve.Address) == null);
                await run(reserve);
            }
            finally { (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.VaultLedgerHeight, Globals.CanonicalInputHeight, Globals.IsChainSynced) = prior; TransactionData.GetPool().DeleteAllSafe(); }
        });

        /// <summary>Nothing stays: the preview says so, and the receipt once the last block is in. The address alone is asked for, or the hash.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WithNothingLeftBehind_TheReceiptIsComplete(bool raw) => await WithAReserve(raw, async reserve =>
        {
            var preview = await Previewed(reserve.Address);
            Assert.Equal((true, 50M, 0, 0), ((bool)preview["CanSend"]!, (decimal)preview["VfxMoves"]!, NotMoved(preview).Length, Steps(preview).Length));
            Assert.Equal(new[] { "Contract", "TokenOwnership", "Vbtc", "Vfx" }, preview["Moved"]!.Select(i => (string)i["Kind"]!).OrderBy(k => k));

            var recover = await reserve.Sends();
            Assert.Equal("NotInBlock", (string?)(await ReceiptOf(recover.Hash))["Status"]);
            Assert.Equal("NotInBlock", (string?)(await ReceiptOf(reserve.Address))["Status"]);
            await reserve.Mined(recover);
            Assert.Equal("InProgress", (string?)(await ReceiptOf(reserve.Address))["Status"]);
            // The look-up by hash says the same of it, apart from its block.
            var at = reserve.Height - 1;
            async Task<(string?, long?, string?, string?)> LookedUp()
            {
                var answer = JObject.Parse(await new TXV1Controller().GetTransactionStatus(recover.Hash, at));
                return ((string?)answer["Status"], (long?)answer["Height"], (string?)answer["Outcome"]!["Kind"], (string?)answer["Outcome"]!["Status"]);
            }
            Assert.Equal(("InBlock", at, "Recovery", "InProgress"), await LookedUp());
            Assert.False((bool)(await Previewed(reserve.Address))["CanSend"]!);
            await reserve.ToTheEnd();
            Assert.Equal(("InBlock", at, "Recovery", "Complete"), await LookedUp());
            var receipt = await ReceiptOf(recover.Hash);
            Assert.Equal(("Complete", 50M - recover.Fee, 4), ((string?)receipt["Status"], (decimal)receipt["VfxMoved"]!, receipt["Moved"]!.Count()));
            Assert.Empty(NotMoved(receipt));
        }, recoveryHasARow: true);

        /// <summary>
        /// A token whose sum would be too large, and tokens that find no room: named before, and after, each with its reason and what to do.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatStays_IsSaidBeforeAndAfter_WithTheReason(bool raw) => await WithAReserve(raw, async reserve =>
        {
            Fill(LedgerIntegrityRules.MaxTokenAccounts - 2, reserve.Address, reserve.Info.RecoveryAddress, "a1:1", "a2:1", "a3:1", "big:1");
            var recovery = Row(reserve.Info.RecoveryAddress);
            recovery.TokenAccounts!.Add(Entry("big:1", decimal.MaxValue));
            StateData.GetAccountStateTrei().UpdateSafe(recovery);

            // One place, which the wallet gives to the reserve's oldest token; none of the address's own is stuck, so none gives way.
            var expected = new[] { "Token|a2:1|5|Stayed|RecoveryAddressFull", "Token|a3:1|5|Stayed|RecoveryAddressFull", "Token|big:1|5|Stayed|SumTooLarge" };
            var preview = await Previewed(reserve.Address);
            Assert.Equal(expected, NotMoved(preview));
            var recover = await reserve.Sends();
            await reserve.Mined(recover);
            await reserve.ToTheEnd();
            var receipt = await ReceiptOf(recover.Hash);
            Assert.Equal(("CompleteSomeStayed", true), ((string?)receipt["Status"], (bool)receipt["IsListComplete"]!));
            Assert.Equal(expected, NotMoved(receipt));
            Assert.Equal((5M, 5M, 5M), (Of(Row(reserve.Address), "a2:1"), Of(Row(reserve.Address), "a3:1"), Of(Row(reserve.Address), "big:1")));
            Assert.All(receipt["NotMoved"]!, i => Assert.False(string.IsNullOrEmpty((string?)i["Why"])));
            foreach (var steps in new[] { Steps(preview), Steps(receipt) })
            {
                Assert.Contains(steps, s => s.Contains("up to 100 each way"));
                Assert.Contains(steps, s => s.Contains("while that address holds so much of it"));
                Assert.Contains("send 0.01 VFX to the reserve", steps[^1]);
            }
        });

        /// <summary>The room that is there when the preview is asked for is gone when the block takes the Recover(): the receipt says what the block did.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RoomThatGoesBetweenThePreviewAndTheBlock_IsInTheReceipt(bool raw) => await WithAReserve(raw, async reserve =>
        {
            Fill(LedgerIntegrityRules.MaxTokenAccounts - 1, reserve.Address, reserve.Info.RecoveryAddress, "a1:1");
            Assert.Empty(NotMoved(await Previewed(reserve.Address)));
            var recover = await reserve.Sends();
            var recovery = Row(reserve.Info.RecoveryAddress);
            recovery.TokenAccounts!.Add(Entry("dust:1", 1M));
            StateData.GetAccountStateTrei().UpdateSafe(recovery);
            await reserve.Mined(recover);
            await reserve.ToTheEnd();
            var receipt = await ReceiptOf(reserve.Address);
            Assert.Equal("CompleteSomeStayed", (string?)receipt["Status"]);
            Assert.Equal(new[] { "Token|a1:1|5|Stayed|RecoveryAddressFull" }, NotMoved(receipt));
        });

        /// <summary>
        /// The steps the receipt gives, followed: with no VFX the second Recover() is refused; with the 0.01 VFX it asks for, the owner names
        /// which tokens change places, and what had stayed comes. Who has the reserve's key alone can send none of the 0.01 on.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASecondRecover_IsRefusedWithoutVfx_WorksWith001_AndTheReservesKeyAloneCannotSpendIt(bool raw) => await WithAReserve(raw, async reserve =>
        {
            var priorCost = Globals.CallBackCostHeight;
            Globals.CallBackCostHeight = reserve.Height;
            try
            {
                Fill(reserve.Address, reserve.Info.RecoveryAddress, "a1:1", "a2:1");
                var first = await reserve.Sends();
                await reserve.Mined(first);
                await reserve.ToTheEnd();
                Assert.Equal(new[] { "Token|a1:1|5|Stayed|RecoveryAddressFull", "Token|a2:1|5|Stayed|RecoveryAddressFull" }, NotMoved(await ReceiptOf(first.Hash)));
                Assert.Equal(0M, Row(reserve.Address).Balance);

                var empty = await Previewed(reserve.Address);
                Assert.False((bool)empty["CanSend"]!);
                Assert.Contains("Send 0.01 VFX to it first", (string?)empty["WhyNot"]);
                // Refused by the wallet, or sent raw; and by a block.
                var byTheWallet = JObject.Parse(await new RSV1Controller().RecoverReserveAccountTx(new() { RestoreCode = reserve.Info.RestoreCode, Address = reserve.Address, Password = Words }));
                Assert.False((bool)byTheWallet["Success"]!);
                Transaction Keyed(TransactionType type, string to, object? data, decimal amount = 0M) => SignedBy(reserve.Info.PrivateKey, reserve.Address, to, type, amount, data);
                await Assert.ThrowsAnyAsync<Exception>(() => reserve.Sends());
                Assert.Empty(TransactionData.GetPool().FindAll());

                var row = Row(reserve.Address);
                row.Balance = 0.01M;
                StateData.GetAccountStateTrei().UpdateSafe(row);

                // The reserve's key alone: a payment, a contract's or vBTC's transfer, a call-back (which would cost a fee), a new registration, a Recover() with no recovery signature.
                var payee = AccountData.GetHumanAddress(NewKey().Pub);
                var waiting = new string('a', 64);
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(new ReserveTransactions { Id = Guid.NewGuid(), Hash = waiting, FromAddress = reserve.Address, ToAddress = payee, Amount = 0M, Height = 1,
                    Nonce = 0, Data = "[]", Signature = "s", ConfirmTimestamp = TimeUtil.GetTime() + 86_400, UnlockTime = TimeUtil.GetTime() + 86_400, TransactionType = TransactionType.NFT_TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending });
                foreach (var spend in new[]
                {
                    Keyed(TransactionType.TX, payee, null, 0.001M), Keyed(TransactionType.TX, reserve.Info.RecoveryAddress, null, 0.001M),
                    Keyed(TransactionType.NFT_TX, payee, new[] { new { Function = "Transfer()", ContractUID = Nft, ToAddress = payee, Data = "x", Locators = "NA", MD5List = "NA" } }),
                    Keyed(TransactionType.VBTC_V2_TRANSFER, payee, new { Function = "TransferVBTCV2()", ContractUID = Vault, FromAddress = reserve.Address, ToAddress = payee, Amount = 0.001M }),
                    Keyed(TransactionType.RESERVE, "Reserve_Base", new { Function = "CallBack()", Hash = waiting }),
                    Keyed(TransactionType.RESERVE, "Reserve_Base", new { Function = "Register()", RecoveryAddress = payee }, 4M),
                    Keyed(TransactionType.RESERVE, "Reserve_Base", new { Function = "Recover()", RecoveryAddress = reserve.Info.RecoveryAddress, RecoverySigScript = "s.s", SignatureTime = TimeUtil.GetTime() }),
                })
                {
                    Assert.NotNull(await Refusal(spend, reserve.Height));
                    Assert.Equal("Fail", (string?)(await SentRaw(spend))["Result"]);
                }
                Assert.Empty(TransactionData.GetPool().FindAll());
                ReserveTransactions.GetReserveTransactionsDb()!.DeleteManySafe(r => r.Hash == waiting);

                // Its owner, with the names the receipt asks for.
                var names = (Take: "a2:1,a1:1", Leave: $"{Dust(3)},{Dust(4)}");
                var preview = await Previewed(reserve.Address, names.Take, names.Leave);
                Assert.True((bool)preview["CanSend"]!, (string?)preview["WhyNot"]);
                var gaveWay = new[] { $"Token|{Dust(3)}|4|ToReserve|", $"Token|{Dust(4)}|5|ToReserve|" };
                Assert.Equal(gaveWay, NotMoved(preview));
                var second = await reserve.Sends(names.Take, names.Leave);
                await reserve.Mined(second);
                // While it goes on, the first one's receipt does not send the owner into a refusal: the reserve is frozen, whichever is asked for.
                var earlier = await ReceiptOf(first.Hash);
                Assert.Equal(("CompleteSomeStayed", true), ((string?)earlier["Status"], (bool)earlier["IsReserveFrozen"]!));
                Assert.Contains("Another recovery of the reserve goes on", (string?)earlier["Message"]);
                Assert.StartsWith("Wait until the recovery that goes on is complete", Steps(earlier)[0]);
                await reserve.ToTheEnd();
                earlier = await ReceiptOf(first.Hash);
                Assert.False((bool)earlier["IsReserveFrozen"]!);
                Assert.DoesNotContain("Another recovery", (string?)earlier["Message"]);
                Assert.DoesNotContain(Steps(earlier), s => s.StartsWith("Wait until"));
                var receipt = await ReceiptOf(reserve.Address);
                Assert.Equal((second.Hash, "CompleteSomeStayed"), ((string?)receipt["Hash"], (string?)receipt["Status"]));
                Assert.Equal(gaveWay, NotMoved(receipt));
                Assert.Equal((5M, 5M, 0M), (Of(Row(reserve.Info.RecoveryAddress), "a1:1"), Of(Row(reserve.Info.RecoveryAddress), "a2:1"), Row(reserve.Address).Balance));
                Assert.Equal(new[] { first.Hash }, receipt["Others"]!.Select(o => (string)o["Hash"]!));
                Assert.Equal(2, NotMoved(await ReceiptOf(first.Hash)).Length);                                           // the first one's stands as it was
            }
            finally { Globals.CallBackCostHeight = priorCost; }
        });

        /// <summary>A Recover() that no block took while its signature was valid is said to be dead, and does not hide the one that was.</summary>
        [Fact]
        public async Task ARecoverNoBlockTook_IsSaidToBeDead_AndAnotherOnesReceiptComesFirst() => await WithAReserve(true, async reserve =>
        {
            var lost = await reserve.Sends();
            TransactionData.GetPool().DeleteAllSafe();
            Assert.Contains("is not in a block yet", (string?)(await ReceiptOf(lost.Hash))["Message"]);
            var now = Globals.LastBlock;
            Globals.LastBlock = new Block { Height = now.Height, Hash = now.Hash, Timestamp = lost.Timestamp + 1_000 };
            Assert.Contains("no block took it", (string?)(await ReceiptOf(lost.Hash))["Message"]);
            Globals.LastBlock = now;
            await Task.Delay(1_100);                                                                                          // another second, another signature
            var taken = await reserve.Sends();
            Assert.NotEqual(lost.Hash, taken.Hash);
            await reserve.Mined(taken);
            await reserve.ToTheEnd();
            Assert.Equal(new[] { lost.Hash, taken.Hash }.OrderBy(h => h), RecoveryReceipt.OfReserve(reserve.Address).Select(r => r.Id).OrderBy(h => h));
            Globals.LastBlock = new Block { Height = Globals.LastBlock.Height, Hash = Globals.LastBlock.Hash, Timestamp = lost.Timestamp + 1_000 };
            Assert.Equal((taken.Hash, "Complete"), ((string?)(await ReceiptOf(reserve.Address))["Hash"], (string?)(await ReceiptOf(reserve.Address))["Status"]));
        });

        /// <summary>Somebody hands a domain name to the reserve: the transaction, in no block yet.</summary>
        private static Transaction HandsOverAName(AReserve reserve, string name)
        {
            var (key, pub) = NewKey();
            var holder = AccountData.GetHumanAddress(pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = holder, Balance = 100M, Nonce = 0 });
            Adnr.GetAdnr()!.InsertSafe(new Adnr { Address = holder, Name = name, TxHash = "h", Timestamp = TimeUtil.GetTime() });
            return SignedBy(key.secret.ToString("x"), holder, reserve.Address, TransactionType.ADNR, Globals.ADNRRequiredRBX, new { Function = "AdnrTransfer()" });
        }

        /// <summary>The same, in the next block.</summary>
        private static async Task HandedAName(AReserve reserve, string name)
        {
            await reserve.Mined(HandsOverAName(reserve, name));
            Assert.Equal(reserve.Address, Adnr.GetAdnr()!.FindAll().Single(n => n.Name == name).Address);
        }

        /// <summary>A name that is handed to the reserve after a recovery is no part of it: its receipt stays as it was, and the next preview lists the name.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANameHandedOverLater_ChangesNoReceipt(bool raw) => await WithAReserve(raw, async reserve =>
        {
            var recover = await reserve.Sends();
            await reserve.Mined(recover);
            await reserve.ToTheEnd();
            var before = await ReceiptOf(recover.Hash);
            Assert.Equal("Complete", (string?)before["Status"]);
            await HandedAName(reserve, "later.vfx");
            Assert.Equal(before.ToString(), (await ReceiptOf(recover.Hash)).ToString());
            Assert.Equal(new[] { "DomainName|later.vfx|0|Stayed|NeverMoves" }, NotMoved(await Previewed(reserve.Address)));
        });

        /// <summary>A name that is handed over in the Recover()'s own block, before it or after it, is on the reserve when that block ends, and its receipt says so.</summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ANameHandedOverInTheSameBlock_IsInTheReceipt(bool raw, bool nameFirst) => await WithAReserve(raw, async reserve =>
        {
            var recover = await reserve.Sends();
            var handed = HandsOverAName(reserve, "same.vfx");
            await reserve.Mined(nameFirst ? new[] { handed, recover } : new[] { recover, handed });
            await reserve.ToTheEnd();
            var receipt = await ReceiptOf(recover.Hash);
            Assert.Equal("CompleteSomeStayed", (string?)receipt["Status"]);
            Assert.Equal(new[] { "DomainName|same.vfx|0|Stayed|NeverMoves" }, NotMoved(receipt));
        });

        /// <summary>A name store that this node cannot read costs the receipt alone: the block is applied in full, and all of it moves.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhenTheNamesCannotBeRead_TheBlockIsApplied_AndOnlyTheReceiptIsLost(bool raw) => await WithAReserve(raw, async reserve =>
        {
            var recover = await reserve.Sends();
            var names = DbContext.DB_DNR.GetCollection(DbContext.RSRV_DNR);
            var broken = names.Insert(new LiteDB.BsonDocument { ["Address"] = reserve.Address, ["Name"] = "broken.vfx", ["Timestamp"] = "no number" });
            try
            {
                Assert.ThrowsAny<Exception>(() => StateData.NamesOn(new[] { reserve.Address }));
                await reserve.Mined(recover);                                                                                    // (asserts that it is applied in full)
                await reserve.ToTheEnd();
            }
            finally { names.Delete(broken); }
            Assert.Equal((0M, 50M - recover.Fee, reserve.Info.RecoveryAddress), (Row(reserve.Address).Balance, Row(reserve.Info.RecoveryAddress).Balance, SmartContractStateTrei.GetSmartContractState(Nft)!.OwnerAddress));
            var receipt = await ReceiptOf(reserve.Address);
            Assert.Equal(("Unknown", false), ((string?)receipt["Status"], (bool)receipt["IsListComplete"]!));
        });

        /// <summary>
        /// The preview asks for the fee the Recover() costs: with 0.000001 VFX more than that the owner is told to send it, and a block
        /// takes it; with as little less the preview and the network refuse it. With names in its Data, and without.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task WithVfxForTheFeeAlone_ThePreviewSaysToSend_AndABlockTakesIt(bool raw, bool names) => await WithAReserve(raw, async reserve =>
        {
            string? take = null, leave = null;
            void Holds(decimal vfx) { var row = Row(reserve.Address); row.Balance = vfx; StateData.GetAccountStateTrei().UpdateSafe(row); }
            async Task<bool> CanSend() => (bool)(await Previewed(reserve.Address, take, leave))["CanSend"]!;
            if (names)
            {
                Fill(reserve.Address, reserve.Info.RecoveryAddress, "a1:1", "a2:1");
                (take, leave) = ("a2:1,a1:1", $"{Dust(3)},{Dust(4)}");
            }
            var fee = (await reserve.Sends(take, leave)).Fee;
            Assert.InRange(fee, 0.00001M, 0.00003M);
            TransactionData.GetPool().DeleteAllSafe();

            // (A signature's length differs by a character or two, and what a raw sender writes into the other fields is their own.)
            Holds(fee - 0.000001M);
            Assert.False(await CanSend());
            await Assert.ThrowsAnyAsync<Exception>(() => reserve.Sends(take, leave));
            Assert.Empty(TransactionData.GetPool().FindAll());
            Holds(fee + 0.000001M);
            Assert.True(await CanSend());
            var recover = await reserve.Sends(take, leave);
            await reserve.Mined(recover);
            await reserve.ToTheEnd();
            Assert.Equal((names ? "CompleteSomeStayed" : "Complete", fee + 0.000001M - recover.Fee), ((string?)(await ReceiptOf(recover.Hash))["Status"], (decimal)(await ReceiptOf(recover.Hash))["VfxMoved"]!));
        });

        /// <summary>A domain name that was handed to the reserve stays there for good: it is listed before and after, and nothing is said to be at the recovery address that is not.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANameOnTheReserve_IsListedAsStaying_BeforeAndAfter(bool raw) => await WithAReserve(raw, async reserve =>
        {
            await HandedAName(reserve, "aname.vfx");
            VerifiedXCore.Bitcoin.Models.BitcoinAdnr.GetBitcoinAdnr()!.InsertSafe(new VerifiedXCore.Bitcoin.Models.BitcoinAdnr { BTCAddress = "tb1q", RBXAddress = reserve.Address, Name = "aname.btc", TxHash = "h", Timestamp = TimeUtil.GetTime() });

            var expected = new[] { "DomainName|aname.btc|0|Stayed|NeverMoves", "DomainName|aname.vfx|0|Stayed|NeverMoves" };
            var preview = await Previewed(reserve.Address);
            Assert.Equal(expected, NotMoved(preview));
            var recover = await reserve.Sends();
            await reserve.Mined(recover);
            await reserve.ToTheEnd();
            var receipt = await ReceiptOf(recover.Hash);
            Assert.Equal("CompleteSomeStayed", (string?)receipt["Status"]);
            Assert.Equal(expected, NotMoved(receipt));
            Assert.All(new[] { preview, receipt }, answer => Assert.Contains("nothing to do", Assert.Single(Steps(answer))));
            Assert.Equal(reserve.Address, Adnr.GetAdnr()!.FindAll().Single().Address);
        });

        /// <summary>
        /// A block took the Recover(), and this node did not note what it did: the receipt says that it does not know, never that nothing
        /// moved, whatever nonce the Recover() has. One sent again while it waits, which a peer had brought, is followed from then on.
        /// </summary>
        [Fact]
        public async Task ARecoverWhoseBlockWasNotNoted_IsUnknown_AndOneThatAPeerBroughtIsFollowed() => await WithAReserve(true, async reserve =>
        {
            var kept = DbContext.DB_Reserve.GetCollection<RecoveryReceipt>(RecoveryReceipt.CollectionName);
            await reserve.Sends();
            await Task.Delay(1_100);
            var recover = await reserve.Sends();                                                                              // pressed again: it takes the first one's place, with a later nonce
            Assert.Equal((0, 1), (Row(reserve.Address).Nonce, recover.Nonce));
            kept.DeleteAll();
            Assert.Equal("Success", (string?)(await SentRaw(recover))["Result"]);
            Assert.Equal("NotInBlock", (string?)(await ReceiptOf(recover.Hash))["Status"]);
            var row = RecoveryReceipt.Of(recover.Hash)!;
            Assert.Equal(0, row.NonceBefore);

            kept.DeleteAll();
            await reserve.Mined(recover);
            await reserve.ToTheEnd();
            kept.Insert(row);
            async Task Unknown(string text)
            {
                var receipt = await ReceiptOf(recover.Hash);
                Assert.Equal(("Unknown", true), ((string?)receipt["Status"], ((string?)receipt["Message"])!.Contains(text)));
                Assert.Equal("Unknown", (string?)(await ReceiptOf(reserve.Address))["Status"]);
            }
            Globals.MemBlocks[recover.Hash] = recover.Height;
            try { await Unknown("A block took this Recover()"); }
            finally { Globals.MemBlocks.TryRemove(recover.Hash, out _); }
            Globals.LastBlock = new Block { Height = Globals.LastBlock.Height, Hash = Globals.LastBlock.Hash, Timestamp = recover.Timestamp + 1_000 };
            await Unknown("does not know whether a block took this Recover()");
        });

        /// <summary>Of two sent one after the other, the one a block took is the reserve's latest, while its recovery goes on and after it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OfTwoSentOneAfterTheOther_TheOneABlockTook_IsShownByTheAddress(bool raw) => await WithAReserve(raw, async reserve =>
        {
            var first = await reserve.Sends();
            await Task.Delay(1_100);
            var second = await reserve.Sends();
            Assert.Equal(second.Hash, (string?)(await ReceiptOf(reserve.Address))["Hash"]);
            await reserve.Mined(second);
            var goesOn = await ReceiptOf(reserve.Address);
            Assert.Equal((second.Hash, "InProgress", true), ((string?)goesOn["Hash"], (string?)goesOn["Status"], (bool)goesOn["IsReserveFrozen"]!));
            var other = await ReceiptOf(first.Hash);
            Assert.Equal((true, true), ((bool)other["IsReserveFrozen"]!, ((string?)other["Message"])!.Contains(" A recovery of the reserve goes on")));
            await reserve.ToTheEnd();
            Assert.Equal((second.Hash, "Complete"), ((string?)(await ReceiptOf(reserve.Address))["Hash"], (string?)(await ReceiptOf(reserve.Address))["Status"]));
            Assert.Contains(first.Hash, (await ReceiptOf(reserve.Address))["Others"]!.Select(o => (string)o["Hash"]!));
        });

        /// <summary>
        /// Of two sent one after the other a block takes the first, which was made before the second was signed and comes to this node after
        /// it. By the address the owner is told what the first moved, now and once no block can take the second any more, and that there is a
        /// second while one can; and the second's own receipt says which one a block took, and does not ask for a third.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task OfTwoSentOneAfterTheOther_WhenABlockTakesTheFirst_TheAddressShowsWhatItMoved(bool raw, bool inOneBlock) => await WithAReserve(raw, async reserve =>
        {
            if (inOneBlock) Globals.BlockWriteLimitHeight = long.MaxValue;
            var first = await reserve.Sends();
            await Task.Delay(1_100);
            var second = await reserve.Sends();
            Assert.NotEqual(first.Hash, second.Hash);
            await reserve.MinedAt(first.Timestamp, first);
            await reserve.ToTheEnd();

            async Task<string> TheFirstByTheAddress()
            {
                var receipt = await ReceiptOf(reserve.Address);
                Assert.Equal((first.Hash, "Complete", 50M - first.Fee), ((string?)receipt["Hash"], (string?)receipt["Status"], (decimal?)receipt["VfxMoved"]));
                Assert.Equal(new[] { second.Hash }, receipt["Others"]!.Select(o => (string)o["Hash"]!));
                return (string)receipt["Message"]!;
            }
            async Task TheSecondIs(string status, string text)
            {
                var receipt = await ReceiptOf(second.Hash);
                Assert.Equal((second.Hash, status), ((string?)receipt["Hash"], (string?)receipt["Status"]));
                Assert.Contains(text, (string?)receipt["Message"]);
                Assert.Contains($"Block {reserve.Height - (inOneBlock ? 1 : 2)} took another Recover() of the reserve since ({first.Hash})", (string?)receipt["Message"]);
                if (status == "NotInBlock") Assert.DoesNotContain("end another one", (string?)receipt["Message"]);
            }

            // While a block can still take the second.
            var said = await TheFirstByTheAddress();
            Assert.StartsWith("The recovery is complete.", said);
            Assert.Contains($"({second.Hash}). It is not in a block", said);
            await TheSecondIs("NotInBlock", "is not in a block yet. Nothing has moved by it.");

            // Once none can: the first one's own nonce is no sign that a block took the second.
            Globals.LastBlock = new Block { Height = Globals.LastBlock.Height, Hash = Globals.LastBlock.Hash, Timestamp = second.Timestamp + 1_000 };
            Assert.DoesNotContain(second.Hash, await TheFirstByTheAddress());
            await TheSecondIs("NotInBlock", "no block took it");

            // A block took something more of the reserve's that this node cannot tell: the second, perhaps.
            var row = Row(reserve.Address);
            row.Nonce++;
            StateData.GetAccountStateTrei().UpdateSafe(row);
            Assert.Contains($"({second.Hash}). Whether a block took it", await TheFirstByTheAddress());
            await TheSecondIs("Unknown", "does not know whether a block took this Recover()");

            // A block is known to have taken the second too, and this node did not note it: then that one is the latest.
            Globals.MemBlocks[second.Hash] = reserve.Height - 1;
            try
            {
                var receipt = await ReceiptOf(reserve.Address);
                Assert.Equal((second.Hash, "Unknown"), ((string?)receipt["Hash"], (string?)receipt["Status"]));
                Assert.Contains("did not note what it moved", (string?)receipt["Message"]);
            }
            finally { Globals.MemBlocks.TryRemove(second.Hash, out _); }
        });

        /// <summary>The one a block took was sent through another node, and this node was asked to send a later one: it follows the reserve's from then on.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OfTwoSentThroughTwoNodes_TheOneABlockTook_IsShownByTheAddress(bool inOneBlock) => await WithAReserve(true, async reserve =>
        {
            if (inOneBlock) Globals.BlockWriteLimitHeight = long.MaxValue;
            var elsewhere = await reserve.Sends();
            DbContext.DB_Reserve.GetCollection<RecoveryReceipt>(RecoveryReceipt.CollectionName).DeleteAll();
            await Task.Delay(1_100);
            var here = await reserve.Sends();
            await reserve.MinedAt(elsewhere.Timestamp, elsewhere);
            await reserve.ToTheEnd();
            var receipt = await ReceiptOf(reserve.Address);
            Assert.Equal((elsewhere.Hash, "Complete"), ((string?)receipt["Hash"], (string?)receipt["Status"]));
            Assert.Contains(here.Hash, (string?)receipt["Message"]);
        });

        /// <summary>
        /// Two were sent, and then a block was taken back in which the reserve had called a payment back: its nonce is one less again. A block
        /// then takes the first, which leaves the reserve at the nonce the second was sent at, and the address shows the first all the same. What a
        /// block took of the reserve's besides is no less unknown for it.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task OfTwoSentBeforeARewind_TheOneABlockTook_IsShownByTheAddress(bool raw, bool inOneBlock) => await WithAReserve(raw, async reserve =>
        {
            if (inOneBlock) Globals.BlockWriteLimitHeight = long.MaxValue;
            void Nonce(long nonce) { var row = Row(reserve.Address); row.Nonce = nonce; StateData.GetAccountStateTrei().UpdateSafe(row); }
            Nonce(1);
            var first = await reserve.Sends();
            await Task.Delay(1_100);
            var second = await reserve.Sends();
            RecoveryReceipts.ForgetAbove(reserve.Height - 2);
            Nonce(0);
            await reserve.Mined(first);
            await reserve.ToTheEnd();
            Assert.Equal((1L, 1L), (Row(reserve.Address).Nonce, RecoveryReceipt.Of(second.Hash)!.NonceBefore));
            var receipt = await ReceiptOf(reserve.Address);
            Assert.Equal((first.Hash, "Complete"), ((string?)receipt["Hash"], (string?)receipt["Status"]));
            Assert.Contains($"({second.Hash}). It is not in a block", (string?)receipt["Message"]);
            Assert.Contains($"({first.Hash})", (string?)(await ReceiptOf(second.Hash))["Message"]);
            Globals.LastBlock = new Block { Height = Globals.LastBlock.Height, Hash = Globals.LastBlock.Hash, Timestamp = second.Timestamp + 1_000 };
            Assert.Equal("NotInBlock", (string?)(await ReceiptOf(second.Hash))["Status"]);
            Nonce(2);
            Assert.Equal("Unknown", (string?)(await ReceiptOf(second.Hash))["Status"]);
            Assert.Equal(first.Hash, (string?)(await ReceiptOf(reserve.Address))["Hash"]);
        });

        /// <summary>An old block applied again, whose Recover() is older than those that are kept of another wallet's reserve: nothing of it is kept.</summary>
        [Fact]
        public async Task ARecoverOlderThanThoseKept_LeavesNothingBehind_WhenItsBlockIsAppliedAgain() => await WithAReserve(true, async reserve =>
        {
            var old = await reserve.Sends();
            for (var i = 1; i <= RecoveryReceipt.KeptOfOthers; i++)
                RecoveryReceipt.InBlock($"{i:x64}", reserve.Address, reserve.Info.RecoveryAddress, reserve.Height + 100 + i, "b", signedAt: i, ownReserve: false, nonceAfter: i);
            await reserve.Mined(old);
            await reserve.ToTheEnd();
            Assert.Equal(reserve.Info.RecoveryAddress, SmartContractStateTrei.GetSmartContractState(Nft)!.OwnerAddress);
            Assert.Null(RecoveryReceipt.Of(old.Hash));
            Assert.Empty(RecoveryReceiptPart.Rows().FindAll());
            Assert.Equal(RecoveryReceipt.KeptOfOthers, RecoveryReceipt.OfReserve(reserve.Address).Count);
        });

        /// <summary>
        /// A later one that was sent once the first was complete is the latest, as its owner knows of the first; and the first again when no block
        /// takes it. So it is where the first one's block has a time ahead of this node's clock, as far as a block may have.
        /// </summary>
        [Theory]
        [InlineData(false, false, 0)]
        [InlineData(true, false, 0)]
        [InlineData(false, false, BlockValidatorService.FutureBlockAllowanceSeconds)]
        [InlineData(true, false, BlockValidatorService.FutureBlockAllowanceSeconds)]
        [InlineData(false, true, BlockValidatorService.FutureBlockAllowanceSeconds)]
        [InlineData(true, true, BlockValidatorService.FutureBlockAllowanceSeconds)]
        public async Task OneSentAfterAnotherWasComplete_IsShownByTheAddress(bool raw, bool inOneBlock, int ahead) => await WithAReserve(raw, async reserve =>
        {
            if (inOneBlock) Globals.BlockWriteLimitHeight = long.MaxValue;
            var first = await reserve.Sends();
            await reserve.MinedAt(TimeUtil.GetTime() + ahead, first);
            await reserve.ToTheEnd();
            var row = Row(reserve.Address);
            row.Balance = 0.01M;
            StateData.GetAccountStateTrei().UpdateSafe(row);
            await Task.Delay(1_100);
            var second = await reserve.Sends();
            var receipt = await ReceiptOf(reserve.Address);
            Assert.Equal((second.Hash, "NotInBlock"), ((string?)receipt["Hash"], (string?)receipt["Status"]));
            Assert.DoesNotContain(first.Hash, (string?)receipt["Message"]);
            Globals.LastBlock = new Block { Height = Globals.LastBlock.Height, Hash = Globals.LastBlock.Hash, Timestamp = second.Timestamp + 1_000 };
            receipt = await ReceiptOf(reserve.Address);
            Assert.Equal((first.Hash, "Complete"), ((string?)receipt["Hash"], (string?)receipt["Status"]));
            Assert.Contains("Send another one.", (string?)(await ReceiptOf(second.Hash))["Message"]);

            // A block took one more of the reserve's: the first is no explanation of it, as the second was sent after it.
            row = Row(reserve.Address);
            row.Nonce++;
            StateData.GetAccountStateTrei().UpdateSafe(row);
            receipt = await ReceiptOf(second.Hash);
            Assert.Equal("Unknown", (string?)receipt["Status"]);
            Assert.DoesNotContain(first.Hash, (string?)receipt["Message"]);
        });

        /// <summary>
        /// A block's transactions are known as mined a moment before it is applied. A receipt asked for in between waits for the apply, by the
        /// hash and by the address; it does not say that this node failed to note what the block did. Where the apply failed, it does.
        /// </summary>
        [Fact]
        public async Task BetweenABlockAndItsApply_AReceiptWaits() => await WithAReserve(true, async reserve =>
        {
            await reserve.Mined();
            var recover = await reserve.Sends();
            var asked = Array.Empty<Task<string>>();
            reserve.BeforeTheApply = async block =>
            {
                BlockValidatorService.UpdateMemBlocks(block);
                asked = new[] { recover.Hash, reserve.Address }.Select(of => Task.Run(() => new RSV1Controller().GetRecoveryReceipt(of))).ToArray();
                await Task.Delay(300);
                Assert.All(asked, a => Assert.False(a.IsCompleted));
            };
            try
            {
                await reserve.Mined(recover);
                reserve.BeforeTheApply = null;
                Assert.Equal(2, asked.Length);
                Assert.All(await Task.WhenAll(asked), answer => Assert.Equal((recover.Hash, "InProgress"), ((string?)JObject.Parse(answer)["Hash"], (string?)JObject.Parse(answer)["Status"])));

                var next = reserve.Height;
                RecoveryReceipt.ForgetAbove(0);                                                                                  // its block was not noted
                Globals.MemBlocks[recover.Hash] = next;
                Assert.Contains("Ask again in a moment", await new RSV1Controller().GetRecoveryReceipt(recover.Hash));
                StateTreiStatusService.SetIncompleteApply("a write of that block failed");
                try { Assert.Contains("did not note what it moved", (string?)(await ReceiptOf(recover.Hash))["Message"]); }
                finally { StateTreiStatusService.SetSynced(next - 1); }
            }
            finally { Globals.MemBlocks.TryRemove(recover.Hash, out _); }
        });

        /// <summary>An answer that was read while the state began to be made anew is not given: it is read again once the state is there.</summary>
        [Fact]
        public async Task AnAnswerReadAsTheStateIsMadeAnew_IsReadAgain()
        {
            var reads = 0;
            try
            {
                var answer = await RecoveryReceipts.Steady(() =>
                {
                    if (++reads > 1) return "after";
                    Globals.IsResyncing = true;
                    _ = Task.Run(async () => { await Task.Delay(200); Globals.IsResyncing = false; });
                    return "from half of it";
                });
                Assert.Equal(("after", 2), (answer, reads));
            }
            finally { Globals.IsResyncing = false; }
        }

        /// <summary>
        /// Before the height at which such a token stays behind alone, it stops the recovery: the preview names it and says so, and the
        /// receipt says that what came after did not move.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhereATokenStopsTheRecovery_ThePreviewWarns_AndTheReceiptSaysThatNothingMoved(bool raw) => await WithAReserve(raw, async reserve =>
        {
            (Globals.RecoveryOverflowStaysHeight, Globals.BlockWriteLimitHeight) = (long.MaxValue, long.MaxValue);
            Fill(0, reserve.Address, reserve.Info.RecoveryAddress, "a1:1", "big:1", "z1:1");
            var recovery = Row(reserve.Info.RecoveryAddress);
            recovery.TokenAccounts = new() { Entry("a1:1", 1M), Entry("big:1", decimal.MaxValue) };
            StateData.GetAccountStateTrei().UpdateSafe(recovery);

            var preview = await Previewed(reserve.Address);
            Assert.True((bool)preview["CanSend"]!);
            Assert.Contains("stops there", (string?)preview["Warning"]);
            Assert.Equal(new[] { "Part||0|Stayed|Stopped", "Token|a1:1|5|Stayed|Stopped", "Token|big:1|5|Stayed|SumTooLarge", "Token|z1:1|5|Stayed|Stopped", "Vfx||50|Stayed|Stopped" }, NotMoved(preview));
            Assert.Empty(preview["Moved"]!);

            var recover = await reserve.Sends();
            await reserve.Mined(recover);
            Assert.Equal((50M - recover.Fee, 5M, reserve.Address), (Row(reserve.Address).Balance, Of(Row(reserve.Address), "a1:1"), SmartContractStateTrei.GetSmartContractState(Nft)!.OwnerAddress));
            var receipt = await ReceiptOf(recover.Hash);
            Assert.Equal("CompleteSomeStayed", (string?)receipt["Status"]);
            Assert.Equal(new[] { "Part||0|Stayed|Stopped" }, NotMoved(receipt));
            Assert.Empty(receipt["Moved"]!);
            Assert.Contains(Steps(receipt), s => s.Contains("recovery preview says whether something would stop another one"));
        });

        /// <summary>Names the network would refuse are refused in the preview, before anything is signed.</summary>
        [Fact]
        public async Task ATokenNamedToComeAndToLeave_CannotBeSent_AndThePreviewSaysSo() => await WithAReserve(true, async reserve =>
        {
            Fill(reserve.Address, reserve.Info.RecoveryAddress, "a1:1");
            var preview = await Previewed(reserve.Address, "a1:1", $"{Dust(3)},a1:1");
            Assert.False((bool)preview["CanSend"]!);
            Assert.Contains("each id once", (string?)preview["WhyNot"]);
            Assert.True((bool)(await Previewed(reserve.Address, "a1:1", Dust(3)))["CanSend"]!);
        });

        /// <summary>
        /// What went to payees, however much, does not push what stayed off the list; what one page has no room for is on the next, and
        /// what to do is said on each of them.
        /// </summary>
        [Fact]
        public async Task WhatStayed_IsListed_HoweverMuchWentToPayees()
        {
            var hash = new string('7', 64);
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 5, Hash = "b5", Transactions = new List<Transaction>() });
            RecoveryReceipt.InBlock(hash, _reserve, _recoveryAddress, 5, "b5", signedAt: 1, ownReserve: true, nonceAfter: 1);
            RecoveryReceiptPart.Keep(hash, 5, "b5", "", "4|", Enumerable.Range(0, RecoveryReceipts.NotMovedPageSize + 10)
                .Select(i => RecoveryItem.Of(RecoveryItem.Kinds.WaitingPayment, $"{i:x64}", 1M, RecoveryItem.Outcomes.ToPayee))
                .Append(RecoveryItem.Of(RecoveryItem.Kinds.Token, "t:1", 5M, RecoveryItem.Outcomes.Stayed, RecoveryItem.Reasons.RecoveryAddressFull)).ToList());
            var receipt = await ReceiptOf(hash);
            Assert.Equal("t:1", (string?)receipt["NotMoved"]![0]!["Id"]);
            Assert.Equal((RecoveryReceipts.NotMovedPageSize + 1, RecoveryReceipts.NotMovedPageSize + 10, 2), (receipt["NotMoved"]!.Count(), (int)receipt["Counts"]!["ToPayee"]!, (int)receipt["Pages"]!));
            Assert.NotEmpty(Steps(receipt));
            var next = JObject.Parse(await new RSV1Controller().GetRecoveryReceipt(hash, 2));
            Assert.Equal((10, 2), (next["NotMoved"]!.Count(), (int)next["Page"]!));
            Assert.Equal(RecoveryReceipts.NotMovedPageSize + 11, receipt["NotMoved"]!.Concat(next["NotMoved"]!).Select(i => (string)i["Id"]!).Distinct().Count());
            Assert.Equal(Steps(receipt), Steps(next));
        }

        /// <summary>While a block is applied, or the state is made anew, neither route answers from half of it.</summary>
        [Fact]
        public async Task WhileTheStateChanges_BothRoutesSayToAskAgain()
        {
            async Task Busy()
            {
                var answers = await Task.WhenAll(new RSV1Controller().GetRecoveryPreview(_reserve), new RSV1Controller().GetRecoveryReceipt(_reserve));
                Assert.All(answers, answer => Assert.Contains("Ask again in a moment", answer));
            }
            RecoveryReceipts.BlockBegins(new Block { Height = 5, Transactions = new List<Transaction>() });
            try { await Busy(); }
            finally { RecoveryReceipts.BlockEnds(); }
            Globals.IsResyncing = true;
            try { await Busy(); }
            finally { Globals.IsResyncing = false; }
            await Previewed(_reserve);
        }

        /// <summary>Of a reserve that is not this wallet's the last few receipts are kept; of its own, all.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OfAnotherWalletsReserve_TheLastReceiptsAreKept(bool own)
        {
            for (var i = 1; i <= 2 * RecoveryReceipt.KeptOfOthers; i++)
            {
                RecoveryReceipt.Sent($"{i:x64}", _reserve, _recoveryAddress, nonceBefore: 0, signedAt: i, now: i, deadBefore: 0);
                RecoveryReceiptPart.Keep($"{i:x64}", i, $"b{i}", "", "4|", new List<RecoveryItem> { RecoveryItem.Of(RecoveryItem.Kinds.Vfx, "", 1M) });
                RecoveryReceipt.InBlock($"{i:x64}", _reserve, _recoveryAddress, i, $"b{i}", signedAt: i, own, nonceAfter: i);
            }
            var kept = own ? 2 * RecoveryReceipt.KeptOfOthers : RecoveryReceipt.KeptOfOthers;
            Assert.Equal(kept, RecoveryReceipt.OfReserve(_reserve).Count);
            Assert.Equal(kept, RecoveryReceiptPart.Rows().Count());
            Assert.Equal(2 * RecoveryReceipt.KeptOfOthers, RecoveryReceipt.OfReserve(_reserve)[0].Height);
            // And of those no block took, none that no block can take any more.
            for (var i = 0; i < 30; i++) RecoveryReceipt.Sent($"{1_000 + i:x64}", _reserve, _recoveryAddress, nonceBefore: 0, signedAt: 1_000 + i, now: 0, deadBefore: 1_000 + i);
            Assert.Equal(kept + 1, RecoveryReceipt.OfReserve(_reserve).Count);
        }

        /// <summary>The preview takes the address of a reserve the chain knows, and a place an earlier answer about it gave.</summary>
        [Fact]
        public async Task ThePreview_OfAnythingElse_SaysWhatIsWrong()
        {
            async Task<string?> Said(string address, string? from = null)
            {
                var answer = JObject.Parse(await new RSV1Controller().GetRecoveryPreview(address, from: from));
                Assert.False((bool)answer["Success"]!);
                return (string?)answer["Message"];
            }
            foreach (var route in new[] { "RSV1.GetRecoveryPreview", "RSV1.GetRecoveryReceipt" }) Assert.Contains(route, LockedWalletPolicy.AllowedWhileLocked); // they use no key
            Assert.Contains("starts with xRBX", await Said(_recoveryAddress));
            Assert.Contains("knows no reserve account", await Said("xRBXnobody"));
            foreach (var from in new[] { "4|", "9|x", "x", "1|xRBXanother|1", "1|" + new string('x', 400) }) Assert.Contains("an earlier answer", await Said(_reserve, from));
            var row = Row(_reserve);
            row.RecoveryAccount = null;
            StateData.GetAccountStateTrei().UpdateSafe(row);
            Assert.Contains("no recovery address", (string?)(await Previewed(_reserve))["WhyNot"]);
            Assert.False((bool)JObject.Parse(await new RSV1Controller().GetRecoveryReceipt(_reserve))["Success"]!);
            Assert.False((bool)JObject.Parse(await new RSV1Controller().GetRecoveryReceipt(new string('a', 64)))["Success"]!);
        }
    }
}
