using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Newtonsoft.Json.Linq;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A recovery address that holds so much of a token that the reserve's balance of it cannot be added without passing the
    /// largest amount (Globals.RecoveryOverflowStaysHeight): that token stays on the reserve and everything else moves.
    /// </summary>
    public partial class FundLoss03_ReserveRecoverTests
    {
        private const string Nft = "nft:1";
        private const string OwnedToken = "own:1";
        private const string Vault = "vault:1";

        /// <summary>
        /// The reserve holds 0.8 of "big:1", of which the recovery address holds the largest amount, and 5 of "a1:1" and "a2:1"; the
        /// recovery address holds 3 of "a2:1" too. The reserve owns an NFT and a token contract, and holds 0.01 vBTC of a vault someone else owns.
        /// </summary>
        private void HoldingTheLargestAmount()
        {
            var accounts = StateData.GetAccountStateTrei();
            var reserve = Row(_reserve);
            reserve.TokenAccounts = new List<TokenAccount> { Entry("big:1", 0.8M), Entry("a1:1", 5M), Entry("a2:1", 5M) };
            accounts.UpdateSafe(reserve);
            accounts.InsertSafe(new AccountStateTrei
            {
                Key = _recoveryAddress, Balance = 7M, Nonce = 0,
                TokenAccounts = new List<TokenAccount> { Entry("big:1", decimal.MaxValue), Entry("a2:1", 3M) },
            });
            OwnedByTheReserve(_reserve);
        }

        /// <summary>An NFT and a token contract <paramref name="reserve"/> owns, and 0.01 vBTC it holds of a vault someone else owns.</summary>
        private static void OwnedByTheReserve(string reserve)
        {
            var contracts = SmartContractStateTrei.GetSCST()!;
            contracts.InsertSafe(new SmartContractStateTrei { SmartContractUID = Nft, OwnerAddress = reserve, ContractData = "x", Nonce = 0 });
            contracts.InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = OwnedToken, OwnerAddress = "someoneelse", ContractData = "x", Nonce = 0,
                TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = reserve },
            });
            contracts.InsertSafe(new SmartContractStateTrei { SmartContractUID = Vault, OwnerAddress = "someoneelse", ContractData = "x", Nonce = 0 });
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            VaultLedgerStore.Append(vault, new[] { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = reserve, Amount = 0.01M } });
            SmartContractStateTrei.UpdateSmartContract(vault);
        }

        private decimal[] VbtcOfBoth() => VbtcOf(_recoveryAddress, _reserve);

        private static decimal[] VbtcOf(params string[] addresses)
        {
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            return addresses.Select(a => VaultLedgerStore.Balance(vault, a)).ToArray();
        }

        /// <summary>Who owns the NFT and the token contract, and the vBTC of the two addresses.</summary>
        private static (string Nft, string Contract, decimal[] Vbtc) WhatTheReserveOwned(string recovery, string reserve) =>
            (SmartContractStateTrei.GetSmartContractState(Nft)!.OwnerAddress, SmartContractStateTrei.GetSmartContractState(OwnedToken)!.TokenDetails!.ContractOwner, VbtcOf(recovery, reserve));

        /// <summary>The recovery rules of a chain past its earlier ones, with the overflow rule in force from the height returned or, without it, the block after.</summary>
        private static async Task AtTheOverflowHeight(bool rule, Func<long, Task> run)
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight, Globals.RecoveryTokensNamedHeight);
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.ValidatorBondHeight = long.MaxValue;                                // no bonds in this state: the block is applied in full
            Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = Globals.RecoveryTokensNamedHeight = height;
            Globals.RecoveryOverflowStaysHeight = rule ? height : height + 1;
            Globals.LastBlock = new Block { Height = height - 1 };
            try { await run(height); }
            finally { (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight, Globals.RecoveryTokensNamedHeight) = prior; }
        }

        /// <summary>
        /// From the height the token whose sum would pass the largest amount stays on the reserve with its balance, and the VFX,
        /// the other tokens (one merged with what the address holds), the NFT and the token contract move. Below the height the
        /// sum threw and the recovery moved nothing.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ATokenThatWouldPassTheLargestAmount_StaysOnTheReserve_AndTheRestMoves(bool rule) => await AtTheOverflowHeight(rule, async height =>
        {
            HoldingTheLargestAmount();
            var tx = RecoverNaming();
            await Apply(tx, height);

            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            var nftOwner = SmartContractStateTrei.GetSmartContractState(Nft)!.OwnerAddress;
            var tokenOwner = SmartContractStateTrei.GetSmartContractState(OwnedToken)!.TokenDetails!.ContractOwner;
            Assert.Equal((decimal.MaxValue, 0.8M), (Of(to, "big:1"), Of(from, "big:1")));
            if (rule)
            {
                Assert.Equal((1007M - tx.Fee, 0M), (to.Balance, from.Balance));
                Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
                Assert.Equal((8M, 0M), (Of(to, "a2:1"), Of(from, "a2:1")));
                Assert.Equal((_recoveryAddress, _recoveryAddress), (nftOwner, tokenOwner));
                Assert.Equal(new[] { 0.01M, 0M }, VbtcOfBoth());
            }
            else
            {
                Assert.Equal((7M, 1000M - tx.Fee), (to.Balance, from.Balance));
                Assert.Equal((0M, 5M), (Of(to, "a1:1"), Of(from, "a1:1")));
                Assert.Equal((_reserve, _reserve), (nftOwner, tokenOwner));
                Assert.Equal(new[] { 0M, 0.01M }, VbtcOfBoth());
            }
        });

        /// <summary>Once the recovery address has sent some of the token on, a later Recover() brings what stayed; it pays its fee as any Recover() does.</summary>
        [Fact]
        public async Task WhatStayed_ComesWithALaterRecover_OnceTheSumFits() => await AtTheOverflowHeight(true, async height =>
        {
            HoldingTheLargestAmount();
            await Apply(RecoverNaming(), height);
            var to = Row(_recoveryAddress);
            Assert.Equal((5M, decimal.MaxValue, 0.8M), (Of(to, "a1:1"), Of(to, "big:1"), Of(Row(_reserve), "big:1")));   // the rest came the first time
            to.TokenAccounts!.Single(t => t.SmartContractUID == "big:1").Balance = 100M;
            StateData.GetAccountStateTrei().UpdateSafe(to);
            Fund(_reserve);
            await Apply(RecoverNaming(), height + 1);
            Assert.Equal((100.8M, 0M), (Of(Row(_recoveryAddress), "big:1"), Of(Row(_reserve), "big:1")));
        });
            /// <summary>
        /// A reserve whose recovery address is full: 999 entries someone else made, the newest of them paused, then, newest of all,
        /// a paused token of which the address holds the largest amount less 1 and the reserve 1.5, a sum past the largest amount by
        /// rounding. The reserve holds 5 of "a1:1" too, and owns an NFT, a token contract and vBTC. Returns the reserve and its recovery
        /// address, as the wallet made them.
        /// </summary>
        private static (string Reserve, string Recovery, string RestoreCode) APlantedPairOnAFullRecoveryAddress(string password)
        {
            var info = ReserveAccount.CreateNewReserveAccount(password);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = info.Address, Balance = 50M, Nonce = 0, RecoveryAccount = info.RecoveryAddress });
            Fill(LedgerIntegrityRules.MaxTokenAccounts - 1, info.Address, info.RecoveryAddress, "a1:1");
            Contract(Dust(998), paused: true);
            Contract("p:1", paused: true);
            var accounts = StateData.GetAccountStateTrei();
            var (reserve, recovery) = (Row(info.Address), Row(info.RecoveryAddress));
            reserve.TokenAccounts!.Add(Entry("p:1", 1.5M));
            recovery.TokenAccounts!.Add(Entry("p:1", decimal.MaxValue - 1M));
            accounts.UpdateSafe(reserve);
            accounts.UpdateSafe(recovery);
            OwnedByTheReserve(info.Address);
            return (info.Address, info.RecoveryAddress, info.RestoreCode);
        }

        /// <summary>Every token's sum over the rows, but the planted one's, which passes the largest amount (it is checked on each row).</summary>
        private static Dictionary<string, decimal> SumsBesideThePair(params string[] addresses) =>
            addresses.SelectMany(a => Row(a).TokenAccounts!).Where(t => t.SmartContractUID != "p:1").GroupBy(t => t.SmartContractUID).ToDictionary(g => g.Key, g => g.Sum(t => t.Balance));

        private static async Task<Transaction> TheWalletsRecover(string restoreCode, string reserve, string password, string? take = null, string? leave = null)
        {
            var answer = JObject.Parse(await new VerifiedXCore.Controllers.RSV1Controller().RecoverReserveAccountTx(new() { RestoreCode = restoreCode, Address = reserve, Password = password, Take = take, Leave = leave }));
            BuiltWithNoPeer(answer);
            return TransactionData.GetPool().FindOne(t => t.TransactionType == TransactionType.RESERVE && t.FromAddress == reserve);
        }

        /// <summary>
        /// The wallet's own Recover() with no names, on that pair: its plan names the planted entry, the newest it cannot send on. From
        /// the height it leaves in the place of "a1:1", and the reserve's balance of it is cut to the largest amount (only a token with
        /// more units than a decimal holds loses anything); the NFT, the token contract and the vBTC move. Below the height its sum
        /// threw after both rows were written, and the NFT, the token contract and the vBTC stayed.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheWalletsRecover_LetsAnEntryThatWouldNotAddUpLeave_AndEverythingElseMoves(bool rule) => await AtTheOverflowHeight(rule, async height =>
        {
            const string password = "a password for this";
            var (reserve, recovery, restoreCode) = APlantedPairOnAFullRecoveryAddress(password);
            var before = SumsBesideThePair(recovery, reserve);
            var tx = await TheWalletsRecover(restoreCode, reserve, password);
            Assert.Equal("p:1", JObject.Parse(tx.Data)["Tokens"]!["Leave"]![0]!.ToObject<string>());
            await Apply(tx, height);

            var (to, from) = (Row(recovery), Row(reserve));
            var owned = WhatTheReserveOwned(recovery, reserve);
            if (!rule)
            {
                Assert.Equal((reserve, reserve, 0.01M), (owned.Nft, owned.Contract, owned.Vbtc[1]));
                return;
            }
            Assert.Equal((recovery, recovery), (owned.Nft, owned.Contract));
            Assert.Equal(new[] { 0.01M, 0M }, owned.Vbtc);
            Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
            Assert.Equal((0M, decimal.MaxValue), (Of(to, "p:1"), Of(from, "p:1")));
            Assert.Single(from.TokenAccounts!, t => t.SmartContractUID == "p:1");
            Assert.Equal((999M, 0M), (Of(to, Dust(998)), Of(from, Dust(998))));
            var after = SumsBesideThePair(recovery, reserve);
            Assert.All(before, b => Assert.Equal(b.Value, after[b.Key]));
        });

        /// <summary>The owner names the planted entry to leave: from the height it leaves, capped on the reserve, and "a1:1" comes.</summary>
        [Fact]
        public async Task AnEntryNamedToLeave_ThatWouldNotAddUp_Leaves_CappedOnTheReserve() => await AtTheOverflowHeight(true, async height =>
        {
            const string password = "a password for this";
            var (reserve, recovery, restoreCode) = APlantedPairOnAFullRecoveryAddress(password);
            await Apply(await TheWalletsRecover(restoreCode, reserve, password, "a1:1", "p:1"), height);

            var (to, from) = (Row(recovery), Row(reserve));
            Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
            Assert.Equal((0M, decimal.MaxValue), (Of(to, "p:1"), Of(from, "p:1")));
            var owned = WhatTheReserveOwned(recovery, reserve);
            Assert.Equal((recovery, recovery, 0.01M), (owned.Nft, owned.Contract, owned.Vbtc[0]));
        });

        /// <summary>
        /// A recovery address full of entries the owner cannot send on, each a pair whose two balances do not add up: 1.5 on the reserve
        /// and the largest amount less 1 on the address (<paramref name="pairs"/> of them), beside <paramref name="own"/> entries of
        /// tokens the owner can send on. The reserve holds <paramref name="honest"/> tokens of its own, 5 of each.
        /// </summary>
        private static string Pair(int i) => $"q{i:x4}:1";

        private static (string Reserve, string Recovery, string RestoreCode, string[] Honest) AFullRecoveryAddressOfPairs(string password, int pairs, int own, int honest)
        {
            var info = ReserveAccount.CreateNewReserveAccount(password);
            var tokens = Enumerable.Range(0, honest).Select(i => $"h{i:x4}:1").ToArray();
            for (var i = 0; i < pairs; i++) Contract(Pair(i), paused: true);
            var accounts = StateData.GetAccountStateTrei();
            accounts.InsertSafe(new AccountStateTrei
            {
                Key = info.Address, Balance = 50M, Nonce = 0, RecoveryAccount = info.RecoveryAddress,
                TokenAccounts = tokens.Select(uid => Entry(uid, 5M)).Concat(Enumerable.Range(0, pairs).Select(i => Entry(Pair(i), 1.5M))).ToList(),
            });
            accounts.InsertSafe(new AccountStateTrei
            {
                Key = info.RecoveryAddress, Balance = 7M, Nonce = 0,
                TokenAccounts = Enumerable.Range(0, own).Select(i => Entry(Dust(i), i + 1)).Concat(Enumerable.Range(0, pairs).Select(i => Entry(Pair(i), decimal.MaxValue - 1M))).ToList(),
            });
            return (info.Address, info.RecoveryAddress, info.RestoreCode, tokens);
        }

        /// <summary>
        /// Every one of the thousand entries is such a pair: the wallet's own Recover() still brings the reserve's tokens, the pairs it
        /// names leaving in their place.
        /// </summary>
        [Fact]
        public async Task AFullRecoveryAddressOfPairsThatDoNotAddUp_StillTakesTheReservesTokens() => await AtTheOverflowHeight(true, async height =>
        {
            const string password = "a password for this";
            var (reserve, recovery, restoreCode, honest) = AFullRecoveryAddressOfPairs(password, LedgerIntegrityRules.MaxTokenAccounts, 0, 3);
            await Apply(await TheWalletsRecover(restoreCode, reserve, password), height);
            var (to, from) = (Row(recovery), Row(reserve));
            Assert.All(honest, uid => Assert.Equal((5M, 0M), (Of(to, uid), Of(from, uid))));
            Assert.Equal(LedgerIntegrityRules.MaxTokenAccounts, to.TokenAccounts!.Count);
        });

        /// <summary>
        /// 990 of the owner's own tokens and ten pairs that do not add up: the wallet's own Recover() names the ten pairs and brings
        /// all ten of the reserve's tokens.
        /// </summary>
        [Fact]
        public async Task OwnTokensBesideTenPairs_TheWalletsRecover_BringsAllTen() => await AtTheOverflowHeight(true, async height =>
        {
            const string password = "a password for this";
            var (reserve, recovery, restoreCode, honest) = AFullRecoveryAddressOfPairs(password, 10, LedgerIntegrityRules.MaxTokenAccounts - 10, 10);
            await Apply(await TheWalletsRecover(restoreCode, reserve, password), height);
            var (to, from) = (Row(recovery), Row(reserve));
            Assert.All(honest, uid => Assert.Equal((5M, 0M), (Of(to, uid), Of(from, uid))));
            Assert.All(Enumerable.Range(0, LedgerIntegrityRules.MaxTokenAccounts - 10), i => Assert.Equal(i + 1M, Of(to, Dust(i))));   // the owner's own stay
            // The ten pairs left for them: each one entry on the reserve, its 1.5 and the address's largest amount less 1 together
            // the largest amount (the 0.5 past it is what the cap cuts off), and none on the address.
            Assert.All(Enumerable.Range(0, 10), i =>
            {
                Assert.Equal((0M, decimal.MaxValue), (Of(to, Pair(i)), Of(from, Pair(i))));
                Assert.Single(from.TokenAccounts!, t => t.SmartContractUID == Pair(i));
                Assert.DoesNotContain(to.TokenAccounts!, t => t.SmartContractUID == Pair(i));
            });
            Assert.Equal(LedgerIntegrityRules.MaxTokenAccounts, to.TokenAccounts!.Count);
        });

        /// <summary>
        /// A throw while the balances move, of the kind a transaction's data causes on every node, between the reserve's debit and the
        /// recovery address's credit (a seam: no input reaches that point). From the height the NFT, the token contract and the vBTC
        /// move all the same, and the block counts as applied with no fault of the node; below it they stayed. Either way what the
        /// throw cuts off is lost: the reserve's row was written without its VFX and its token, and the recovery address's row was
        /// never credited.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AThrowInTheBalances_StillMovesTheNftTheTokenContractAndTheVbtc(bool rule) => await AtTheOverflowHeight(rule, async height =>
        {
            var accounts = StateData.GetAccountStateTrei();
            var reserve = Row(_reserve);
            reserve.TokenAccounts = new List<TokenAccount> { Entry("a1:1", 5M) };
            accounts.UpdateSafe(reserve);
            accounts.InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 7M, Nonce = 0 });
            OwnedByTheReserve(_reserve);
            var priorFailedAt = StateData.BlockStartFailedAtHeight;
            var ran = 0;
            StateData.BeforeRecoveryCreditForTests = () => { ran++; throw new InvalidOperationException("a balance that does not convert"); };
            try
            {
                await Apply(RecoverNaming(), height);                                          // asserts the block counts as applied
                Assert.Equal(1, ran);
                Assert.False(StateData.LastApplyHadNodeLocalFault);
                var (to, from) = (Row(_recoveryAddress), Row(_reserve));
                Assert.Equal((7M, 0M, 0M), (to.Balance, from.Balance, from.LockedBalance));    // the VFX the throw cut off is gone
                Assert.Equal((0M, 0M), (to.TokenAccounts?.Sum(t => t.Balance) ?? 0M, Of(from, "a1:1")));   // and the token
                var owned = WhatTheReserveOwned(_recoveryAddress, _reserve);
                var expected = rule ? _recoveryAddress : _reserve;
                Assert.Equal((expected, expected), (owned.Nft, owned.Contract));
                Assert.Equal(rule ? new[] { 0.01M, 0M } : new[] { 0M, 0.01M }, owned.Vbtc);
            }
            finally
            {
                StateData.BeforeRecoveryCreditForTests = null;
                StateData.BlockStartFailedAtHeight = priorFailedAt;
            }
        });

        /// <summary>
        /// The owner names two entries to leave, the planted one first and then an honest one of which the reserve holds 2 already:
        /// the planted one leaves for "a1:1", capped on the reserve, and the honest one for "a2:1", its 999 added to the reserve's 2. No
        /// entry is on neither row, and no other token's sum over the two rows changes.
        /// </summary>
        [Fact]
        public async Task AnHonestEntryNamedAfterAPlantedOne_GoesOntoTheReserve_AndNoEntryIsLost() => await AtTheOverflowHeight(true, async height =>
        {
            const string password = "a password for this";
            var (reserve, recovery, restoreCode) = APlantedPairOnAFullRecoveryAddress(password);
            var row = Row(reserve);
            row.TokenAccounts!.Add(Entry("a2:1", 5M));
            row.TokenAccounts!.Add(Entry(Dust(998), 2M));
            StateData.GetAccountStateTrei().UpdateSafe(row);
            var before = SumsBesideThePair(recovery, reserve);
            var ids = Row(recovery).TokenAccounts!.Concat(Row(reserve).TokenAccounts!).Select(t => t.SmartContractUID).ToHashSet();

            await Apply(await TheWalletsRecover(restoreCode, reserve, password, "a1:1, a2:1", $"p:1, {Dust(998)}"), height);

            var (to, from) = (Row(recovery), Row(reserve));
            Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
            Assert.Equal((5M, 0M), (Of(to, "a2:1"), Of(from, "a2:1")));
            Assert.Equal((0M, 1001M), (Of(to, Dust(998)), Of(from, Dust(998))));
            Assert.Equal((0M, decimal.MaxValue), (Of(to, "p:1"), Of(from, "p:1")));
            var after = SumsBesideThePair(recovery, reserve);
            Assert.All(before, b => Assert.Equal(b.Value, after[b.Key]));
            var held = to.TokenAccounts!.Concat(from.TokenAccounts!).Where(t => t.Balance > 0M).Select(t => t.SmartContractUID).ToHashSet();
            Assert.All(ids, id => Assert.Contains(id, held));                                   // every entry is on a row
        });

        /// <summary>
        /// From the height an entry that leaves for a token named to come, where the reserve holds some of it already, is added to
        /// the reserve's balance when the sum fits.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_AnEntryThatLeaves_IsAddedToWhatTheReserveHolds() => await AtTheOverflowHeight(true, async height =>
        {
            Fill(_reserve, _recoveryAddress, "a1:1");
            var row = Row(_reserve);
            row.TokenAccounts!.Add(Entry(Dust(7), 2M));
            StateData.GetAccountStateTrei().UpdateSafe(row);
            await Apply(RecoverNaming((new[] { "a1:1" }, new[] { Dust(7) })), height);
            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
            Assert.Equal((0M, 10M), (Of(to, Dust(7)), Of(from, Dust(7))));                     // 8 from the address, 2 already there
            Assert.Single(from.TokenAccounts!, t => t.SmartContractUID == Dust(7));
        });

        /// <summary>The check before a sum answers as the addition does, at and around half the largest amount and at its top.</summary>
        [Fact]
        public void TheCheckBeforeASum_AnswersAsTheAdditionDoes()
        {
            const decimal half = 39_614_081_257_132_168_796_771_975_167M;
            var values = new[] { 0M, 0.4M, 1M, 1.5M, 5M, half - 1M, half - 0.5M, half, half + 1M, decimal.MaxValue - 1M, decimal.MaxValue, -half, -decimal.MaxValue };
            foreach (var a in values)
                foreach (var b in values)
                {
                    bool adds;
                    try { _ = a + b; adds = true; } catch (OverflowException) { adds = false; }
                    Assert.True(adds == LedgerIntegrityRules.AddsWithoutOverflow(a, b), $"{a} + {b}");
                }
        }

        /// <summary>
        /// The vault's ledger kept in its own collection (from VaultLedgerHeight, as on a chain whose ledgers have moved): from the
        /// height the token that would pass the largest amount stays on the reserve, and the reserve's vBTC moves to the recovery
        /// address all the same; below it nothing moved.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WithTheLedgerMoved_ATokenThatWouldPassTheLargestAmountStays_AndTheVbtcMoves(bool rule) => await AtTheOverflowHeight(rule, async height =>
        {
            var prior = Globals.VaultLedgerHeight;
            Globals.VaultLedgerHeight = height - 5;
            try
            {
                HoldingTheLargestAmount();
                VaultLedgerStore.MoveAll(height - 5);
                Assert.True(SmartContractStateTrei.GetSmartContractState(Vault)!.LedgerMoved);
                Assert.Equal(new[] { 0M, 0.01M }, VbtcOfBoth());

                await Apply(RecoverNaming(), height);

                var (to, from) = (Row(_recoveryAddress), Row(_reserve));
                Assert.Equal((decimal.MaxValue, 0.8M), (Of(to, "big:1"), Of(from, "big:1")));
                Assert.Equal(rule ? new[] { 0.01M, 0M } : new[] { 0M, 0.01M }, VbtcOfBoth());
                Assert.True(SmartContractStateTrei.GetSmartContractState(Vault)!.LedgerMoved);
                Assert.Equal(rule ? (5M, 0M) : (0M, 5M), (Of(to, "a1:1"), Of(from, "a1:1")));
            }
            finally { Globals.VaultLedgerHeight = prior; }
        });

        /// <summary>
        /// The heights as Marigold has them: tokens named in a Recover() and the overflow rule from the same height. The block before
        /// it the wallet names nothing, the planted pair's sum throws and nothing moves but what came before it; from the height the
        /// wallet names the planted entry, it leaves capped on the reserve, "a1:1" comes, and the NFT, the token contract and the vBTC move.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AtMarigoldsHeights_TheBlockBeforeAndTheBlockOfActivation(bool atActivation)
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight, Globals.RecoveryTokensNamedHeight);
            var activation = Math.Max(Globals.PathAuditRulesHeight, Gate) + 20;
            var height = atActivation ? activation : activation - 1;
            Globals.ValidatorBondHeight = long.MaxValue;
            Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = activation - 10;
            Globals.RecoveryTokensNamedHeight = Globals.RecoveryOverflowStaysHeight = activation;
            Globals.LastBlock = new Block { Height = height - 1 };
            try
            {
                const string password = "a password for this";
                var (reserve, recovery, restoreCode) = APlantedPairOnAFullRecoveryAddress(password);
                var tx = await TheWalletsRecover(restoreCode, reserve, password);
                Assert.Equal(atActivation, JObject.Parse(tx.Data)["Tokens"] != null);
                await Apply(tx, height);

                var (to, from) = (Row(recovery), Row(reserve));
                var owned = WhatTheReserveOwned(recovery, reserve);
                if (atActivation)
                {
                    Assert.Equal((recovery, recovery, 0.01M), (owned.Nft, owned.Contract, owned.Vbtc[0]));
                    Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
                    Assert.Equal((0M, decimal.MaxValue), (Of(to, "p:1"), Of(from, "p:1")));
                }
                else
                {
                    Assert.Equal((reserve, reserve, 0.01M), (owned.Nft, owned.Contract, owned.Vbtc[1]));
                    Assert.Equal((0M, 5M), (Of(to, "a1:1"), Of(from, "a1:1")));
                    Assert.Equal((decimal.MaxValue - 1M, 1.5M), (Of(to, "p:1"), Of(from, "p:1")));
                }
            }
            finally { (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight, Globals.RecoveryTokensNamedHeight) = prior; }
        }
    }
}
