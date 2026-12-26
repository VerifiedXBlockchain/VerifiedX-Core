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
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Recover() finds what the reserve owns and holds by the reserve's address: a block with one reads no more contracts however many
    /// there are on chain, and moves exactly what going over all of them moved.
    /// </summary>
    public partial class FundLoss03_ReserveRecoverTests
    {
        private static void Others(int count, long height) => SmartContractStateTrei.GetSCST()!.InsertBulk(Enumerable.Range(0, count).Select(i => new SmartContractStateTrei
        {
            SmartContractUID = $"other{height}-{i}:1", OwnerAddress = "xOther" + i % 7, ContractData = "x", Nonce = 0, LastModifiedHeight = height,
            TokenDetails = i % 3 == 0 ? new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = "xOther" + i % 5 } : null,
        }));

        private static void OthersVaults(int count, string from)
        {
            for (var i = 0; i < count; i++)
            {
                var uid = $"{from}{i}:1";
                SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = uid, OwnerAddress = "xOther", ContractData = "x", Nonce = 0 });
                var vault = SmartContractStateTrei.GetSmartContractState(uid)!;
                VaultLedgerStore.Append(vault, new[] { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = "xHolder" + i, Amount = 0.01M } });
                SmartContractStateTrei.UpdateSmartContract(vault);
            }
        }

        /// <summary>With the ledgers in the contracts' documents, and in entries of their own (from Globals.VaultLedgerHeight).</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockWithARecover_ReadsNoMoreContracts_HoweverManyThereAre(bool ledgersMoved) => await AtTheOverflowHeight(true, async height =>
        {
            var priorMove = Globals.VaultLedgerHeight;
            try
            {
                Globals.VaultLedgerHeight = ledgersMoved ? height : long.MaxValue;
                HoldingTheLargestAmount();
                OthersVaults(5, "vaultA");
                if (ledgersMoved) Assert.True(VaultLedgerStore.MoveAll(height) > 0);
                Assert.Equal(ledgersMoved, VaultLedgerStore.MovedInThisState());
                var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI);
                DbContext.DB_SmartContractStateTrei = db;

                async Task<int> Recovered(long at)
                {
                    var tx = RecoverNaming();
                    counted.Clear();
                    await Apply(tx, at);
                    var read = counted.Read(DbContext.RSRV_SCSTATE_TREI) + counted.Read(VaultLedgerStore.CollectionName);
                    Assert.Equal((_recoveryAddress, _recoveryAddress), (SmartContractStateTrei.GetSmartContractState(Nft)!.OwnerAddress, SmartContractStateTrei.GetSmartContractState(OwnedToken)!.TokenDetails!.ContractOwner));
                    Assert.Equal(new[] { 0.01M, 0M }, VbtcOfBoth());
                    return read;
                }

                var few = await Recovered(height);
                // The reserve has it all again, among a few hundred contracts more.
                var nft = SmartContractStateTrei.GetSmartContractState(Nft)!;
                nft.OwnerAddress = _reserve;
                SmartContractStateTrei.UpdateSmartContract(nft);
                var token = SmartContractStateTrei.GetSmartContractState(OwnedToken)!;
                token.TokenDetails!.ContractOwner = _reserve;
                SmartContractStateTrei.UpdateSmartContract(token);
                var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
                VaultLedgerStore.Append(vault, new[] { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = _reserve, Amount = 0.01M }, new() { FromAddress = _recoveryAddress, ToAddress = "-", Amount = -0.01M } });
                SmartContractStateTrei.UpdateSmartContract(vault);
                Fund(_reserve);
                Others(400, 1);
                Others(200, height);
                OthersVaults(60, "vaultB");
                foreach (var (owner, i) in new[] { "Token_Base", "Reserve_Base", "someone.vfx", "zfx_1someone", _reserve + "-", _reserve + "|" }.SelectMany(o => Enumerable.Range(0, 50).Select(i => (o, i)))) // what a transaction can hand a contract to, though no one has it
                    SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei { SmartContractUID = $"{owner}{i}:1", OwnerAddress = owner, ContractData = "x", Nonce = 0, TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = owner } });

                var many = await Recovered(height + 1);
                // (The recovery address has an entry in the vault's ledger the second time: read before the write, and written.)
                Assert.True(many <= few + 2 && few < 30, $"{few} documents with few contracts, {many} with many:\n{string.Join("\n", counted.Plans)}");
            }
            finally { Globals.VaultLedgerHeight = priorMove; }
        });

        /// <summary>However slow its rows are to read, a block reads each once; and on a node whose indexes could not be made it goes over the contracts a few times, not once for each it finds.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockWithARecover_ReadsEachContractOnce_HoweverSlow_AndWithoutItsIndexesToo(bool ledgersMoved) => await AtTheOverflowHeight(true, async height =>
        {
            var priorMove = Globals.VaultLedgerHeight;
            try
            {
                Globals.VaultLedgerHeight = ledgersMoved ? height : long.MaxValue;
                HoldingTheLargestAmount();
                var contracts = SmartContractStateTrei.GetSCST()!;
                for (var i = 0; i < 5; i++)
                {
                    contracts.InsertSafe(new SmartContractStateTrei
                    {
                        SmartContractUID = $"more{i}:1", OwnerAddress = _reserve, ContractData = "x", Nonce = 0, TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = _reserve },
                        SCStateTreiTokenizationTXes = new() { new() { FromAddress = "+", ToAddress = _reserve, Amount = 0.01M } },
                    });
                }
                if (ledgersMoved) Assert.True(VaultLedgerStore.MoveAll(height) > 0);
                var rows = 0;
                ChangeOrder.RowReadForTests = () => { rows++; System.Threading.Thread.Sleep(ChangeOrder.QueryMs / 2 + 5); };
                await Apply(RecoverNaming(), height);
                ChangeOrder.RowReadForTests = null;
                // Seven owned (the NFT and the five, and none of no address), six tokens, and six it holds: as contracts, or as entries.
                Assert.Equal(6 + 6 + 6, rows);
                Assert.Equal(new[] { 0.01M, 0M }, VbtcOfBoth());
                foreach (var contract in All.Where(s => s.SmartContractUID.StartsWith("more", StringComparison.Ordinal)))
                {
                    Assert.Equal((_recoveryAddress, _recoveryAddress), (contract.OwnerAddress, contract.TokenDetails!.ContractOwner));
                    Assert.Equal((0.01M, 0M), (VaultLedgerStore.Balance(contract, _recoveryAddress), VaultLedgerStore.Balance(contract, _reserve)));
                }

                foreach (var (collection, index) in new[] { (DbContext.RSRV_SCSTATE_TREI, SmartContractStateTrei.OwnerIndexName), (DbContext.RSRV_SCSTATE_TREI, SmartContractStateTrei.TokenOwnerIndexName),
                    (DbContext.RSRV_SCSTATE_TREI, SmartContractStateTrei.NamedIndexName), (VaultLedgerStore.CollectionName, VaultLedgerStore.HolderIndexName) })
                    Assert.True(DbContext.DB_SmartContractStateTrei.GetCollection(collection).DropIndex(index), index);
                var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI);
                DbContext.DB_SmartContractStateTrei = db;
                Others(300, 1);
                Fund(_reserve);
                await Apply(RecoverNaming(), height + 1);
                var (read, all) = (counted.Read(DbContext.RSRV_SCSTATE_TREI), SmartContractStateTrei.GetSCST()!.Count());
                Assert.InRange(read, all, 6 * all);
            }
            finally { ChangeOrder.RowReadForTests = null; Globals.VaultLedgerHeight = priorMove; }
        });

        // ── The same contracts as before ────────────────────────────────────────────────────────────────────────

        private static List<SmartContractStateTrei> All => SmartContractStateTrei.GetSCST()!.FindAll().ToList();

        /// <summary>Texts the store may take for <paramref name="address"/>, and others near it.</summary>
        private static List<string?> Spellings(string address) => new()
        {
            address, address, address.ToLowerInvariant(), address.ToUpperInvariant(), address.Insert(5, "\u200b"), address + "\u00ad", "\u200d" + address, address + "\0", // the store reads these alike
            address + new string('\u200b', 200), new string('\u00ad', 125) + address.ToLowerInvariant(),                                                                    // these too, past what the index holds
            "\ud8000", address + "\ud800", address + "\n", "\u212a" + address, address.Replace("x", "\ud800"),                                                                   // half a character, which is stored as another
            address + "|", address + "|5", address + "|0000000000000000005|0000000000000000009", address + " ", address + "x", address[..^1], address[1..],
            "|" + address, address.Replace('x', '\u0445'), "stra\u00dfe", "strasse", "", " ", null, new string('z', 300), new string('z', 128), new string('z', 129), "xSomeoneElse",
        };

        private static void AnyContracts(Random random, List<string?> texts, int count, string prefix)
        {
            string? Any() => texts[random.Next(texts.Count)];
            for (var i = 0; i < count; i++)
            {
                var uid = $"{prefix}{(i > 0 && random.Next(12) == 0 ? random.Next(i) : i)}:1";                      // now and then a second document under a UID
                SmartContractStateTrei.GetSCST()!.InsertBulk(new[] { new SmartContractStateTrei
                {
                    SmartContractUID = uid, OwnerAddress = Any()!, ContractData = "x", Nonce = 0, LastModifiedHeight = random.Next(4) * 100_000L,
                    MinterAddress = Any()!, MinterManaged = random.Next(3) > 0,
                    TokenDetails = random.Next(3) == 0 ? null : new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = Any()! },
                    SCStateTreiTokenizationTXes = random.Next(3) == 0 ? null : Enumerable.Range(0, random.Next(8) == 0 ? SmartContractStateTrei.MostRowsNamed + random.Next(-1, 3) : random.Next(4)).Select(_ => new SmartContractStateTreiTokenizationTX
                    {
                        FromAddress = random.Next(2) == 0 ? "+" : Any()!, ToAddress = random.Next(2) == 0 ? "-" : Any()!, Amount = random.Next(-3, 6) * 0.01M,
                    }).ToList(),
                } });
            }
        }

        /// <summary>
        /// The index of the addresses a ledger names has the keys it had under its old name, with a longer text, for every text a row can
        /// have. A store that has the old index opens with the new one.
        /// </summary>
        [Fact]
        public void TheShorterTextOfTheIndexOfNamedAddresses_GivesTheSameKeys_AndTakesTheOldOnesPlace()
        {
            var was = $"ITEMS(IIF(COUNT($.SCStateTreiTokenizationTXes[*]) > {SmartContractStateTrei.MostRowsNamed}, ['{SmartContractStateTrei.ManyRows}'], ARRAY(FILTER("
                + "CONCAT($.SCStateTreiTokenizationTXes[*].FromAddress, $.SCStateTreiTokenizationTXes[*].ToAddress) => IS_MATCH(@, '[^0-9A-Za-z]') = false AND LENGTH(@) > 0 AND LENGTH(@) <= 128))))";
            var texts = Spellings(_reserve).Concat(new[] { "\n", "a\n", "a\r\n", "\na", "a\nb", "\u0661\u0662", "\u00e9", new string('z', 127) + "\n", new string('z', 128) + "\n", new string('z', 127) + "\u200b" }).ToList();
            AnyContracts(new Random(1159), texts, 700, "k");
            LiteDB.ILiteCollection<LiteDB.BsonDocument> Contracts() => DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI);
            var (before, now, keys) = (LiteDB.BsonExpression.Create(was), LiteDB.BsonExpression.Create(SmartContractStateTrei.NamedIndexExpression), new HashSet<LiteDB.BsonValue>());
            foreach (var contract in Contracts().FindAll())
            {
                var given = now.Execute(contract).ToList();
                Assert.Equal(before.Execute(contract).ToList(), given);
                keys.UnionWith(given);
            }
            Assert.True(keys.Count > 10, $"{keys.Count} keys");
            Assert.True(now.Source.Length < before.Source.Length);

            Assert.True(Contracts().DropIndex(SmartContractStateTrei.NamedIndexName));
            Assert.True(Contracts().EnsureIndex("NamedInLedger", was));
            List<SmartContractStateTrei> Holding() => VaultLedgerStore.ContractsHolding(_reserve);
            var held = Ids(Holding()).ToList();
            Assert.NotEmpty(held);
            DbContext.CloseDB();
            DbContext.Initialize();
            var names = DbContext.DB_SmartContractStateTrei.GetCollection("$indexes").FindAll().Where(d => d["collection"] == DbContext.RSRV_SCSTATE_TREI).Select(d => d["name"].AsString).ToList();
            Assert.Contains(SmartContractStateTrei.NamedIndexName, names);
            Assert.DoesNotContain("NamedInLedger", names);
            Assert.Equal(SmartContractStateTrei.NamedIndexName, (string)Contracts().Query().Where(DbQuery.AnyEQ(SmartContractStateTrei.NamedIndexExpression, _reserve)).GetPlan()["index"]["name"]);
            Assert.Equal(held, Ids(Holding()));
        }

        private static readonly Func<List<SmartContractStateTrei>, IEnumerable<long>> Ids = found => found.Select(s => s.Id);

        /// <summary>
        /// The contracts found by the address are those the queries over every contract gave (written here as the recovery had them), in the
        /// same order, for every text an owner, a token's owner or a holder can be in the state.
        /// </summary>
        [Fact]
        public void WhatIsFoundByTheAddress_IsWhatAPassOverEveryContractFound()
        {
            var priorMove = Globals.VaultLedgerHeight;
            var random = new Random(1081);
            try
            {
                Globals.VaultLedgerHeight = long.MaxValue;
                var texts = Spellings(_reserve).Concat(Spellings(_recoveryAddress)).ToList();
                AnyContracts(random, texts, 700, "a");
                var hits = 0;
                void Same()
                {
                    foreach (var asked in texts.Append("xNobody").Where(t => !string.IsNullOrEmpty(t) && t.Length <= 128 && t.All(c => c < 128 && char.IsLetterOrDigit(c))).Select(t => t!).Distinct()) // (a block asks for addresses)
                    {
                        var contracts = SmartContractStateTrei.GetSCST()!;
                        var owned = Ids(contracts.Query().Where(x => x.OwnerAddress == asked).ToList().OrderBy(x => x.Id).ToList()).ToList();
                        var tokens = Ids(contracts.Query().Where(x => x.TokenDetails.ContractOwner == asked).ToList().Where(x => x.TokenDetails != null).OrderBy(x => x.Id).ToList()).ToList();
                        void Alike(string what, List<long> before, List<SmartContractStateTrei> now) => Assert.True(before.SequenceEqual(Ids(now)),
                            $"{what} '{string.Concat(asked.Select(c => c is > ' ' and < '\u007f' ? c.ToString() : $"<{(int)c:x4}>"))}': {string.Join(",", before)} before, {string.Join(",", Ids(now))} now");
                        Alike("owned by", owned, SmartContractStateTrei.OwnedInTheStoresEyes(asked));
                        Alike("tokens of", tokens, SmartContractStateTrei.TokensOwnedInTheStoresEyes(asked));
                        // (What a wallet restores for an address, by the query its restore had.)
                        var restored = Ids(contracts.Find(x => x.OwnerAddress == asked || (x.MinterAddress == asked && x.MinterManaged == true)).OrderBy(x => x.Id).ToList()).ToList();
                        Alike("restored for", restored, SmartContractStateTrei.OwnedOrManagedInTheStoresEyes(asked));
                        Assert.Equal(restored.Count > 0, SmartContractStateTrei.OwnsOrManagesInTheStoresEyes(asked));
                        if (!VaultLedgerStore.MovedInThisState()) // (what a wallet lists and restores; after the move the entries alone are asked)
                            Assert.Equal(All.Where(x => VaultLedgerStore.Names(x, asked)).Select(x => x.Id), SmartContractStateTrei.WithLedgerNaming(asked));
                        var listed = All.Where(x => x.OwnerAddress == asked).Select(x => x.Id).Union(SmartContractStateTrei.WithLedgerNaming(asked)).OrderBy(id => id).ToList();
                        Alike("listed for", listed, SmartContractStateTrei.GetvBTCSmartContracts(asked).Where(c => c.Contract != null).Select(c => c.Contract!).ToList());
                        var half = listed.ElementAtOrDefault(listed.Count / 2);
                        Alike("listed later for", listed.Where(id => id > half).ToList(), SmartContractStateTrei.GetvBTCSmartContracts(asked, half).Where(c => c.Contract != null).Select(c => c.Contract!).ToList());
                        hits += owned.Count + tokens.Count;

                        // (The sweep moved a balance above zero, of the contracts whose ledger names the address.)
                        var holding = All.Where(x => VaultLedgerStore.Names(x, asked)).Where(x => VaultLedgerStore.Balance(x, asked) > 0).ToList();
                        Alike("held by", Ids(holding).ToList(), VaultLedgerStore.ContractsHolding(asked).Where(x => VaultLedgerStore.Balance(x, asked) > 0).ToList());
                        hits += holding.Count;
                    }
                }
                Same();
                Assert.True(hits > 500, $"{hits}");

                Globals.VaultLedgerHeight = 1;
                Assert.True(VaultLedgerStore.MoveAll(1) > 0);
                AnyContracts(random, texts, 100, "b");                            // younger ones still keep their rows until something moves them
                (hits, var before) = (0, hits);
                Same();
                Assert.True(hits > 500, $"{before}, {hits}");
            }
            finally { Globals.VaultLedgerHeight = priorMove; }
        }
    }
}
