using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ReserveRecoveryInTurnTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(36)]
        [InlineData(37)]
        public void Settlement_ATurnWithoutRoomComesFirstInTheNextBlock(int ahead)
        {
            var tokens = Enumerable.Range(0, 1000).Select(i => TokenAccount.CreateTokenAccount(Uid(i), "Name", "TICK", 1M, 2, 1000)).ToList();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Payee, StateRoot = "", TokenAccounts = tokens });
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            var older = Enumerable.Range(0, 3_000).Select(i => Unpaid(i, "xRBXfirst")).ToList();
            foreach (var row in older) row.ToAddress = Else;
            rows.InsertBulk(older);
            rows.InsertBulk(Enumerable.Range(0, ahead).Select(i => Unpaid(10_000 + i, $"xRBXnext{i:D8}", 2, TransactionType.NFT_TX)));
            var send = Unpaid(900_000, "xRBXzzzz", 2);
            rows.Insert(send);
            var world = new WorldTrei();
            var first = ReserveSettlement.ForBlock(rows, 3, world);
            if (ahead == 0) Assert.Contains(first, r => r.Hash == send.Hash);
            else
            {
                Assert.DoesNotContain(first, r => r.Hash == send.Hash);
                Assert.Contains(ReserveSettlement.ForBlock(rows, 3, world), r => r.Hash == send.Hash);
            }
        }

        [Theory]
        [InlineData(1000, 0)]
        [InlineData(0, 1000)]
        [InlineData(1000, 1000)]
        public void Settlement_EachPaymentCountsBothAccountSizes(int held, int received)
        {
            long AddAccount(string key, int count)
            {
                var tokens = Enumerable.Range(0, count).Select(i =>
                    TokenAccount.CreateTokenAccount(Uid(i), new string('N', 64), new string('T', 16), 1M, 2, 1000)).ToList();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key, StateRoot = "", TokenAccounts = tokens });
                return BlockWriteLimit.Large(LedgerIntegrityRules.TokenAccountsText(tokens), count);
            }

            var units = 1 + AddAccount(Reserve, held) + AddAccount(Payee, received);
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.InsertBulk(Enumerable.Range(0, ReserveSettlement.Units).Select(i => Unpaid(i, Reserve)));
            var part = ReserveSettlement.ForBlock(rows, 2, new WorldTrei());
            Assert.Equal(ReserveSettlement.Units / units, part.Count);
        }

        [Fact]
        public void Settlement_AFirstTurnCanUsePartOfTheHandoverPageWithoutSkippingAnyOfIt()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            var waiting = Enumerable.Range(0, 1_200).Select(i => Unpaid(i, "xRBXfirst")).ToArray();
            waiting[0].TransactionType = TransactionType.NFT_TX;
            rows.InsertBulk(waiting);
            var uid = Uid(900_001);
            SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = uid, OwnerAddress = Else, ContractData = new string('a', ReserveSettlement.Units / 4 * BlockWriteLimit.LargeRowBytes)
            });
            var dear = Unpaid(2_000, "xRBXnext", 2, TransactionType.NFT_TX);
            dear.Data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid } });
            rows.Insert(dear);
            string At(int i) => $"{ChangeOrder.Number(1)}|{ChangeOrder.Number(2)}|{waiting[i].Hash}";
            var world = new WorldTrei { AfterDelayedSend = At(700) };
            var selected = ReserveSettlement.ForBlock(rows, 3, world);
            Assert.Contains(selected, r => r.Hash == dear.Hash);
            var through = 700 + ReserveSettlement.Units / 2 - (int)new BlockWriteLimit.RowSizes(0).OfSettlement(dear);
            Assert.Contains(selected, r => r.Hash == waiting[through].Hash);
            Assert.DoesNotContain(selected, r => r.Hash == waiting[through + 1].Hash);
            Assert.Equal(At(through), world.AfterDelayedSend);
        }

        [Fact]
        public void Settlement_TheLargestAllowedSendFitsInTheFirstTurn()
        {
            // Count three UTF-8 bytes per character and fill even the lists that cannot all be full together.
            string Text(int length) => new string('界', length);
            var topic = new TokenVoteTopic
            {
                TopicUID = Text(LedgerIntegrityRules.MaxTopicIdLength), TopicName = Text(LedgerIntegrityRules.MaxTopicNameLength),
                TopicDescription = Text(LedgerIntegrityRules.MaxTopicDescriptionLength)
            };
            var txBytes = Math.Max(Globals.MaxVbtcVaultTxSizeBytes, LedgerIntegrityRules.DefaultMaxTxSizeBytes);
            var contract = new SmartContractStateTrei
            {
                ContractData = new string('a', txBytes), Locators = new string('a', txBytes), MD5List = new string('a', txBytes),
                PurchaseKeys = Enumerable.Repeat(Text(BtcVaultLedger.MaxSaleKeyLength), BtcVaultLedger.MaxPurchaseKeys).ToList(),
                CancelledSaleBuyers = Enumerable.Repeat(Text(LedgerIntegrityRules.MaxBanAddressLength), BtcVaultLedger.MaxCancelledSaleBuyers).ToList(),
                TokenDetails = new TokenDetails
                {
                    TokenName = Text(LedgerIntegrityRules.MaxTokenNameLength), TokenTicker = Text(LedgerIntegrityRules.MaxTokenTickerLength),
                    TokenTopicList = Enumerable.Repeat(topic, LedgerIntegrityRules.MaxTokenTopics).ToList(),
                    AddressBlackList = Enumerable.Repeat(Text(LedgerIntegrityRules.MaxBanAddressLength), LedgerIntegrityRules.MaxTokenBans).ToList()
                }
            };
            var handover = ReserveSettlement.WithFigure + BlockWriteLimit.Large(txBytes, 0)
                + BlockWriteLimit.UnitsOfHandingOver(contract) - BlockWriteLimit.ContractRow;
            var payment = 1 + 2 * BlockWriteLimit.Large(LedgerIntegrityRules.MaxTokenAccountTextChars + txBytes, LedgerIntegrityRules.MaxTokenAccounts);
            Assert.InRange(Math.Max(handover, payment), 1, ReserveSettlement.Units / 2);
        }

        [Fact]
        public void Settlement_AContractTooLargeForOneBlockStillGoesFirstAndAlone()
        {
            Holding(Reserve, Recovery, 0, 1, 0, 0);
            var uid = Uid((int)Contracts);
            var contract = SmartContractStateTrei.GetSmartContractState(uid);
            contract.ContractData = new string('a', ReserveSettlement.Units / 2 * BlockWriteLimit.LargeRowBytes);
            SmartContractStateTrei.GetSCST().Update(contract);
            var first = Unpaid(1, Reserve, 1, TransactionType.NFT_TX);
            first.Data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, Text = contract.ContractData } });
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.InsertBulk(new[] { first, Unpaid(2, Second) });
            Assert.Equal(first.Hash, Assert.Single(ReserveSettlement.ForBlock(rows, 2, new WorldTrei())).Hash);
        }
    }
}
