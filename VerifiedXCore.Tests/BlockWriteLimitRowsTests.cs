using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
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
    /// What BlockWriteLimit counts a transaction for is no less than the state rows it really writes: whole blocks by the node's own apply,
    /// every row of the state read before and after each.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockWriteLimitRowsTests : CheckpointBlockApplyHarness
    {
        private readonly (long, long, long, long, long, long, long) _was = Heights;
        private static (long, long, long, long, long, long, long) Heights
        {
            get => (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.BlockWriteLimitHeight, Globals.ValidatorBondHeight, Globals.WithdrawalEscrowHeight);
            set => (Globals.PathAuditRulesHeight, Globals.CsReportV3RulesHeight, Globals.RecoveryOverflowStaysHeight, Globals.ReserveRecoverReadsEveryRowHeight, Globals.BlockWriteLimitHeight, Globals.ValidatorBondHeight, Globals.WithdrawalEscrowHeight) = value;
        }

        private long _next = Gate;
        private int _tx;

        public BlockWriteLimitRowsTests(ITestOutputHelper output) : base(output) => Heights = (500, 500, 500, 500, Gate, long.MaxValue, 500);

        public override void Dispose()
        {
            Heights = _was;
            base.Dispose();
        }

        private Transaction Tx(TransactionType type, string from, string to, decimal amount = 0M, object? data = null, long? unlock = null) => new()
        {
            Hash = $"{++_tx:x64}", TransactionType = type, FromAddress = from, ToAddress = to, Amount = amount, Fee = 0.00001M, Nonce = 0, Timestamp = 1_800_000_000, UnlockTime = unlock, Signature = "s",
            Data = data == null ? null : data as string ?? JsonConvert.SerializeObject(data),
        };

        private static IEnumerable<LiteDatabase> Databases() => typeof(DbContext).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(LiteDatabase)).Select(p => p.GetValue(null) as LiteDatabase)
            .Concat(typeof(DbContext).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(f => f.FieldType == typeof(LiteDatabase)).Select(f => f.GetValue(null) as LiteDatabase))
            .Where(d => d != null).Distinct()!;

        /// <summary>Every row of the chain's state, by its place, as text, with the units one of its size counts for.</summary>
        internal static Dictionary<(string, string), (string Text, long Units)> State()
        {
            var names = StateData.StateCollections().ToHashSet(StringComparer.Ordinal);
            var all = new Dictionary<(string, string), (string, long)>();
            foreach (var db in Databases())
                foreach (var name in db.GetCollectionNames().Where(names.Contains))
                    foreach (var row in db.GetCollection(name).FindAll())
                        all[(name, row["_id"].ToString())] = (row.ToString(), 1 + (row["TokenAccounts"].IsArray ? BlockWriteLimit.Large(0, row["TokenAccounts"].AsArray.Count) : 0));
            return all;
        }

        /// <summary>The rows the next block changes, made or deletes, each with the collection it is in and its units.</summary>
        private async Task<List<(string Name, long Units)>> Changed(params Transaction[] txs)
        {
            foreach (var tx in txs) tx.Height = _next + 1;
            var before = State();
            await Apply(++_next, txs.ToList());
            var after = State();
            return after.Where(r => !before.TryGetValue(r.Key, out var was) || was.Text != r.Value.Text).Select(r => (r.Key.Item1, r.Value.Units)).Concat(before.Keys.Except(after.Keys).Select(k => (k.Item1, 1L))).ToList();
        }

        private const string Payee = "RpayeeA111111111111111111111111111";

        /// <summary>One transaction in a block of its own: it did something beside its sender's row, and no more rows, each by its size, than it counts for.</summary>
        private async Task Holds(string what, Transaction tx, int alsoWrites = 1)
        {
            var units = new BlockWriteLimit.RowSizes(_next + 1).UnitsOf(tx);
            var empty = (await Changed()).Count;                                       // what every block writes, small rows
            var rows = await Changed(tx);
            Out.WriteLine($"{what,-34} {units,5} units, {rows.Count - empty,4} rows: {string.Join(", ", rows.GroupBy(r => r).Select(g => $"{g.Key} {g.Count()}"))}");
            Assert.True(rows.Count - empty >= alsoWrites + 1, $"{what} wrote {rows.Count - empty} rows: it was not applied");
            Assert.True(units >= rows.Sum(r => r.Units) - empty, $"{what} counts for {units} and wrote {rows.Sum(r => r.Units) - empty}: {string.Join(", ", rows.GroupBy(r => r).Select(g => $"{g.Key} {g.Count()}"))}");
        }

        [Fact]
        public async Task PaymentsNamesAndVotes_WriteNoMoreRowsThanTheyCountFor()
        {
            var (a, b) = (Address("a"), Address("b"));
            SeedAccounts(new[] { a, b });
            await Changed();
            await Holds("payment", Tx(TransactionType.TX, a, b, 0.1M));
            await Holds("payment to a new address", Tx(TransactionType.TX, a, Payee, 0.1M));
            await Holds("name", Tx(TransactionType.ADNR, a, "Adnr_Base", data: new { Function = "AdnrCreate()", Name = "aname" }));
            await Holds("name handed on", Tx(TransactionType.ADNR, a, b, data: new { Function = "AdnrTransfer()" }));
            await Holds("name deleted", Tx(TransactionType.ADNR, b, "Adnr_Base", data: new { Function = "AdnrDelete()" }));
            await Holds("bitcoin name", Tx(TransactionType.ADNR, a, "Adnr_Base", data: new { Function = "BTCAdnrCreate()", Name = "bname", BTCAddress = "bc1qx" }));
            var topic = new TopicTrei { TopicUID = "topic1", TopicName = "n", TopicDescription = new string('d', 1600), TopicOwnerAddress = a, TopicOwnerSignature = "s", ValidatorCount = 1 };
            await Holds("topic", Tx(TransactionType.VOTE_TOPIC, a, "Topic_Base", data: new { Function = "TopicAdd()", Topic = topic }));
            await Holds("vote", Tx(TransactionType.VOTE, b, "Vote_Base", data: new { Function = "TopicVote()", Vote = new Vote { TopicUID = "topic1", Address = b, VoteType = VoteType.Yes } }), alsoWrites: 2);
        }

        [Fact]
        public async Task ContractCalls_WriteNoMoreRowsThanTheyCountFor()
        {
            var (a, b, c) = (Address("a"), Address("b"), Address("c"));
            SeedAccounts(new[] { a, b, c });
            await Changed();
            var nft = Uid("nft");
            object[] Call(string function, string uid, object? more = null)
            {
                var call = Newtonsoft.Json.Linq.JObject.FromObject(new { Function = function, ContractUID = uid });
                if (more != null) call.Merge(Newtonsoft.Json.Linq.JObject.FromObject(more));
                return new object[] { call };
            }
            await Holds("mint", Tx(TransactionType.NFT_MINT, a, a, data: Call("Mint()", nft, new { Data = VbtcTestContracts.BuildContractData(nft, a, null), MD5List = "NA" })));
            await Holds("transfer", Tx(TransactionType.NFT_TX, a, b, data: Call("Transfer()", nft, new { ToAddress = b, Data = "x", Locators = "NA", MD5List = "NA" })));
            await Holds("burn", Tx(TransactionType.NFT_BURN, b, b, data: Call("Burn()", nft)));

            var token = Uid("token");
            await Holds("token", Tx(TransactionType.TKNZ_MINT, a, a, data: Call("TokenDeploy()", token, new { Data = VbtcTestContracts.TokenContractData(token, a, 1000), MD5List = "NA" })));
            object Token(string function, object more) => Call(function, token, new { FromAddress = a }).Select(o => { ((Newtonsoft.Json.Linq.JObject)o).Merge(Newtonsoft.Json.Linq.JObject.FromObject(more)); return o; }).First();
            await Holds("token sent", Tx(TransactionType.FTKN_TX, a, b, data: Token("TokenTransfer()", new { ToAddress = b, Amount = 5M })));
            await Holds("token minted", Tx(TransactionType.FTKN_MINT, a, "Token_Base", data: Token("TokenMint()", new { Amount = 5M })));
            await Holds("token burned", Tx(TransactionType.FTKN_BURN, a, "Token_Base", data: Token("TokenBurn()", new { Amount = 5M })));
            await Holds("token paused", Tx(TransactionType.FTKN_TX, a, "Token_Base", data: Token("TokenPause()", new { Pause = true })));
            await Holds("address banned", Tx(TransactionType.FTKN_TX, a, "Token_Base", data: Token("TokenBanAddress()", new { BanAddress = c })));
            var topic = new TokenVoteTopic { SmartContractUID = token, TopicUID = "t1", TopicName = "n", TopicDescription = "d", VotingEndDate = 1_900_000_000, TopicCreateDate = 1_700_000_000 };
            await Holds("token topic", Tx(TransactionType.FTKN_TX, a, "Token_Base", data: Token("TokenVoteTopicCreate()", new { TokenVoteTopic = topic })));
            await Holds("token vote", Tx(TransactionType.FTKN_TX, b, "Token_Base", data: Token("TokenVoteTopicCast()", new { FromAddress = b, TopicUID = "t1", VoteType = VoteType.Yes })));
            await Holds("token handed on", Tx(TransactionType.FTKN_TX, a, "Token_Base", data: Token("TokenContractOwnerChange()", new { ToAddress = b })));

            var sold = Uid("sold");
            await Changed(Tx(TransactionType.NFT_MINT, a, a, data: Call("Mint()", sold, new { Data = VbtcTestContracts.BuildContractData(sold, a, null), MD5List = "NA" })));
            await Holds("sale", Tx(TransactionType.NFT_SALE, a, b, data: new { Function = "Sale_Start()", ContractUID = sold, NextOwner = b, SoldFor = 0.5M, KeySign = "key1", Locators = "NA" }));
            await Holds("sale called off", Tx(TransactionType.NFT_SALE, a, b, data: new { Function = "Sale_Cancel()", ContractUID = sold, KeySign = "key1" }));
            await Changed(Tx(TransactionType.NFT_SALE, a, b, data: new { Function = "Sale_Start()", ContractUID = sold, NextOwner = b, SoldFor = 0.5M, KeySign = "key2", Locators = "NA" }));
            await Holds("sale completed", Tx(TransactionType.NFT_SALE, b, a, data: new
            {
                Function = "Sale_Complete()", ContractUID = sold, Royalty = true, RoyaltyAmount = 0.1M, RoyaltyPaidTo = c, RoyaltyPayTo = c, KeySign = "key2",
                Transactions = new[] { Tx(TransactionType.NFT_SALE, b, a, 0.4M, "1/2"), Tx(TransactionType.NFT_SALE, b, c, 0.1M, "2/2") },
            }), alsoWrites: 3);
        }

        /// <summary>A vault's burn writes each of its holders' positions; a transfer over many vaults two positions of each.</summary>
        [Fact]
        public async Task VaultCalls_WriteNoMoreRowsThanTheyCountFor()
        {
            var holders = Enumerable.Range(0, 60).Select(i => Address("holder" + i)).ToList();
            var (a, owner) = (holders[0], Address("vault owner"));
            SeedAccounts(holders.Append(owner));
            var vaults = Enumerable.Range(0, 25).Select(i => Uid("vault" + i)).ToList();
            SeedVaults(vaults, holders, each: 0.01M);
            await Changed();
            await Changed(MultiTransfer(holders[1], Address("someone"), vaults.Take(1).ToList(), 0));   // (each vault's figures are built once)

            await Holds("vBTC sent", Tx(TransactionType.VBTC_V2_TRANSFER, a, Payee, data: new { Function = "TransferVBTCV2()", ContractUID = vaults[0], FromAddress = a, ToAddress = Payee, Amount = 0.001M }), alsoWrites: 2);
            await Holds("vBTC sent over 25 vaults", MultiTransfer(a, Payee, vaults, 0), alsoWrites: 60);
            await Holds("vBTC withdrawn", Tx(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, a, a, data: new { Function = "VBTCWithdrawalRequest()", ContractUID = vaults[1], BTCAddress = "bc1qx", Amount = 0.001M, FeeRate = 10, UniqueId = "u1" }), alsoWrites: 1);
            await Holds("vBTC withdrawn from 10 vaults", Tx(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, a, a, data: new
            {
                Function = VBTCService.MultiWithdrawalFunction, BTCAddress = "bc1qx", FeeRate = 10, UniqueId = "u2", Inputs = vaults.Skip(2).Take(10).Select(v => new { SCUID = v, Amount = 0.001M }).ToArray(),
            }), alsoWrites: 10);
            await Holds("bridge lock", Tx(TransactionType.VBTC_V2_BRIDGE_LOCK, a, a, data: new
            {
                Function = "VBTCBridgeLock()", ContractUID = vaults[0], LockId = "lock1", Amount = 0.002M, AmountSats = 200_000L, EvmDestination = "0x" + new string('3', 40),
            }), alsoWrites: 2);
            await Holds("bridge unlock", Tx(TransactionType.VBTC_V2_BRIDGE_UNLOCK, a, a, data: new
            {
                Function = "VBTCBridgeUnlock()", ContractUID = vaults[0], LockId = "lock1", Amount = 0.002M, AmountSats = 200_000L, ExitBurnTxHash = "0x" + new string('4', 64),
            }), alsoWrites: 2);
            await Holds("a vault burned", Tx(TransactionType.NFT_BURN, owner, owner, data: new[] { new { Function = "Burn()", ContractUID = vaults[24] } }), alsoWrites: 60);
        }

        /// <summary>Accounts that hold many tokens, whose row is written whole each time: every call counts for each of them it writes, a sale for whom it pays too.</summary>
        [Fact]
        public async Task LargeAccounts_CountForTheirSize_InEveryCallThatWritesThem()
        {
            const string reserve = "xRBXreserveA11111111111111111111AA";
            var (seller, buyer, creator, recovery) = (Address("seller"), Address("buyer"), Address("creator"), Address("recovery"));
            var (sold, token) = (Uid("sold"), Uid("token"));
            At(Seed, () => StateData.GetAccountStateTrei().InsertBulkSafe(new[] { seller, buyer, creator, recovery, reserve }.Select((key, i) => new AccountStateTrei
            {
                Key = key, Balance = 100M, Nonce = 0, StateRoot = "root", RecoveryAccount = key == reserve ? recovery : null,
                TokenAccounts = Enumerable.Range(0, 480).Select(t => TokenAccount.CreateTokenAccount($"{i:x16}{t:x16}:1", "Token", "TK", 1M, 2, 1)).ToList(),
            }).ToList()));
            await Changed();
            await Holds("payment", Tx(TransactionType.TX, seller, buyer, 0.1M));
            await Holds("token", Tx(TransactionType.TKNZ_MINT, seller, seller, data: new[] { new { Function = "TokenDeploy()", ContractUID = token, Data = VbtcTestContracts.TokenContractData(token, seller, 1000), MD5List = "NA" } }));
            await Holds("token sent", Tx(TransactionType.FTKN_TX, seller, buyer, data: new { Function = "TokenTransfer()", ContractUID = token, FromAddress = seller, ToAddress = buyer, Amount = 5M }));
            await Holds("mint", Tx(TransactionType.NFT_MINT, seller, seller, data: new[] { new { Function = "Mint()", ContractUID = sold, Data = VbtcTestContracts.BuildContractData(sold, seller, null), MD5List = "NA" } }));
            await Holds("sale", Tx(TransactionType.NFT_SALE, seller, buyer, data: new { Function = "Sale_Start()", ContractUID = sold, NextOwner = buyer, SoldFor = 0.5M, KeySign = "key1", Locators = "NA" }));
            await Holds("sale completed", Tx(TransactionType.NFT_SALE, buyer, seller, data: new
            {
                Function = "Sale_Complete()", ContractUID = sold, Royalty = true, RoyaltyAmount = 0.1M, RoyaltyPayTo = creator, KeySign = "key1",
                Transactions = new[] { Tx(TransactionType.NFT_SALE, buyer, seller, 0.4M, "1/2"), Tx(TransactionType.NFT_SALE, buyer, creator, 0.1M, "2/2") },
            }), alsoWrites: 3);
            var paid = Tx(TransactionType.TX, reserve, buyer, 1M, unlock: 1_900_000_000);
            await Holds("payment of a reserve", paid, alsoWrites: 2);
            await Holds("called back", Tx(TransactionType.RESERVE, reserve, "Reserve_Base", data: new { Function = "CallBack()", Hash = paid.Hash }), alsoWrites: 2);
            await Holds("recovered", Tx(TransactionType.RESERVE, reserve, "Reserve_Base", data: new { Function = "Recover()", RecoveryAddress = recovery, RecoverySigScript = "s" }), alsoWrites: 2);
        }

        /// <summary>A Recover() counts for what it moves in its own block, the balances; the parts after it are the block's start (ReserveRecoveryInTurnTests).</summary>
        [Fact]
        public async Task WhatAReserveSends_WritesNoMoreRowsThanItCountsFor()
        {
            const string reserve = "xRBXreserveA11111111111111111111AA";
            var recovery = Address("recovery");
            SeedAccounts(new[] { recovery, Payee });
            At(Seed, () =>
            {
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 100M, Nonce = 0, StateRoot = "root" });
                SmartContractStateTrei.GetSCST().InsertBulkSafe(Enumerable.Range(0, 2_000).Select(i => new SmartContractStateTrei { SmartContractUID = Uid("c" + i), OwnerAddress = reserve, ContractData = "x", Nonce = 0 }).ToList());
            });
            await Changed();
            const long later = 1_900_000_000;
            await Holds("registered", Tx(TransactionType.RESERVE, reserve, "Reserve_Base", data: new { Function = "Register()", RecoveryAddress = recovery }), alsoWrites: 0);
            var paid = Tx(TransactionType.TX, reserve, Payee, 1M, unlock: later);
            await Holds("payment of a reserve", paid, alsoWrites: 2);
            await Holds("called back", Tx(TransactionType.RESERVE, reserve, "Reserve_Base", data: new { Function = "CallBack()", Hash = paid.Hash }), alsoWrites: 2);
            var handed = Tx(TransactionType.NFT_TX, reserve, Payee, data: new[] { new { Function = "Transfer()", ContractUID = Uid("c0"), ToAddress = Payee, Data = "x" } }, unlock: later);
            await Holds("contract of a reserve", handed, alsoWrites: 2);
            await Holds("called back", Tx(TransactionType.RESERVE, reserve, "Reserve_Base", data: new { Function = "CallBack()", Hash = handed.Hash }), alsoWrites: 2);
            await Holds("recovered", Tx(TransactionType.RESERVE, reserve, "Reserve_Base", data: new { Function = "Recover()", RecoveryAddress = recovery, RecoverySigScript = "s" }), alsoWrites: 2);
            Assert.InRange((await Changed()).Count, BlockWriteLimit.RecoveryUnitsPerBlock / BlockWriteLimit.ContractRow, BlockWriteLimit.RecoveryUnitsPerBlock);
        }
    }
}
