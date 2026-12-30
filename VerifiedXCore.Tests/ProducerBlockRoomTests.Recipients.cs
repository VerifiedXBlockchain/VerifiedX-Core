using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        private static async Task PoolWhileLive(IEnumerable<Transaction> rows)
        {
            var before = new ProposalPrecheck(Tip + 1);
            foreach (var tx in rows)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1);
                Assert.True(ok, why);
                Assert.Null(before.DeadReason(tx));
                Pooled(tx);
                CandidateFacts.Note(tx);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TokenRecipientRoomIsCheckedOnceEvenAtTheLimit(bool alreadyHeld)
        {
            var prior = Globals.PathAuditRulesHeight;
            try
            {
                await Start();
                ClockStandsStill();
                Globals.PathAuditRulesHeight = Tip + 1;
                var ids = Enumerable.Range(1, LedgerIntegrityRules.MaxTokenAccounts - 1).Select(TokenUid).ToArray();
                var full = Holder(ids).Address;
                var lastPlace = Holder(ids).Address;
                var uid = TokenUid(2000);
                Token(uid);
                if (alreadyHeld) Token(ids[0]);
                var rows = Enumerable.Range(0, 13).Select(i =>
                {
                    var token = i == 6 && alreadyHeld ? ids[0] : uid;
                    return Transfer(Holder(token), token, i == 6 && !alreadyHeld ? lastPlace : full, Now - 13 + i);
                }).ToList();
                await PoolWhileLive(rows);
                var account = StateData.GetSpecificAccountStateTrei(full)!;
                account.TokenAccounts!.Add(TokenAccount.CreateTokenAccount(TokenUid(2001), "T", "T", 1M, 2, 0));
                StateData.GetAccountStateTrei().UpdateSafe(account);

                var reads = 0;
                DbContext.DB_AccountStateTrei = WatchedStore.InPlaceOf(DbContext.DB_AccountStateTrei, DbContext.RSRV_DB_ASTATE_TREI, (method, name) =>
                {
                    if (method == "Query" && name == DbContext.RSRV_ASTATE_TREI) reads++;
                });
                var check = new ProposalPrecheck(Tip + 1, rows);
                foreach (var tx in rows) Assert.Equal(tx == rows[6], check.DeadReason(tx) == null);
                Assert.Equal(rows.Count + (alreadyHeld ? 1 : 2), reads);
                await OnlyLiveCallChecked(rows, rows[6]);
            }
            finally
            {
                Globals.PathAuditRulesHeight = prior;
                RestoreLanes();
            }
        }

        [Fact]
        public async Task TokenMintNeedsRoomOnTheSender()
        {
            var prior = Globals.PathAuditRulesHeight;
            try
            {
                await Start();
                Globals.PathAuditRulesHeight = Tip + 1;
                var uid = TokenUid(2010);
                var owner = Holder(Enumerable.Range(1, LedgerIntegrityRules.MaxTokenAccounts - 1).Select(TokenUid).ToArray());
                Token(uid);
                var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                contract.TokenDetails!.ContractOwner = owner.Address;
                SmartContractStateTrei.UpdateSmartContract(contract);
                var tx = Sign(new Transaction
                {
                    FromAddress = owner.Address, ToAddress = "Token_Base", Amount = 0.0M, TransactionType = TransactionType.FTKN_TX,
                    Data = JsonConvert.SerializeObject(new { Function = "TokenMint()", ContractUID = uid, FromAddress = owner.Address, ToAddress = "Token_Base", Amount = 1M })
                }, owner);
                await PoolWhileLive(new[] { tx });
                var account = StateData.GetSpecificAccountStateTrei(owner.Address)!;
                account.TokenAccounts!.Add(TokenAccount.CreateTokenAccount(TokenUid(2011), "T", "T", 1M, 2, 0));
                StateData.GetAccountStateTrei().UpdateSafe(account);
                var (valid, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1);
                Assert.False(valid, why);
                Assert.Equal(LedgerIntegrityRules.TokenAccountRoom(owner.Address, uid, Tip + 1), why);
                Assert.NotNull(new ProposalPrecheck(Tip + 1).DeadReason(tx));
            }
            finally { Globals.PathAuditRulesHeight = prior; }
        }

        private static void RecoveryInProgress(Reserve reserve, bool open) =>
            ReserveRecovery.Rows().Upsert(new ReserveRecovery
            {
                Id = ReserveRecovery.IdOf(reserve.Address), Reserve = reserve.Address, Recovery = reserve.Recovery.Address,
                Height = Tip, Open = open, Part = open ? ReserveRecovery.Parts.Contracts : ReserveRecovery.Parts.Done
            });

        [Theory]
        [InlineData("Recover()")]
        [InlineData("Transfer()")]
        [InlineData("TokenTransfer()")]
        public async Task OpenRecoveriesAndOneJustFinished(string function)
        {
            var prior = Globals.BlockWriteLimitHeight;
            try
            {
                await Start();
                ClockStandsStill();
                Globals.BlockWriteLimitHeight = Tip + 1;
                var busy = AReserve();
                var done = AReserve();
                var rows = new List<Transaction>();
                var reserves = new List<Reserve>();
                for (int i = 0; i < 13; ++i)
                {
                    var reserve = i == 6 ? done : function == "Recover()" ? AReserve() : busy;
                    reserves.Add(reserve);
                    var at = Now - 13 + i;
                    var uid = TokenUid(2100 + i);
                    if (function == "Recover()") rows.Add(Recover(reserve, timestamp: at));
                    else if (function == "TokenTransfer()")
                    {
                        Token(uid);
                        rows.Add(Transfer(Holder(uid), uid, reserve.Address, at));
                    }
                    else
                    {
                        var from = Funded();
                        var code = VbtcTestContracts.BuildContractData(uid, from.Address, null, name: "Plain");
                        SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                        {
                            SmartContractUID = uid, OwnerAddress = from.Address, MinterAddress = from.Address, ContractData = code
                        });
                        rows.Add(Sign(new Transaction
                        {
                            FromAddress = from.Address, ToAddress = reserve.Address, Amount = 0.0M, TransactionType = TransactionType.NFT_TX,
                            Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, ToAddress = reserve.Address, Data = code, MD5List = "NA" } })
                        }, from, at));
                    }
                }
                await PoolWhileLive(rows);
                foreach (var r in reserves.Distinct()) RecoveryInProgress(r, true);
                RecoveryInProgress(done, false);
                var reads = 0;
                DbContext.DB_Reserve = WatchedStore.InPlaceOf(DbContext.DB_Reserve, DbContext.RSRV_DB_RESERVE, (method, name) =>
                {
                    if (method == "Query" && name == ReserveRecovery.CollectionName) reads++;
                });
                var check = new ProposalPrecheck(Tip + 1, rows);
                foreach (var tx in rows) Assert.Equal(tx == rows[6], check.DeadReason(tx) == null);
                Assert.Equal(reserves.Distinct().Count(), reads);
                await OnlyLiveCallChecked(rows, rows[6]);
            }
            finally
            {
                Globals.BlockWriteLimitHeight = prior;
                RestoreLanes();
            }
        }
    }
}
