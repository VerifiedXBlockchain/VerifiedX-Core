using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        [Theory]
        [InlineData(32)]
        [InlineData(128)]
        public async Task SenderRoom_AProposalNeverReloadsTheSendersWaitingRowsForEachPayment(int count)
        {
            try
            {
                ClockStandsStill();
                await Start();
                var sender = Funded();
                var start = Now - count;
                for (var nonce = 0; nonce < count; nonce++)
                    Pooled(Pay(sender, nonce, start + nonce));

                var checkedInFull = 0;
                TransactionData.FullCheckingForTests = tx =>
                {
                    if (tx.FromAddress == sender.Address) checkedInFull++;
                };
                var before = TransactionData.WaitingRowsReadForTests;
                var proposal = await TransactionData.ProcessTxPool();
                Assert.Equal(count, checkedInFull);
                Assert.Equal(count, proposal.Count(tx => tx.FromAddress == sender.Address));
                Assert.Equal(before, TransactionData.WaitingRowsReadForTests);
            }
            finally { RestoreLanes(); }
        }

        [Fact]
        public async Task SenderRoom_APeerWithAFullSenderStillTakesTheBlockAndFreesItsPlaces()
        {
            await Start();
            var sender = Funded();
            var payments = Enumerable.Range(0, 200).Select(i => Pay(sender, i)).ToArray();
            var pool = TransactionData.GetPool();
            foreach (var tx in payments.Take(SenderWaitingLimit.Places))
                Pooled(tx);
            Assert.Equal(150, pool.Count(x => x.FromAddress == sender.Address));
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(payments[150], pool, out var refusal));
            Assert.Contains("150", refusal);
            Assert.False(await PeerTakes(payments[150]));
            Assert.False(InPool(payments[150]));

            var block = NextBlock(null, null, payments);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(block.Height, Tip);
            Assert.Equal(0, pool.Count(x => x.FromAddress == sender.Address));
            var next = Pay(sender, 200);
            Assert.True(await PeerTakes(next));
            Assert.True(InPool(next));
        }

        /// <summary>
        /// What a block takes leaves the pool's byte total with it and not at the next recount, so a pool full by bytes has that room for
        /// the next arrival; and the block waits for no recount, which reads the whole pool. A copy that comes back later takes nothing more off.
        /// </summary>
        [Fact]
        public async Task WhatABlockTakes_LeavesTheByteTotalWithIt_AndTheBlockWaitsForNoRecount()
        {
            await Start();
            var sender = Funded();
            var payments = Enumerable.Range(0, 6).Select(i => Pay(sender, i)).ToArray();
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.InvalidateAdmissionStats();
            MempoolEvictionUtility.GetAdmissionStats();
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            using var recounted = new System.Threading.ManualResetEventSlim();
            using var counting = new System.Threading.ManualResetEventSlim();
            try
            {
                foreach (var tx in payments) Assert.True(await PeerTakes(tx));
                Assert.Equal(MempoolEvictionUtility.GetMempoolStats(), MempoolEvictionUtility.GetAdmissionStats());

                // Another removal holds the total for as long as the block takes, as a recount does while it reads the pool.
                Assert.Equal(1, TransactionData.RemoveRefusedFromPool(TransactionData.GetPool(), payments[5]));
                MempoolEvictionUtility.NoteRemovedForTests = () => { counting.Set(); recounted.Wait(TimeSpan.FromMinutes(1)); };
                var recount = Task.Factory.StartNew(() => MempoolEvictionUtility.NoteRemoved(payments[5]), TaskCreationOptions.LongRunning);
                Assert.True(counting.Wait(TimeSpan.FromSeconds(30)));
                var block = Relayed(NextBlock(null, null, payments[..4]));
                var taken = Task.Run(() => BlockValidatorService.ValidateBlock(block, false));
                Assert.Same(taken, await Task.WhenAny(taken, Task.Delay(TimeSpan.FromSeconds(50))));
                Assert.True(await taken);
                recounted.Set();
                await recount;

                Assert.Equal((1, MempoolEvictionUtility.CalculateTransactionSize(TransactionData.GetPool().FindAll().Single())), MempoolEvictionUtility.GetAdmissionStats());
                Assert.False(await PeerTakes(payments[0]));
                TransactionData.ReleasePrivateMempoolNullifiersForTx(payments[0].Hash);
                Assert.Equal(MempoolEvictionUtility.GetMempoolStats(), MempoolEvictionUtility.GetAdmissionStats());
            }
            finally
            {
                recounted.Set();
                MempoolEvictionUtility.NoteRemovedForTests = null;
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        private async Task SecondWaitsForAnotherProposal(Transaction first, Transaction second)
        {
            Assert.True(await PeerTakes(first));
            Assert.True(await PeerTakes(second));
            var proposal = await TransactionData.ProcessTxPool();
            Assert.Contains(proposal, x => x.Hash == first.Hash);
            Assert.DoesNotContain(proposal, x => x.Hash == second.Hash);
            var pool = TransactionData.GetPool();
            Assert.True(pool.Exists(x => x.Hash == second.Hash));

            // A proposal does not commit either row. Without its sibling, the same transaction
            // is still eligible at the same tip.
            Assert.Equal(1, pool.DeleteMany(x => x.Hash == first.Hash));
            MempoolEvictionUtility.NoteRemoved(first);
            Assert.Contains(await TransactionData.ProcessTxPool(), x => x.Hash == second.Hash);
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public async Task AfterAnUpdateTheSameOwnersMoveWaitsInThePool(bool burn, bool budget)
        {
            try
            {
                ClockStandsStill();
                Globals.TypeDefinedFieldsHeight = Globals.OneMovePerContractHeight = 1;
                Globals.ContractBlockReadBudgetHeight = budget ? 1 : long.MaxValue;
                await Start();
                var owner = Funded();
                var now = Now;
                var uid = Guid.NewGuid().ToString("N") + ":" + (now - 100);
                var body = VbtcTestContracts.BuildContractData(uid, owner.Address, null);
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, ContractData = body, MinterAddress = owner.Address, OwnerAddress = owner.Address,
                });
                var update = Sign(new Transaction
                {
                    FromAddress = owner.Address, ToAddress = owner.Address, Nonce = 0, TransactionType = TransactionType.NFT_TX,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Update()", ContractUID = uid, ToAddress = owner.Address, Data = body + " ", MD5List = "NA" } }),
                }, owner, now - 20);
                var to = burn ? owner.Address : AKey().Address;
                var move = Sign(new Transaction
                {
                    FromAddress = owner.Address, ToAddress = to, Nonce = 1, TransactionType = burn ? TransactionType.NFT_BURN : TransactionType.NFT_TX,
                    Data = burn
                        ? JsonConvert.SerializeObject(new[] { new { Function = "Burn()", ContractUID = uid, ToAddress = to } })
                        : JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = to, Data = body, MD5List = "NA" } }),
                }, owner, now - 10);
                await SecondWaitsForAnotherProposal(update, move);
            }
            finally { RestoreLanes(); }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ASecondVoteOrTopicOfTheSenderWaitsOnlyIfValidOnItsOwn(bool creating, bool refusedOnItsOwn)
        {
            var prior = (Globals.TopicAddDeterministicHeight, Globals.VoteTopicRulesHeight, Globals.ValidatorBondHeight);
            try
            {
                ClockStandsStill();
                Globals.TopicAddDeterministicHeight = Globals.VoteTopicRulesHeight = 1;
                await Start();
                var sender = Funded(ValidatorService.ValidatorRequiredAmount() + 2 * Globals.TopicRequiredRBX + 1000M);
                var now = Now;
                var secondUid = Guid.NewGuid().ToString("N");
                Transaction Row(int nonce)
                {
                    var uid = nonce == 1 ? secondUid : Guid.NewGuid().ToString("N");
                    var topic = new TopicTrei
                    {
                        TopicUID = uid, TopicName = "topic", TopicDescription = "description", BlockHeight = Tip,
                        TopicOwnerAddress = creating ? sender.Address : AKey().Address, VoterType = TopicVoterType.Validator,
                        VotingEndDate = DateTime.UtcNow.AddDays(1),
                    };
                    if (creating) topic.TopicOwnerSignature = SignatureService.CreateSignature(uid, sender.Priv, sender.Pub);
                    else Assert.True(TopicTrei.SaveTopic(topic));
                    return Sign(new Transaction
                    {
                        FromAddress = sender.Address, ToAddress = creating ? "Topic_Base" : "Vote_Base", Nonce = nonce,
                        Amount = creating ? Globals.TopicRequiredRBX : 0M, TransactionType = creating ? TransactionType.VOTE_TOPIC : TransactionType.VOTE,
                        Data = creating
                            ? JsonConvert.SerializeObject(new { Function = "TopicAdd()", Topic = topic })
                            : JsonConvert.SerializeObject(new { Function = "TopicVote()", Vote = new Vote { TopicUID = uid, Address = sender.Address, VoteType = VoteType.Yes } }),
                    }, sender, now - 20 + nonce);
                }
                var first = Row(0);
                var second = Row(1);
                if (!refusedOnItsOwn)
                {
                    await SecondWaitsForAnotherProposal(first, second);
                    return;
                }

                Assert.True(await PeerTakes(first));
                Assert.True(await PeerTakes(second));
                // Change state after the quick checks. Neither a closed vote nor a topic that
                // would spend the validator's bond can wait just because it has a sibling.
                var changed = false;
                TransactionData.FullCheckingForTests = tx =>
                {
                    if (tx.Hash != second.Hash) return;
                    if (creating)
                    {
                        Globals.ValidatorBondHeight = 1;
                        var account = StateData.GetSpecificAccountStateTrei(sender.Address)!;
                        account.Balance = ValidatorService.ValidatorRequiredAmount();
                        StateData.GetAccountStateTrei().Update(account);
                        DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                            .Upsert(new ValidatorBondRow { Address = sender.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                        changed = ValidatorBond.SpendRefusal(tx, Tip + 1) != null;
                    }
                    else
                    {
                        var topic = TopicTrei.GetSpecificTopic(secondUid)!;
                        topic.VotingEndDate = DateTime.UtcNow.AddDays(-1);
                        changed = TopicTrei.UpdateTopic(topic);
                    }
                };
                var proposal = await TransactionData.ProcessTxPool();
                Assert.Contains(proposal, x => x.Hash == first.Hash);
                Assert.DoesNotContain(proposal, x => x.Hash == second.Hash);
                Assert.True(changed);
                Assert.False(InPool(second));
            }
            finally
            {
                (Globals.TopicAddDeterministicHeight, Globals.VoteTopicRulesHeight, Globals.ValidatorBondHeight) = prior;
                RestoreLanes();
            }
        }
    }
}
