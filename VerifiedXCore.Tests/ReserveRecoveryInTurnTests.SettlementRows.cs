using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
