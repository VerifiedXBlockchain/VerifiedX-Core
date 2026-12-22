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
        private static void Fill(string reserve, string recovery, params string[] tokens)
        {
            var accounts = StateData.GetAccountStateTrei();
            var row = accounts.FindOne(x => x.Key == reserve);
            row.TokenAccounts = tokens.Select(uid => Entry(uid, 5M)).ToList();
            accounts.UpdateSafe(row);
            accounts.InsertSafe(new AccountStateTrei
            {
                Key = recovery, Balance = 7M, Nonce = 0,
                TokenAccounts = Enumerable.Range(0, LedgerIntegrityRules.MaxTokenAccounts).Select(i => Entry(Dust(i), i + 1)).ToList(),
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
            var message = RecoveryTokens.SignedMessage(sigTime, _recoveryAddress, new RecoveryTokens(take, leave));
            return RecoverNaming(new { Take = take, Leave = leave }, SignatureService.CreateSignature(message, _recovery.Key, _recovery.Pub), sigTime);
        }

        private static async Task Apply(Transaction tx, long height)
        {
            tx.Height = height;
            Assert.True(await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { tx } }));
        }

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
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height);
            Assert.True(ok, why);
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
            await Apply(RecoverNaming(), height + 1);
            Assert.Equal((5M, 0M), (Of(Row(_recoveryAddress), "a2:1"), Of(Row(_reserve), "a2:1")));
            Assert.Equal(5M, Of(Row(_reserve), Dust(4)));                                      // still held by the reserve, not lost
        });

        /// <summary>
        /// What cannot leave stays: an entry with a locked balance, one the reserve holds a balance of too, one the address does not
        /// hold. With no more names there is no room, and what is left to come stays on the reserve. No balance changes in sum.
        /// </summary>
        [Fact]
        public async Task ARecoverNamingTokens_MovesOnlyWhatMayLeave_AndTheSumOfEveryTokenStays() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1", "a2:1", Dust(3));
            var accounts = StateData.GetAccountStateTrei();
            var full = Row(_recoveryAddress);
            full.TokenAccounts!.Single(t => t.SmartContractUID == Dust(2)).LockedBalance = 1M;
            accounts.UpdateSafe(full);
            var before = new[] { Row(_recoveryAddress), Row(_reserve) }.SelectMany(r => r.TokenAccounts!).GroupBy(t => t.SmartContractUID).ToDictionary(g => g.Key, g => g.Sum(t => t.Balance));

            await Apply(RecoverNaming((new[] { "a1:1", "a2:1" }, new[] { Dust(2), Dust(3), "beef:1", Dust(5) })), height);

            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
            Assert.Equal((0M, 5M), (Of(to, "a2:1"), Of(from, "a2:1")));
            Assert.Equal((3M, 1M), (Of(to, Dust(2)), to.TokenAccounts!.Single(t => t.SmartContractUID == Dust(2)).LockedBalance));
            Assert.Equal((9M, 0M), (Of(to, Dust(3)), Of(from, Dust(3))));                      // the reserve's merged into it
            Assert.Equal((0M, 6M), (Of(to, Dust(5)), Of(from, Dust(5))));
            Assert.Equal(LedgerIntegrityRules.MaxTokenAccounts, to.TokenAccounts!.Count);
            var after = new[] { to, from }.SelectMany(r => r.TokenAccounts!).GroupBy(t => t.SmartContractUID).ToDictionary(g => g.Key, g => g.Sum(t => t.Balance));
            Assert.All(before, b => Assert.Equal(b.Value, after[b.Key]));
            Assert.All(new[] { to, from }, r => Assert.Equal(r.TokenAccounts!.Count, r.TokenAccounts!.Select(t => t.SmartContractUID).Distinct().Count()));
        });

        /// <summary>A reserve that itself holds a thousand entries takes one for each it gives.</summary>
        [Fact]
        public async Task AFullReserveAndAFullRecoveryAddress_ChangePlacesOneForOne() => await AtTheHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, Enumerable.Range(0, LedgerIntegrityRules.MaxTokenAccounts).Select(i => $"a{i:x4}:1").ToArray());
            var take = Enumerable.Range(500, 100).Select(i => $"a{i:x4}:1").ToArray();
            await Apply(RecoverNaming((take, Enumerable.Range(0, 100).Select(Dust).ToArray())), height);
            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            Assert.All(take, uid => Assert.Equal((5M, 0M), (Of(to, uid), Of(from, uid))));
            Assert.All(Enumerable.Range(0, 100), i => Assert.Equal((0M, i + 1M), (Of(to, Dust(i)), Of(from, Dust(i)))));
            Assert.Equal((LedgerIntegrityRules.MaxTokenAccounts, LedgerIntegrityRules.MaxTokenAccounts), (to.TokenAccounts!.Count, from.TokenAccounts!.Count));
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
            var signed = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(sigTime, _recoveryAddress, new RecoveryTokens(new[] { "a1:1" }, new[] { Dust(1) })), _recovery.Key, _recovery.Pub);

            Assert.Contains("signature did not verify", await Refused(RecoverNaming(new { Take = new[] { "a1:1" }, Leave = new[] { Dust(1) } }, plain, sigTime)));
            Assert.Contains("signature did not verify", await Refused(RecoverNaming(new { Take = new[] { "a1:1" }, Leave = new[] { Dust(2) } }, signed, sigTime)));
            Assert.Contains("signature did not verify", await Refused(RecoverNaming(null, signed, sigTime)));        // the lists taken out
            foreach (var shape in new object[]
            {
                "a1:1", new { Take = new[] { "a1:1" } }, new { Take = new string[0], Leave = new[] { Dust(1) } }, new { Take = new[] { "a1:1", "a1:1" }, Leave = new[] { Dust(1) } },
                new { Take = new[] { "a1:1" }, Leave = new[] { "a1:1" } }, new { Take = new[] { "a1:1" }, Leave = new object[] { 1 } }, new { Take = new[] { "é:1" }, Leave = new[] { Dust(1) } },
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
            return Task.CompletedTask;
        });

        /// <summary>
        /// The wallet names them itself: of a full recovery address's entries, those of paused tokens and of tokens that bar the address,
        /// the smallest first; of the reserve's tokens, those that can be sent on first. Its transaction passes and brings
        /// every token. With room for them, or nothing that cannot be sent on, it names nothing.
        /// </summary>
        [Fact]
        public async Task TheWalletsRecover_NamesWhatItsOwnerCannotSendOn_AndBringsTheTokens() => await AtTheHeight(true, async height =>
        {
            const string password = "a password for this";
            var info = ReserveAccount.CreateNewReserveAccount(password);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = info.Address, Balance = 50M, Nonce = 0, RecoveryAccount = info.RecoveryAddress });
            Fill(info.Address, info.RecoveryAddress, "a1:1", "a2:1", "a3:1");
            Assert.Null(RecoveryTokens.Plan(Row(info.Address), Row(info.RecoveryAddress), height));     // it can send each on
            Contract("a1:1", paused: true);
            Contract("a2:1", paused: false);
            Contract(Dust(30), paused: true);
            Contract(Dust(40), paused: false);
            Contract(Dust(50), paused: false, info.RecoveryAddress);
            Contract(Dust(60), paused: true);
            Contract(Dust(70), paused: true);

            var (tx, why) = await ReserveAccount.CreateReserveRecoverTx(ReserveAccount.GetReserveAccountSingle(info.Address)!, password, info.RestoreCode);
            Assert.True(tx != null, why);
            var named = JObject.Parse(tx!.Data)["Tokens"]!;
            Assert.Equal(new[] { "a2:1", "a3:1", "a1:1" }, named["Take"]!.ToObject<string[]>());
            Assert.Equal(new[] { Dust(30), Dust(50), Dust(60) }, named["Leave"]!.ToObject<string[]>());
            await Apply(tx, height);

            var (to, from) = (Row(info.RecoveryAddress), Row(info.Address));
            foreach (var uid in new[] { "a1:1", "a2:1", "a3:1" }) Assert.Equal((5M, 0M), (Of(to, uid), Of(from, uid)));
            foreach (var i in new[] { 30, 50, 60 }) Assert.Equal((0M, i + 1M), (Of(to, Dust(i)), Of(from, Dust(i))));

            to.TokenAccounts!.RemoveRange(0, 10);
            Assert.Null(RecoveryTokens.Plan(from, to, height + 1));                                    // room for all
        });
    }
}
