using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Recover() to an address that is full of tokens its owner cannot send on (Globals.RecoveryTokensNamedHeight,
    /// Services.RecoveryTokens): it names the reserve's tokens to bring and the entries that give way to them.
    /// </summary>
    public partial class FundLoss03_ReserveRecoverTests
    {
        private static string Dust(int i) => $"d{i:x4}:1";

        private static TokenAccount Entry(string uid, decimal balance) => TokenAccount.CreateTokenAccount(uid, "T", "T", balance, 0, 0);

        private static decimal Of(AccountStateTrei row, string uid) => row.TokenAccounts!.Where(t => t.SmartContractUID == uid).Sum(t => t.Balance);

        private static AccountStateTrei Row(string address) => StateData.GetAccountStateTrei().FindOne(x => x.Key == address);

        private static void Contract(string uid, bool paused, params string[] barred) => SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei
        {
            SmartContractUID = uid, OwnerAddress = "someoneelse", ContractData = "x", Nonce = 0,
            TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = "someoneelse", IsPaused = paused, AddressBlackList = barred.ToList() },
        });

        /// <summary>A reserve holding <paramref name="tokens"/> (5 of each) and a recovery address with its thousand entries, all of tokens someone else made: Dust(i) with a balance of i + 1.</summary>
        private static void Fill(string reserve, string recovery, params string[] tokens) => Fill(LedgerIntegrityRules.MaxTokenAccounts, reserve, recovery, tokens);

        private static void Fill(int entries, string reserve, string recovery, params string[] tokens)
        {
            var accounts = StateData.GetAccountStateTrei();
            var row = accounts.FindOne(x => x.Key == reserve);
            row.TokenAccounts = tokens.Select(uid => Entry(uid, 5M)).ToList();
            accounts.UpdateSafe(row);
            accounts.InsertSafe(new AccountStateTrei
            {
                Key = recovery, Balance = 7M, Nonce = 0,
                TokenAccounts = Enumerable.Range(0, entries).Select(i => Entry(Dust(i), i + 1)).ToList(),
            });
        }

        private Transaction RecoverNaming(object? tokens, string signed, long sigTime) => Recover(tokens == null
            ? new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = signed, SignatureTime = sigTime }
            : new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = signed, SignatureTime = sigTime, Tokens = tokens }, fee: 0.0001M);

        /// <summary>As the recovery key signs it: what is named, in the message.</summary>
        private Transaction RecoverNaming(params (string[] Take, string[] Leave)[] named)
        {
            var sigTime = TimeUtil.GetTime();
            if (named.Length == 0) return RecoverNaming(null, RecoverySig(sigTime, _recoveryAddress), sigTime);
            var (take, leave) = named[0];
            var message = RecoveryTokens.SignedMessage(sigTime, _recoveryAddress, _reserve, new RecoveryTokens(take, leave));
            return RecoverNaming(new { Take = take, Leave = leave }, SignatureService.CreateSignature(message, _recovery.Key, _recovery.Pub), sigTime);
        }

        /// <summary>In a block at <paramref name="height"/>: validated as a block's transaction is, and applied.</summary>
        private static async Task Apply(Transaction tx, long height)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height);
            Assert.True(ok, why);
            tx.Height = height;
            Assert.True(await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { tx } }));
        }

        private static void Fund(string address)
        {
            var row = Row(address);
            row.Balance = 10M;
            StateData.GetAccountStateTrei().UpdateSafe(row);
        }

        private static Dictionary<string, decimal> Sums(params string[] addresses) =>
            addresses.SelectMany(a => Row(a).TokenAccounts!).GroupBy(t => t.SmartContractUID).ToDictionary(g => g.Key, g => g.Sum(t => t.Balance));

        /// <summary>The heights as a chain past its earlier rules has them, with the named tokens in force from the height returned or, without the rule, the block after.</summary>
        private static async Task AtTheHeight(bool rule, Func<long, Task> run)
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight);
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.ValidatorBondHeight = long.MaxValue;                                // no bonds in this state: the block is applied in full
            Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = height;
            Globals.RecoveryTokensNamedHeight = rule ? height : height + 1;
            Globals.LastBlock = new Block { Height = height - 1 };
            try { await run(height); }
            finally { (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight) = prior; }
        }

        /// <summary>
        /// The recovery address holds a thousand entries: the reserve's tokens named to come take the place of the first
        /// entries named to leave, which go onto the reserve's row with their balances, and the VFX moves as ever. A later
        /// Recover() that names nothing brings the rest once there is room. Below the height the field counts for nothing.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ARecoverNamingTokens_BringsThemToAFullRecoveryAddress(bool rule) => await AtTheHeight(rule, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1", "a2:1", "a3:1");
            var sigTime = TimeUtil.GetTime();
            var tx = rule ? RecoverNaming((new[] { "a3:1", "a1:1" }, new[] { Dust(4), Dust(9), Dust(11) }))
                : RecoverNaming(new { Take = new[] { "a3:1", "a1:1" }, Leave = new[] { Dust(4), Dust(9), Dust(11) } }, RecoverySig(sigTime, _recoveryAddress), sigTime);
            await Apply(tx, height);

            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            Assert.Equal(1007M - tx.Fee, to.Balance);
            Assert.Equal(0M, from.Balance);
            Assert.Equal(LedgerIntegrityRules.MaxTokenAccounts, to.TokenAccounts!.Count);
            foreach (var uid in new[] { "a1:1", "a3:1" }) Assert.Equal((rule ? 5M : 0M, rule ? 0M : 5M), (Of(to, uid), Of(from, uid)));
            Assert.Equal((0M, 5M), (Of(to, "a2:1"), Of(from, "a2:1")));                       // not named: it waits
            foreach (var i in new[] { 4, 9 }) Assert.Equal((rule ? 0M : i + 1M, rule ? i + 1M : 0M), (Of(to, Dust(i)), Of(from, Dust(i))));
            Assert.Equal((12M, 0M), (Of(to, Dust(11)), Of(from, Dust(11))));                  // no more left than needed

            if (!rule) return;
            to.TokenAccounts!.RemoveAll(t => t.SmartContractUID == Dust(20));
            StateData.GetAccountStateTrei().UpdateSafe(to);
            Fund(_reserve);
            await Apply(RecoverNaming(), height + 1);
            Assert.Equal((5M, 0M), (Of(Row(_recoveryAddress), "a2:1"), Of(Row(_reserve), "a2:1")));
            Assert.Equal(5M, Of(Row(_reserve), Dust(4)));                                      // still held by the reserve, not lost
        });

        /// <summary>
        /// An entry with a locked balance stays, and a name the address does not hold is passed over. One the reserve holds a balance of too is
        /// added to it: a unit of it sent to the reserve first would otherwise keep it where it is. With no more names there is no
        /// room, and what is left to come stays on the reserve. No balance changes in sum.
        /// </summary>
        [Fact]
        public async Task ARecoverNamingTokens_MovesOnlyWhatMayLeave_AndTheSumOfEveryTokenStays() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1", "a2:1", "a3:1", Dust(3));
            var full = Row(_recoveryAddress);
            full.TokenAccounts!.Single(t => t.SmartContractUID == Dust(2)).LockedBalance = 1M;
            StateData.GetAccountStateTrei().UpdateSafe(full);
            var before = Sums(_recoveryAddress, _reserve);

            await Apply(RecoverNaming((new[] { "a1:1", "a2:1", "a3:1" }, new[] { Dust(2), Dust(3), "beef:1", Dust(5) })), height);

            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            foreach (var uid in new[] { "a1:1", "a2:1" }) Assert.Equal((5M, 0M), (Of(to, uid), Of(from, uid)));
            Assert.Equal((0M, 5M), (Of(to, "a3:1"), Of(from, "a3:1")));
            Assert.Equal((3M, 1M), (Of(to, Dust(2)), to.TokenAccounts!.Single(t => t.SmartContractUID == Dust(2)).LockedBalance));
            Assert.Equal((0M, 9M), (Of(to, Dust(3)), Of(from, Dust(3))));
            Assert.Equal((0M, 6M), (Of(to, Dust(5)), Of(from, Dust(5))));
            Assert.Equal((LedgerIntegrityRules.MaxTokenAccounts, 3), (to.TokenAccounts!.Count, from.TokenAccounts!.Count));
            var after = Sums(_recoveryAddress, _reserve);
            Assert.All(before, b => Assert.Equal(b.Value, after[b.Key]));
            Assert.All(new[] { to, from }, r => Assert.Equal(r.TokenAccounts!.Count, r.TokenAccounts!.Select(t => t.SmartContractUID).Distinct().Count()));
        });

        /// <summary>
        /// Rows at their limit, and past it (a block of transfers can take one there): each token named takes the place of one
        /// entry, up to the most a list names, and neither row grows.
        /// </summary>
        [Theory]
        [InlineData(1000, 1000)]
        [InlineData(1400, 1001)]
        public async Task FullRows_ChangePlacesOneForOne(int onRecovery, int onReserve) => await AtTheHeight(true, async height =>
        {
            Fill(onRecovery, _reserve, _recoveryAddress, Enumerable.Range(0, onReserve).Select(i => $"a{i:x4}:1").ToArray());
            var take = Enumerable.Range(500, RecoveryTokens.MaxNames).Select(i => $"a{i:x4}:1").ToArray();
            await Apply(RecoverNaming((take, Enumerable.Range(0, RecoveryTokens.MaxNames).Select(Dust).ToArray())), height);
            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            Assert.All(take, uid => Assert.Equal((5M, 0M), (Of(to, uid), Of(from, uid))));
            Assert.All(Enumerable.Range(0, RecoveryTokens.MaxNames), i => Assert.Equal((0M, i + 1M), (Of(to, Dust(i)), Of(from, Dust(i)))));
            Assert.Equal((onRecovery, onReserve), (to.TokenAccounts!.Count, from.TokenAccounts!.Count));
        });

        /// <summary>An entry leaves though the reserve holds the largest amount of its token: the reserve keeps that amount, and the token named takes the place.</summary>
        [Fact]
        public async Task AnEntryLeaves_WhereTheTwoBalancesArePastTheLargestAmount() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1");
            var reserve = Row(_reserve);
            reserve.TokenAccounts!.Add(Entry(Dust(5), decimal.MaxValue));
            StateData.GetAccountStateTrei().UpdateSafe(reserve);
            await Apply(RecoverNaming((new[] { "a1:1" }, new[] { Dust(5) })), height);
            Assert.Equal((5M, 0M), (Of(Row(_recoveryAddress), "a1:1"), Of(Row(_recoveryAddress), Dust(5))));
            Assert.Equal(decimal.MaxValue, Of(Row(_reserve), Dust(5)));
        });

        /// <summary>A credit that fails after the reserve's debit leaves no balance on both rows, the entries that were to leave included.</summary>
        [Fact]
        public async Task ARecoverNamingTokens_WhoseCreditFails_LeavesNoBalanceOnBothRows() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1");
            var priorFailedAt = StateData.BlockStartFailedAtHeight;
            var before = Sums(_recoveryAddress, _reserve);
            StateData.BeforeRecoveryCreditForTests = () => throw new System.IO.IOException("no write");
            try
            {
                var tx = RecoverNaming((new[] { "a1:1" }, new[] { Dust(5) }));
                tx.Height = height;
                await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { tx } });
                var after = Sums(_recoveryAddress, _reserve);
                Assert.All(after, a => Assert.True(a.Value <= before[a.Key], a.Key));
                Assert.Equal((6M, 0M), (Of(Row(_recoveryAddress), Dust(5)), Of(Row(_reserve), Dust(5))));
            }
            finally { StateData.BeforeRecoveryCreditForTests = null; StateData.BlockStartFailedAtHeight = priorFailedAt; }
        });

        /// <summary>
        /// The recovery key signs for one reserve: another that names the same recovery address (anyone can register one) and copies the
        /// lists and the signature is refused.
        /// </summary>
        [Fact]
        public async Task ACopyOfTheRecoverByAnotherReserve_IsRefused() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1");
            var own = RecoverNaming((new[] { "a1:1" }, new[] { Dust(5) }));
            (VerifiedXCore.EllipticCurve.PrivateKey Key, string Pub) other;
            string otherReserve;
            do { other = NewKey(); otherReserve = ReserveAccount.GetHumanAddress(other.Pub); } while (!otherReserve.StartsWith("xRBX", StringComparison.Ordinal));
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = otherReserve, Balance = 1000M, Nonce = 0, RecoveryAccount = _recoveryAddress, TokenAccounts = new List<TokenAccount> { Entry("a1:1", 1M) },
            });
            var copy = new Transaction
            {
                FromAddress = otherReserve, ToAddress = "Reserve_Base", Amount = 0M, Fee = own.Fee, Nonce = 0, Timestamp = own.Timestamp, TransactionType = TransactionType.RESERVE, Data = own.Data,
            };
            copy.Build();
            copy.Signature = SignatureService.CreateSignature(copy.Hash, other.Key, other.Pub);
            var (ok, why) = await TransactionValidatorService.VerifyTX(copy, blockVerify: true, blockHeight: height);
            Assert.False(ok);
            Assert.Contains("signature did not verify", why);
            await Apply(own, height);
        });

        /// <summary>The recovery key signs the lists: with a signature of the time and address alone, or of other lists, and with lists of another shape, the transaction is refused.</summary>
        [Fact]
        public async Task ARecoverNamingWhatTheRecoveryKeyDidNotSign_IsRefused() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1");
            async Task<string> Refused(Transaction tx)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height);
                Assert.False(ok);
                return why;
            }
            var sigTime = TimeUtil.GetTime();
            var plain = RecoverySig(sigTime, _recoveryAddress);
            var signed = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(sigTime, _recoveryAddress, _reserve, new RecoveryTokens(new[] { "a1:1" }, new[] { Dust(1) })), _recovery.Key, _recovery.Pub);

            Assert.Contains("signature did not verify", await Refused(RecoverNaming(new { Take = new[] { "a1:1" }, Leave = new[] { Dust(1) } }, plain, sigTime)));
            Assert.Contains("signature did not verify", await Refused(RecoverNaming(new { Take = new[] { "a1:1" }, Leave = new[] { Dust(2) } }, signed, sigTime)));
            Assert.Contains("signature did not verify", await Refused(RecoverNaming(null, signed, sigTime)));        // the lists taken out
            foreach (var shape in new object[]
            {
                "a1:1", new { Take = new[] { "a1:1" } }, new { Take = new string[0], Leave = new[] { Dust(1) } }, new { Take = Enumerable.Range(0, RecoveryTokens.MaxNames + 1).Select(i => $"a{i}:1").ToArray(), Leave = new string[0] }, new { Take = new[] { "a1:1", "a1:1" }, Leave = new[] { Dust(1) } },
                new { Take = new[] { "a1:1" }, Leave = new[] { "a1:1" } }, new { Take = new[] { "a1:1" }, Leave = new object[] { 1 } }, new { Take = new[] { "é:1" }, Leave = new[] { Dust(1) } },
                new { Take = new[] { "a1:1" }, Leave = Enumerable.Range(0, RecoveryTokens.MaxNames + 1).Select(Dust).ToArray() },
            })
                Assert.Contains("names its tokens as two lists", await Refused(RecoverNaming(shape, plain, sigTime)));

            var (ok, why) = await TransactionValidatorService.VerifyTX(RecoverNaming(new { Take = new[] { "a1:1" }, Leave = new[] { Dust(1) } }, signed, sigTime), blockVerify: true, blockHeight: height);
            Assert.True(ok, why);
        });

        /// <summary>
        /// The recovery address's own transfer of an entry that is named to leave does not share a block with the recovery, whichever
        /// comes first; its transfer of any other token does. Before the height, and for a recovery that names nothing, both do.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATransferOfAnEntryNamedToLeave_DoesNotShareTheBlock(bool rule) => await AtTheHeight(rule, height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1");
            Transaction Transfer(string uid) => new()
            {
                FromAddress = _recoveryAddress, ToAddress = "to", Hash = $"transfer-{uid}", Nonce = 0, Fee = 0.00001M, TransactionType = TransactionType.FTKN_TX,
                Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = uid, FromAddress = _recoveryAddress, ToAddress = "to", Amount = 1M }),
            };
            var recover = RecoverNaming((new[] { "a1:1" }, new[] { Dust(1) }));
            bool Together(params Transaction[] txs)
            {
                var block = new SameBlockDebitGuard.State { BlockHeight = height };
                return txs.All(t => SameBlockDebitGuard.TryRegister(t, block).Ok);
            }
            Assert.Equal(!rule, Together(Transfer(Dust(1)), recover));
            Assert.Equal(!rule, Together(recover, Transfer(Dust(1))));
            Assert.True(Together(recover, Transfer(Dust(2))));
            Assert.True(Together(RecoverNaming(), Transfer(Dust(1))));
            var kept = SameBlockDebitGuard.DropSameBlockOverspends(new List<Transaction> { recover, Transfer(Dust(1)), Transfer(Dust(2)) }, new SameBlockDebitGuard.State { BlockHeight = height });
            Assert.Equal(rule ? 1 : 3, kept.Count);                                                // a producer keeps the recovery, and drops the rest of that sender's
            var after = SameBlockDebitGuard.DropSameBlockOverspends(new List<Transaction> { Transfer(Dust(1)), recover }, new SameBlockDebitGuard.State { BlockHeight = height });
            Assert.Equal(rule ? new[] { recover.Hash } : new[] { $"transfer-{Dust(1)}", recover.Hash }, after.Select(t => t.Hash));   // where the transfer comes first too
            return Task.CompletedTask;
        });

        /// <summary>
        /// The wallet names them itself: of a full recovery address's entries, those of paused tokens and of tokens that bar the address,
        /// the newest first; of the reserve's tokens, the oldest first. Its transaction passes and brings every token, more of them
        /// than a transaction may name contracts. With nothing that cannot be sent on it names none to leave, and with room for all of
        /// the reserve's it names nothing. The owner can name them instead.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheWalletsRecover_NamesWhatItsOwnerCannotSendOn_AndBringsTheTokens(bool ownersChoice) => await AtTheHeight(true, async height =>
        {
            const string password = "a password for this";
            var info = ReserveAccount.CreateNewReserveAccount(password);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = info.Address, Balance = 50M, Nonce = 0, RecoveryAccount = info.RecoveryAddress });
            var tokens = new[] { "a6:1", "a5:1", "a4:1", "a3:1", "a2:1", "a1:1" };
            Fill(info.Address, info.RecoveryAddress, tokens);
            Assert.Empty(RecoveryTokens.Plan(Row(info.Address), Row(info.RecoveryAddress), height)!.Leave);     // it can send each on
            Contract("a1:1", paused: true);
            Contract("a2:1", paused: false);
            Contract(Dust(40), paused: false);
            Contract(Dust(50), paused: false, info.RecoveryAddress);
            var stuck = new[] { 50 }.Concat(Enumerable.Range(60, 6)).ToArray();
            foreach (var i in stuck.Skip(1)) Contract(Dust(i), paused: true);

            // The owner's first entry cannot leave: the ones named after it do.
            var full = Row(info.RecoveryAddress);
            full.TokenAccounts!.Single(t => t.SmartContractUID == Dust(6)).LockedBalance = 1M;
            StateData.GetAccountStateTrei().UpdateSafe(full);

            var answer = JObject.Parse(await new VerifiedXCore.Controllers.RSV1Controller().RecoverReserveAccountTx(new()
            {
                RestoreCode = info.RestoreCode, Address = info.Address, Password = password,
                Take = ownersChoice ? "a1:1, a2:1" : null, Leave = ownersChoice ? $"{Dust(6)},{Dust(7)},{Dust(8)}" : null,
            }));
            BuiltWithNoPeer(answer);
            var tx = TransactionData.GetPool().FindOne(t => t.TransactionType == TransactionType.RESERVE);
            var named = JObject.Parse(tx.Data)["Tokens"]!;
            var (take, leave) = ownersChoice ? (new[] { "a1:1", "a2:1" }, new[] { 7, 8 }) : (tokens, stuck.Reverse().Take(6).ToArray());
            Assert.Equal(take, named["Take"]!.ToObject<string[]>());
            Assert.Equal((ownersChoice ? leave.Prepend(6) : leave).Select(Dust), named["Leave"]!.ToObject<string[]>());
            await Apply(tx, height);

            var (to, from) = (Row(info.RecoveryAddress), Row(info.Address));
            foreach (var uid in tokens) Assert.Equal(take.Contains(uid) ? (5M, 0M) : (0M, 5M), (Of(to, uid), Of(from, uid)));
            foreach (var i in leave) Assert.Equal((0M, i + 1M), (Of(to, Dust(i)), Of(from, Dust(i))));

            to.TokenAccounts!.RemoveRange(500, 10);
            Assert.Null(RecoveryTokens.Plan(from, to, height + 1));                                    // room for all
        });

        /// <summary>
        /// A recovery address with a few places free, its owner able to send each of its tokens on: what comes into them is what the
        /// owner names, or the reserve's oldest tokens, not those with the lowest ids.
        /// </summary>
        [Theory]
        [InlineData(null, "a1:1", "00001:1", "00002:1", "00003:1", "00004:1")]
        [InlineData("a1:1", "00001:1", "00002:1", "00003:1", "00004:1", "a1:1")]
        public async Task WithAFewPlacesFree_TheWalletsRecover_BringsTheTokensNamed_NotTheLowestIds(string? take, params string[] tokens) => await AtTheHeight(true, async height =>
        {
            const string password = "a password for this";
            var info = ReserveAccount.CreateNewReserveAccount(password);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = info.Address, Balance = 50M, Nonce = 0, RecoveryAccount = info.RecoveryAddress });
            Fill(LedgerIntegrityRules.MaxTokenAccounts - 2, info.Address, info.RecoveryAddress, tokens);

            var answer = JObject.Parse(await new VerifiedXCore.Controllers.RSV1Controller().RecoverReserveAccountTx(new() { RestoreCode = info.RestoreCode, Address = info.Address, Password = password, Take = take }));
            BuiltWithNoPeer(answer);
            var tx = TransactionData.GetPool().FindOne(t => t.TransactionType == TransactionType.RESERVE);
            Assert.Empty((JArray)JObject.Parse(tx.Data)["Tokens"]!["Leave"]!);
            await Apply(tx, height);

            var (to, from) = (Row(info.RecoveryAddress), Row(info.Address));
            Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
            Assert.Equal((LedgerIntegrityRules.MaxTokenAccounts, tokens.Length - 2), (to.TokenAccounts!.Count, from.TokenAccounts!.Count(t => t.Balance > 0M)));
        });

        /// <summary>
        /// Whoever makes the tokens on both rows cannot keep the reserve's own from coming: here every one on the recovery address is
        /// paused and every one on the reserve is not, whenever the wallet looks, and their ids sort before the owner's. The wallet takes
        /// the reserve's in the order they came to it, and what leaves the recovery address stands behind them.
        /// </summary>
        [Fact]
        public async Task TheWalletsRecover_BringsEveryTokenInAFewRounds_WhateverStateTheOthersAreIn() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, Enumerable.Range(0, 250).Select(i => $"0{i:x4}:1").Append("a1:1").ToArray());
            foreach (var uid in Sums(_reserve, _recoveryAddress).Keys) Contract(uid, paused: false);
            var rounds = 0;
            for (; rounds < 3 && Of(Row(_recoveryAddress), "a1:1") == 0M; rounds++)
            {
                foreach (var uid in Row(_recoveryAddress).TokenAccounts!.Where(t => t.Balance > 0M).Reverse().Take(RecoveryTokens.MaxNames).Select(t => t.SmartContractUID))
                {
                    var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                    contract.TokenDetails!.IsPaused = true;
                    SmartContractStateTrei.GetSCST()!.UpdateSafe(contract);
                }
                foreach (var contract in SmartContractStateTrei.GetSCST()!.Find(c => c.TokenDetails.IsPaused).ToList().Where(c => Of(Row(_reserve), c.SmartContractUID) > 0M))
                {
                    contract.TokenDetails!.IsPaused = false;
                    SmartContractStateTrei.GetSCST()!.UpdateSafe(contract);
                }
                var plan = RecoveryTokens.Plan(Row(_reserve), Row(_recoveryAddress), height + rounds)!;
                Fund(_reserve);
                await Apply(RecoverNaming((plan.Take.ToArray(), plan.Leave.ToArray())), height + rounds);
            }
            Assert.Equal((3, 5M), (rounds, Of(Row(_recoveryAddress), "a1:1")));
        });
    }
}
