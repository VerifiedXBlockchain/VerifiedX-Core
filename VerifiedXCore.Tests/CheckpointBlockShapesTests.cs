using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whole epochs of full blocks that ordinary transactions can write, each written again or anew in every block: the folds keep
    /// up with them, so nothing is left to the checkpoint, and every value is the one built whole. Each shape at a scale: the
    /// rows a block writes and the budget both divided by it (CHECKPOINT_SHAPES=full runs them at 1, a full block's rows).
    /// Blocks applied by the node's own UpdateTreis, the rows written at their heights.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointBlockShapesTests : CheckpointBlockApplyHarness
    {
        public CheckpointBlockShapesTests(ITestOutputHelper output) : base(output) { }

        private static int Scale(int small) => Environment.GetEnvironmentVariable("CHECKPOINT_SHAPES") == "full" ? 1 : small;
        private static readonly List<string> Vaults = Enumerable.Range(0, 25).Select(v => Uid($"vault{v}")).ToList();
        private static VaultLedgerEntry Ledger(long height, int i, string tag) =>
            new() { Id = VaultLedgerStore.EntryId(Vaults[i % 25], Address($"{tag} {i}")), ContractUid = Vaults[i % 25], Address = Address($"{tag} {i}"), Balance = 0.0001M * (height % 7 + 1), LastModifiedHeight = height };

        private async Task<Applied> AnEpoch(int blocks, Action<long, int> write)
        {
            await Apply(Gate + 1);
            var (taken, built) = (CheckpointAccumulator.LaterTakenInForTests, CheckpointAccumulator.BuiltWholeForTests);
            double dearest = 0;
            for (var h = Gate + 2; h <= Gate + Epoch; h++)
            {
                var a = await Apply(h);
                dearest = Math.Max(dearest, a.CpuMs);
                var i = (int)(h - (Gate + Epoch - blocks));
                if (i >= 0 && i < blocks) write(h, i);
            }
            var last = await Apply(Gate + Epoch + 1);
            Out.WriteLine($"SHAPE {last.Listed:N0} rows and {CheckpointAccumulator.LaterTakenInForTests - taken:N0} large keys left to the checkpoint: {last.StartMs / 1000:N2} s, CPU {last.CpuMs / 1000:N2} s; dearest start CPU {dearest / 1000:N2} s; budget {CheckpointAccumulator.FoldBudget:N0}");
            Assert.Equal(0, last.Listed);
            Assert.Equal(0, CheckpointAccumulator.LaterTakenInForTests - taken);
            Assert.Equal(built, CheckpointAccumulator.BuiltWholeForTests);
            CommitmentIsTheOneBuiltWhole(Gate + Epoch);
            return last;
        }

        /// <summary>
        /// 384 contracts of 28 vote topics (each about four ledger rows' time) written for the first time in each of 48 blocks,
        /// beside 14,000 ledger rows a block.
        /// </summary>
        [Fact]
        public async Task ContractsOf28Topics_FirstWrittenInEveryBlock_BesideLedgerRows()
        {
            var scale = Scale(48);
            CheckpointAccumulator.FoldBudget /= scale;
            var (contracts, ledger) = (384 / scale, 14_000 / scale);
            await AnEpoch(48, (h, i) => At(h, () =>
            {
                for (var c = 0; c < contracts; c++) SeedTokenAt(Uid($"c{h}-{c}"), Address("owner"), 28, h);
                VaultLedgerStore.Entries().InsertBulk(Enumerable.Range(0, ledger).Select(k => Ledger(h, k, $"r{h}")));
            }));
        }

        /// <summary>
        /// 1,756 accounts of 60 tokens and 9,225 ledger rows a block, each key written in two blocks of the 48, half an epoch apart.
        /// </summary>
        [Fact]
        public async Task AccountsOf60Tokens_AndLedgerRows_EachWrittenTwice()
        {
            var scale = Scale(24);
            CheckpointAccumulator.FoldBudget /= scale;
            var (accounts, ledger, sets) = (1_756 / scale, 9_225 / scale, 24);
            var tokens = Enumerable.Range(0, 60).Select(t => TokenAccount.CreateTokenAccount(Uid($"tok{t}"), $"Token number {t}", $"TK{t}", 5M, 2, Seed)).ToList();
            AccountStateTrei Holder(int i, decimal balance) => new() { Id = 1_000_000 + i, Key = Address($"holder {i}"), Balance = balance, StateRoot = "root", TokenAccounts = tokens };
            var trei = StateData.GetAccountStateTrei();
            At(Seed, () => Assert.Equal(accounts * sets, trei.InsertBulkSafe(Enumerable.Range(0, accounts * sets).Select(i => Holder(i, 1M)).ToList())));
            await AnEpoch(48, (h, i) => At(h, () =>
            {
                var set = i % sets;
                foreach (var k in Enumerable.Range(set * accounts, accounts)) Assert.True(trei.UpdateSafe(Holder(k, 1M + h)));
                var rows = Enumerable.Range(set * ledger, ledger).Select(k => Ledger(h, k, "twice")).ToList();
                if (i < sets) VaultLedgerStore.Entries().InsertBulk(rows); else Assert.Equal(rows.Count, VaultLedgerStore.Entries().Update(rows));
            }));
        }

        /// <summary>
        /// 3,800 vaults of three validators, the contract row of each written again in every one of 48 blocks by 380 transfers over 25
        /// vaults each, beside the transfers' 19,000 ledger rows and 380 payers' accounts a block.
        /// </summary>
        [Fact]
        public async Task VaultsOfThreeValidators_WrittenAgainInEveryBlock_BesideTheirTransfersRows()
        {
            var scale = Scale(48);
            CheckpointAccumulator.FoldBudget /= scale;
            var (vaults, ledger, payers) = (3_800 / scale, 19_000 / scale, 380 / scale);
            string Body(int i) => VbtcTestContracts.VaultContractData(Uid($"v{i}"), Address("owner"), "bc1p" + new string('q', 58), new string('a', 64), isS3C: true,
                snapshot: Enumerable.Range(0, 3).Select(v => Address($"validator {v}")).ToList(),
                dkgProof: string.Concat(Enumerable.Range(0, 27).Select(r => Convert.ToHexString(System.Security.Cryptography.SHA512.HashData(BitConverter.GetBytes(i * 100 + r))))));
            var scs = SmartContractStateTrei.GetSCST();
            At(Seed, () => { for (var v = 0; v < vaults; v++) scs.InsertSafe(new SmartContractStateTrei { SmartContractUID = Uid($"v{v}"), OwnerAddress = Address("owner"), MinterAddress = Address("owner"), ContractData = Body(v) }); });
            var work = CheckpointAccumulator.WorkOf(DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI).FindAll().First());
            Out.WriteLine($"a vault's contract row: {work} units");
            var trei = StateData.GetAccountStateTrei();
            await AnEpoch(48, (h, i) => At(h, () =>
            {
                foreach (var c in scs.FindAll().ToList()) { c.OwnerAddress = Address($"owner {h % 3}"); Assert.True(scs.UpdateSafe(c)); }
                VaultLedgerStore.Entries().InsertBulk(Enumerable.Range(0, ledger).Select(k => Ledger(h, k, $"x{h}")));
                Assert.Equal(payers, trei.InsertBulkSafe(Enumerable.Range(0, payers).Select(k => new AccountStateTrei { Id = 3_000_000 + i * payers + k, Key = Address($"payer {h} {k}"), Balance = 1M, StateRoot = "root" }).ToList()));
            }));
        }

        private static void SeedTokenAt(string uid, string owner, int topics, long h) =>
            SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = uid, OwnerAddress = owner, MinterAddress = owner, IsToken = true, ContractData = VbtcTestContracts.PlainNftContractData,
                TokenDetails = new TokenDetails
                {
                    TokenName = "Heavy", TokenTicker = "HVY", ContractOwner = owner, TokenVoting = true, DecimalPlaces = 2,
                    TokenTopicList = Enumerable.Range(0, topics).Select(t => new TokenVoteTopic
                    {
                        SmartContractUID = uid, TopicUID = $"{t:D8}1700000000", TopicName = new string('n', 128), TopicDescription = new string('d', 1600),
                        MinimumVoteRequirement = 1, BlockHeight = h, TokenHolderCount = 1, TopicCreateDate = 1_700_000_000, VotingEndDate = 1_900_000_000,
                    }).ToList(),
                },
            });
    }
}
