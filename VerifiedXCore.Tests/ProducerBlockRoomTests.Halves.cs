using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The rest lane's own part among its two kinds of rows: those that may read contract code (the readers: mints, vault
    /// creations, sales, token and NFT transfers, bridge locks) and the others. While both wait each kind has half of it, and
    /// then either takes what the other leaves, so neither keeps the other out of a block, however many of it wait.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        private static readonly long RestPart = MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Rest);

        /// <summary>
        /// Tops the pool up through the hub method peers call: rows that read no code (<paramref name="kinds"/> in turn: a RESERVE
        /// transaction or a shop's, neither with Data) to <paramref name="restKb"/>, and padded payments to <paramref name="paymentsKb"/>.
        /// </summary>
        private static async Task PeersTopUp(HashSet<string> others, int restKb, int paymentsKb, params string[] kinds)
        {
            var pool = TransactionData.GetPool().FindAll().ToList();
            var rest = pool.Where(t => others.Contains(t.Hash)).Sum(MempoolSizeUtility.CandidateBytes);
            var payments = pool.Where(t => t.TransactionType == TransactionType.TX).Sum(MempoolSizeUtility.CandidateBytes);
            var reserveSender = Funded(1M);
            var nonce = 0;
            for (var i = 0; rest < restKb * 1024L; i++)
            {
                var shop = kinds[i % kinds.Length] == "shop";
                if (!shop && nonce == 100) (reserveSender, nonce) = (Funded(1M), 0); // a sender may have 150 waiting
                var by = shop ? Funded(1M) : reserveSender; // a block takes one shop transaction of a sender
                var tx = Sign(new Transaction { FromAddress = by.Address, ToAddress = shop ? "DecShop_Base" : "Reserve_Base", Amount = 0.0M, Nonce = shop ? 0 : nonce++,
                    TransactionType = shop ? TransactionType.DSTR : TransactionType.RESERVE }, by, Now - 200);
                Assert.True(await PeerTakes(tx), "a row that reads no code is taken");
                others.Add(tx.Hash);
                rest += PooledBytes(tx);
            }
            while (payments < paymentsKb * 1024L)
            {
                var tx = Pay(Funded(), 0, Now - 200, size: 27_000);
                Assert.True(await PeerTakes(tx), "a payment is taken");
                payments += PooledBytes(tx);
            }
        }

        /// <summary>Proposals, the tip moving on after each: what each took, after <paramref name="before"/> ran.</summary>
        private async Task<List<List<Transaction>>> Blocks(int count, Func<int, Task> before)
        {
            var blocks = new List<List<Transaction>>();
            for (var block = 1; block <= count; block++)
            {
                await before(block);
                blocks.Add(await Proposed());
                foreach (var t in blocks[^1]) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash); // a block takes them
                MempoolEvictionUtility.InvalidateAdmissionStats();
                if (block < count) await NextTip();
            }
            return blocks;
        }

        /// <summary>A mint whose code takes a fifth of a block's read allowance.</summary>
        private static Transaction AHeavyMintAt(decimal times)
        {
            var minter = Funded();
            var uid = NewContractUid();
            return SignAtFee(new Transaction { FromAddress = minter.Address, ToAddress = minter.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = HeavyBody(uid, minter.Address, 1, 0), MD5List = "NA" } }) }, minter, times, Now - 20);
        }

        /// <summary>A sale whose function does nothing: valid, a reader, and it reads nothing.</summary>
        private static Transaction AnEmptySale(decimal times)
        {
            var by = Funded();
            return SignAtFee(new Transaction { FromAddress = by.Address, ToAddress = by.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_SALE,
                Data = JsonConvert.SerializeObject(new { Function = "Nothing()" }) }, by, times, Now - 30);
        }

        /// <summary>Withdrawal requests of <paramref name="count"/> holders of a new vault, one each.</summary>
        private static List<Transaction> WithdrawalsOf(string vault, int count)
        {
            var holders = Enumerable.Range(0, count).Select(_ => Funded()).ToList();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = vault, OwnerAddress = Funded().Address, ContractData = VbtcTestContracts.VbtcV2ContractData,
                SCStateTreiTokenizationTXes = holders.Select(h => new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = h.Address, Amount = 0.0011M }).ToList()
            });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = Guid.NewGuid().ToString("N"), SmartContractUID = vault, KeyUID = vault, CreatedAtVfxHeight = Tip,
                Holders = holders.Take(13).Select(h => h.Address).ToList(), HealthyHolders = 13, MinSigners = 9
            });
            return holders.Select(h => Sign(new Transaction
            {
                FromAddress = h.Address, ToAddress = h.Address, Amount = 0.0M, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault,
                    BTCAddress = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", Amount = 0.001M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
            }, h, Now - 60)).ToList();
        }

        /// <summary>
        /// 44 contract transactions, half at the smallest fee and half at fifty times it (small mints, a heavy one and a vault
        /// creation of about 200 KB each), beside more rows that read no code than the rest lane's part holds and a full payments
        /// lane, topped up before every block, all through the hub: the mints are in at once, and the creations, which half the
        /// part does not hold, in the blocks of even height.
        /// </summary>
        [Theory]
        [InlineData("reserve")]
        [InlineData("reserve", "shop")]
        public async Task ContractTransactions_BesideRowsThatReadNoCode_AreInWithinFourBlocks(params string[] kinds)
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1; // a vault's creation may be up to 256 KB
                var readers = new List<Transaction>();
                foreach (var times in new[] { 1M, 50M })
                {
                    for (var i = 0; i < 20; i++) readers.Add(AMintAt(times));
                    readers.Add(AHeavyMintAt(times));
                    readers.Add(AVaultCreation(440, times));
                }
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, kinds); // older than the readers
                foreach (var t in readers) Assert.True(await PeerTakes(t));

                var blocks = await Blocks(4, _ => PeersTopUp(others, 270, 1_100, kinds));

                var hashes = blocks.Select(b => b.Select(t => t.Hash).ToHashSet()).ToList();
                foreach (var t in readers.Where(t => t.TransactionType == TransactionType.NFT_MINT)) Assert.Contains(t.Hash, hashes[0]);
                foreach (var t in readers) Assert.Contains(hashes, b => b.Contains(t.Hash));
                Assert.All(blocks.Where((_, i) => i % 2 == 0), b => Assert.True(b.Where(t => others.Contains(t.Hash)).Sum(PooledBytes) > RestPart / 2 - 1_024));
            }
            finally { Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        /// <summary>
        /// A vault creation of about 200 KB at the smallest fee, and in every block a small sale that pays more than it does,
        /// beside the same crowd: in blocks of even height the first place goes to a reader larger than half the part, so the
        /// creation is in within two blocks.
        /// </summary>
        [Fact]
        public async Task AVaultCreation_BesideASmallReaderThatPaysMoreInEveryBlock_IsInWithinTwoBlocks()
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var creation = AVaultCreation(440);
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve");
                Assert.True(await PeerTakes(creation));

                var blocks = await Blocks(2, async _ =>
                {
                    await PeersTopUp(others, 270, 1_100, "reserve");
                    var sale = AnEmptySale(1_000M);
                    Assert.True(sale.Fee > creation.Fee);
                    Assert.True(await PeerTakes(sale));
                });

                Assert.Contains(blocks.SelectMany(b => b), t => t.Hash == creation.Hash);
                Assert.All(blocks, b => Assert.Contains(b, t => others.Contains(t.Hash)));
            }
            finally { Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        /// <summary>
        /// A vault creation of a quarter to half the part at fifty times the smallest fee, and in every block a new one at that
        /// fee, beside the same crowd: of about a quarter of the part or less in blocks of odd height, where it takes the first
        /// place, and of about 200 KB in blocks of even height. There the first place goes by the fee among all readers larger
        /// than a quarter of the part, so the better paid creation is in within two blocks.
        /// </summary>
        [Theory]
        [InlineData(180, 125)] // about 83 KB, and about 57 KB in blocks of odd height
        [InlineData(270, 20)] // about 124 KB, and about 10 KB
        public async Task ACreationOfAQuarterToHalfThePart_BesideCheapCreationsInEveryBlock_IsInWithinTwoBlocks(int holders, int oddHolders)
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var creation = AVaultCreation(holders, 50M);
                Assert.InRange(PooledBytes(creation), RestPart / 4 + 1, RestPart / 2);
                Assert.True(await PeerTakes(creation));
                var others = new HashSet<string>();

                var blocks = await Blocks(2, async _ =>
                {
                    await PeersTopUp(others, 270, 1_100, "reserve");
                    var cheap = AVaultCreation((Tip + 1) % 2 == 0 ? 440 : oddHolders, 1M);
                    Assert.True(cheap.Fee < creation.Fee / 10);
                    Assert.True(await PeerTakes(cheap));
                });

                Assert.Contains(blocks.SelectMany(b => b), t => t.Hash == creation.Hash);
            }
            finally { Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        /// <summary>
        /// More sales that read nothing, at the smallest fee, than the readers' half holds, older than ten mints that pay twice
        /// the smallest fee: a reader is placed by the larger of its share of the reads and of the room, so the sales pay for
        /// their room and the mints, which pay more for theirs, are in the first block.
        /// </summary>
        [Fact]
        public async Task SalesThatReadNothing_DoNotGoBeforeMintsThatPayMoreForTheirShare()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve");
                long bytes = 0;
                while (bytes < RestPart / 2 + 20_000) { var sale = AnEmptySale(1M); Assert.True(await PeerTakes(sale)); bytes += PooledBytes(sale); }
                var mints = Enumerable.Range(0, 10).Select(_ => AMintAt(2M)).ToList();
                foreach (var m in mints) Assert.True(await PeerTakes(m));

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(mints, m => Assert.Contains(m.Hash, chosen));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// The same sales and ten mints at five times the smallest fee right after a restart, when this node has counted no row's
        /// reads: the sales, with hardly any Data, still pay for their room, and the mints are in the first block.
        /// </summary>
        [Fact]
        public async Task AfterARestart_SalesThatReadNothing_DoNotGoBeforeMintsThatPayMoreForTheirShare()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve");
                long bytes = 0;
                while (bytes < RestPart / 2 + 20_000) { var sale = AnEmptySale(1M); Assert.True(await PeerTakes(sale)); bytes += PooledBytes(sale); }
                var mints = Enumerable.Range(0, 10).Select(_ => AMintAt(5M)).ToList();
                foreach (var m in mints) Assert.True(await PeerTakes(m));
                VerifiedXCore.Trillium.ContractAdmissionReads.Forget();
                CandidateFacts.ForgetAllForTests();
                Assert.Null(VerifiedXCore.Trillium.ContractAdmissionReads.BlockUnitsOf(mints[0].Hash));

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(mints, m => Assert.Contains(m.Hash, chosen));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Readers at the smallest fee, mints small and heavy or sales that read nothing, more in every block than their half holds,
        /// beside withdrawals and rows that read no code: the readers take no more than their half and the corner a payment of
        /// 27,000 bytes leaves of the shared room, and the withdrawals, held to neither half, keep a turn for each of the others'
        /// and of the readers'.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReadersAtTheSmallestFee_LeaveTheOthersTheirHalf_AndTheWithdrawalsTheirTurns(bool sales)
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var withdrawals = WithdrawalsOf(TokenUid(3100), 160);
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve");
                await PoolWhileLive(withdrawals);
                var readers = new HashSet<string>();
                long reader = 0;

                var blocks = await Blocks(2, async _ =>
                {
                    await PeersTopUp(others, 270, 1_100, "reserve");
                    foreach (var t in Enumerable.Range(0, sales ? 200 : 120).Select(i => sales ? AnEmptySale(1M) : i % 40 == 0 ? AHeavyMintAt(1M) : AMintAt(1M)))
                    {
                        Assert.True(await PeerTakes(t));
                        readers.Add(t.Hash);
                        reader = PooledBytes(t);
                    }
                });

                var taken = withdrawals.Select(t => t.Hash).ToHashSet();
                foreach (var block in blocks)
                {
                    Assert.InRange(block.Where(t => readers.Contains(t.Hash)).Sum(PooledBytes), 1, RestPart / 2 + 28_000);
                    Assert.True(block.Where(t => others.Contains(t.Hash) || taken.Contains(t.Hash)).Sum(PooledBytes) >= RestPart / 2 - 2_048);
                }
                var turns = RestPart / (PooledBytes(withdrawals[0]) + reader + 660); // a withdrawal, a reader and one of the others a turn
                Assert.True(blocks[0].Count(t => taken.Contains(t.Hash)) >= Math.Min(turns, withdrawals.Count), $"{blocks[0].Count(t => taken.Contains(t.Hash))} of {turns}");
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// With one kind waiting in the rest lane, more of it than the part holds, there is nothing to share: it is offered in the
        /// lane's order, and has the whole part.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WithOneKindWaiting_ItHasTheWholePart_InTheLanesOrder(bool readers)
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                await PeersTopUp(new HashSet<string>(), readers ? 0 : 300, 1_100, "reserve", "shop");
                if (readers) for (long bytes = 0; bytes < 300 * 1024;) { var t = AMintAt(1M); Assert.True(await PeerTakes(t)); bytes += PooledBytes(t); }
                var cut = new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock.Hash);
                var order = TransactionData.RestTurns(cut.Order(MempoolSizeUtility.Lane.Rest)).Select(t => t.Tx).ToList();
                if (readers) // the first place, by the fee
                {
                    var first = cut.Order(MempoolSizeUtility.Lane.Rest).OrderByDescending(t => t.Fee).First();
                    order.Remove(first);
                    order.Insert(0, first);
                }
                var room = new MempoolSizeUtility.LaneBudget();
                var expected = new List<string>();
                foreach (var tx in order)
                    if (room.HasRoom(MempoolSizeUtility.Lane.Rest, cut.SizeOf(tx), ownPart: true)) { room.Add(MempoolSizeUtility.Lane.Rest, cut.SizeOf(tx)); expected.Add(tx.Hash); }
                var offered = new List<string>();
                TransactionData.FullCheckingForTests = tx => { if (tx.TransactionType != TransactionType.TX) offered.Add(tx.Hash); };

                await Proposed();

                Assert.Equal(expected, offered.Take(expected.Count));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// A sender's row that reads no code, then its mint at fifty times the smallest fee, then its token transfer: whether room
        /// is left for the first or not, and when the closing passes free room that is filled again, no block takes a later one
        /// before an earlier one, and all are in within a few blocks.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASendersRowsOfBothKinds_KeepTheirOrder(bool refilled)
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var (token, spentToken) = (TokenUid(41), TokenUid(42));
                Token(token);
                Token(spentToken);
                var others = new HashSet<string>();
                await PeersTopUp(others, 300, 1_100, "reserve");
                if (refilled)
                {
                    // Two transfers of which the holder covers one and a half: the closing passes leave the second out.
                    var spender = AKey();
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
                    {
                        Key = spender.Address, Balance = 1M, Nonce = 0,
                        TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(spentToken, "T", "T", 1.5M, 2, 0) },
                    });
                    foreach (var i in new[] { 0, 1 })
                    {
                        var spend = SignAtFee(Transfer(spender, spentToken, AKey().Address, Now - 100 + i, 20_000), spender, 60M, Now - 100 + i);
                        Pooled(spend);
                        MempoolEvictionUtility.NoteInserted(spend);
                    }
                }
                var sender = Holder(token);
                var cheap = Sign(new Transaction { FromAddress = sender.Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.RESERVE }, sender, Now - 20);
                var uid = NewContractUid();
                var mint = SignAtFee(new Transaction { FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0.0M, Nonce = 1, TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, sender.Address, null, name: "Plain"), MD5List = "NA" } }) }, sender, 50M, Now - 19);
                var transfer = Transfer(sender, token, AKey().Address, Now - 18);
                transfer.Nonce = 2;
                transfer = Sign(transfer, sender, Now - 18);
                var rows = new[] { cheap, mint, transfer };
                foreach (var t in rows) Assert.True(await PeerTakes(t));

                var blocks = await Blocks(4, _ => PeersTopUp(others, 300, 1_100, "reserve"));

                var next = 0;
                foreach (var block in blocks)
                {
                    var nonces = block.Where(t => t.FromAddress == sender.Address).Select(t => (int)t.Nonce).OrderBy(n => n).ToList();
                    Assert.Equal(Enumerable.Range(next, nonces.Count), nonces);
                    next += nonces.Count;
                }
                Assert.Equal(rows.Length, next);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Mints at ten times the smallest fee that their full check refuses for now, together more than the readers' half, beside
        /// forty others at the smallest fee and the crowd: only what a block takes holds room, so the forty are in the first block.
        /// </summary>
        [Fact]
        public async Task ReadersRefusedAtTheirCheck_TakeNoRoomFromTheOtherReaders()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve");
                var refused = Enumerable.Range(0, 100).Select(_ => AMintAt(10M)).ToList();
                var mints = Enumerable.Range(0, 40).Select(_ => AMintAt(1M)).ToList();
                Assert.True(refused.Sum(PooledBytes) > RestPart / 2);
                foreach (var t in refused.Concat(mints)) Assert.True(await PeerTakes(t));
                var hashes = refused.Select(t => t.Hash).ToHashSet();
                TransactionData.FullCheckRefusalForTests = t => hashes.Contains(t.Hash) ? "refused for now" : null;

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(mints, m => Assert.Contains(m.Hash, chosen));
                Assert.False(chosen.Overlaps(hashes));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// A new vault creation of about 200 KB at ten times the smallest fee in every block, beside a full payments lane and
        /// fewer or more rows that read no code than half the part: in a block of odd height the block has no room for it, so it
        /// holds no smaller reader back there, and forty mints at the smallest fee are in within two blocks.
        /// </summary>
        [Theory]
        [InlineData(110)]
        [InlineData(270)]
        public async Task ANewLargeCreationInEveryBlock_DoesNotKeepSmallMintsOut(int restKb)
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var others = new HashSet<string>();
                await PeersTopUp(others, restKb, 1_100, "reserve");
                var mints = Enumerable.Range(0, 40).Select(_ => AMintAt(1M)).ToList();
                foreach (var m in mints) Assert.True(await PeerTakes(m));

                var blocks = await Blocks(2, async _ =>
                {
                    await PeersTopUp(others, restKb, 1_100, "reserve");
                    foreach (var __ in new[] { 1, 2 }) Assert.True(await PeerTakes(AVaultCreation(440, 10M)));
                });

                var taken = blocks.SelectMany(b => b).Select(t => t.Hash).ToHashSet();
                Assert.All(mints, m => Assert.Contains(m.Hash, taken));
            }
            finally { Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        /// <summary>
        /// Twenty holders' transfers, each of its own token, beside more mints at 1.2 times the smallest fee than their half holds and a
        /// full payments lane: the ten whose owners chose twice the smallest fee are in the first block, and of
        /// the ten at the smallest fee some still wait.
        /// </summary>
        [Fact]
        public async Task TokenTransfersWhoseOwnersChoseAHigherFee_GoBeforeMintsThatPayLess()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Transaction TransferAt(int i, bool chosen)
                {
                    var token = TokenUid(600 + i);
                    Token(token);
                    var by = Holder(token);
                    var tx = Transfer(by, token, AKey().Address, Now - 100 + i);
                    var smallest = tx.Fee;
                    (tx.Fee, tx.Hash, tx.Signature) = (0, null!, null!); // as the wallet has it when it works out the fee
                    tx.Fee = FeeCalcService.CalculateTXFee(tx, chosen ? smallest * 2 : null, out var refusal);
                    Assert.Null(refusal);
                    Assert.Equal(chosen ? smallest * 2 : smallest, tx.Fee);
                    tx.Build();
                    tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Priv, by.Pub);
                    return tx;
                }
                var smallestFee = Enumerable.Range(0, 10).Select(i => TransferAt(i, false)).ToList();
                var chosenFee = Enumerable.Range(10, 10).Select(i => TransferAt(i, true)).ToList();
                foreach (var t in smallestFee.Concat(chosenFee)) Assert.True(await PeerTakes(t));
                await PeersTopUp(new HashSet<string>(), 0, 1_100, "reserve");
                for (long bytes = 0; bytes < 300 * 1024;) { var m = AMintAt(1.2M); Assert.True(await PeerTakes(m)); bytes += PooledBytes(m); }

                var taken = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(chosenFee, t => Assert.Contains(t.Hash, taken));
                Assert.Contains(smallestFee, t => !taken.Contains(t.Hash));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Waiting: twenty small mints and a heavy one at twenty times the smallest fee, and a vault creation of about 200 KB. In
        /// every block comes one Transfer() of a stored vault at the smallest fee, its Data padded to half the part in blocks of
        /// odd height and to nearly all of it in blocks of even height, beside the crowd: it pays more in all than each mint and
        /// less for its share, and in blocks of even height more in all than the creation. The mints are in at once, and the
        /// creation in the first block of even height; in the next one, with no large reader but the padded call, the rows that
        /// read no code have their half.
        /// </summary>
        [Fact]
        public async Task OneLargeContractCallInEveryBlock_AtTheSmallestFee_DoesNotKeepBetterPaidOnesOut()
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                Transaction Move(string vault, long bytes)
                {
                    var owner = Funded();
                    SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = vault, OwnerAddress = owner.Address, MinterAddress = owner.Address, ContractData = VbtcTestContracts.VbtcV2ContractData });
                    Transaction Padded(int pad) => Sign(new Transaction
                    {
                        FromAddress = owner.Address, ToAddress = AKey().Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.TKNZ_TX,
                        Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = vault, Data = VbtcTestContracts.VbtcV2ContractData, Locators = "NA", MD5List = "NA", Pad = new string('p', pad) } }),
                    }, owner, Now - 20);
                    return Padded((int)(bytes - PooledBytes(Padded(0)) - 8));
                }
                var mints = Enumerable.Range(0, 20).Select(_ => AMintAt(20M)).Append(AHeavyMintAt(20M)).ToList();
                var creation = AVaultCreation(440, 1.1M);
                foreach (var t in mints.Append(creation)) Assert.True(await PeerTakes(t));
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve");

                var blocks = await Blocks(4, async i =>
                {
                    await PeersTopUp(others, 270, 1_100, "reserve");
                    var even = (Tip + 1) % 2 == 0;
                    var move = Move(TokenUid(4200 + i), even ? 255 * 1024 : RestPart / 2);
                    Assert.InRange(PooledBytes(move), (even ? 255 * 1024 : RestPart / 2) - 64, even ? 255 * 1024 : RestPart / 2);
                    Assert.True(move.Fee > mints.Max(m => m.Fee) && move.Fee > creation.Fee == even, $"{mints.Max(m => m.Fee)} {move.Fee} {creation.Fee}");
                    Assert.True(await PeerTakes(move), "a padded move is taken");
                });

                var first = blocks[0].Select(t => t.Hash).ToHashSet();
                Assert.All(mints, m => Assert.Contains(m.Hash, first));
                Assert.Contains(blocks[1], t => t.Hash == creation.Hash);
                Assert.True(blocks[3].Where(t => others.Contains(t.Hash)).Sum(PooledBytes) > RestPart / 2 - 1_024);
            }
            finally { Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        /// <summary>
        /// The owner's Transfer() of a stored vault with 440 key holders carries the vault's code, about 200 KB, and nothing else to
        /// speak of: beside the crowd, and beside a small sale in every block that pays more, it is in within two blocks.
        /// </summary>
        [Fact]
        public async Task ALargeVaultsTransfer_IsInWithinTwoBlocks()
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var owner = Funded();
                var (_, vault, code, _) = SmartContractDeployBinding.ReadPayload(AVaultCreation(440, 1M, owner).Data);
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = vault, OwnerAddress = owner.Address, MinterAddress = owner.Address, ContractData = code });
                var transfer = Sign(new Transaction
                {
                    FromAddress = owner.Address, ToAddress = AKey().Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.TKNZ_TX,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = vault, Data = code, Locators = "NA", MD5List = "NA" } }),
                }, owner, Now - 20);
                Assert.InRange(PooledBytes(transfer), RestPart / 2, RestPart);
                Assert.True(await PeerTakes(transfer));
                var others = new HashSet<string>();

                var blocks = await Blocks(2, async _ =>
                {
                    await PeersTopUp(others, 270, 1_100, "reserve");
                    var sale = AnEmptySale(1_000M);
                    Assert.True(sale.Fee > transfer.Fee);
                    Assert.True(await PeerTakes(sale));
                });

                Assert.Contains(blocks.SelectMany(b => b), t => t.Hash == transfer.Hash);
            }
            finally { Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        /// <summary>
        /// Eight senders' token transfer at the smallest fee, then a mint of each at fifty times it, beside others' earlier
        /// transfers of that token, more mints at five times the smallest fee than the part holds and a full payments lane. The
        /// lane is taken a contract at a time, so a mint can stand before its sender's transfer there: none goes in without it.
        /// </summary>
        [Fact]
        public async Task ASendersMint_DoesNotGoInBeforeItsEarlierTransfer_OfAnotherContract()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var token = TokenUid(77);
                Token(token);
                await PeersTopUp(new HashSet<string>(), 5, 1_100, "reserve");
                for (var i = 0; i < 20; i++) Assert.True(await PeerTakes(Transfer(Holder(token), token, AKey().Address, Now - 100 + i)));
                for (long bytes = 0; bytes < 300 * 1024;)
                {
                    var t = AMintAt(5M, Now - 60);
                    Assert.True(await PeerTakes(t));
                    bytes += PooledBytes(t);
                }
                var pairs = new List<(Transaction Transfer, Transaction Mint)>();
                for (var i = 0; i < 8; i++)
                {
                    var (sender, uid) = (Holder(token), NewContractUid());
                    var transfer = Transfer(sender, token, AKey().Address, Now - 30);
                    var mint = SignAtFee(new Transaction { FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0.0M, Nonce = 1, TransactionType = TransactionType.NFT_MINT,
                        Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, sender.Address, null, name: "Plain"), MD5List = "NA" } }) }, sender, 50M, Now - 29);
                    Assert.True(await PeerTakes(transfer));
                    Assert.True(await PeerTakes(mint));
                    pairs.Add((transfer, mint));
                }

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(pairs, p => Assert.True(chosen.Contains(p.Transfer.Hash) || !chosen.Contains(p.Mint.Hash)));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Sixteen senders' small mint at fifty times the smallest fee, then a heavy one of each at the smallest, beside more mints
        /// at five times that fee than the part holds. The lane is taken a contract at a time, so a later mint can stand before
        /// the earlier one there: each earlier one is placed by its own price, and all are in the first block.
        /// </summary>
        [Fact]
        public async Task ASendersEarlierMint_IsPlacedByItsOwnPrice_NotByItsLaterOnes()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                await PeersTopUp(new HashSet<string>(), 270, 1_100, "reserve");
                for (long bytes = 0; bytes < 300 * 1024;) { var t = AMintAt(5M, Now - 60); Assert.True(await PeerTakes(t)); bytes += PooledBytes(t); }
                var earlier = new List<Transaction>();
                for (var i = 0; i < 16; i++)
                {
                    var by = Funded();
                    Transaction Mint(long nonce, bool heavy, decimal times)
                    {
                        var uid = NewContractUid();
                        return SignAtFee(new Transaction { FromAddress = by.Address, ToAddress = by.Address, Amount = 0.0M, Nonce = nonce, TransactionType = TransactionType.NFT_MINT,
                            Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = heavy ? HeavyBody(uid, by.Address, 1, 0) : VbtcTestContracts.BuildContractData(uid, by.Address, null, name: "Plain"), MD5List = "NA" } }) }, by, times, Now - 30 + nonce);
                    }
                    var (first, second) = (Mint(0, false, 50M), Mint(1, true, 1M));
                    Assert.True(await PeerTakes(first));
                    Assert.True(await PeerTakes(second));
                    earlier.Add(first);
                }

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(earlier, t => Assert.Contains(t.Hash, chosen));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Withdrawals and rows that read no code, more than the part holds: one small sale that waits beside them takes its own
        /// place and no more. The withdrawals use neither half up, so the others have the places they have without the sale.
        /// </summary>
        [Fact]
        public async Task OneWaitingReader_TakesNoPlacesFromTheOthersBesideWithdrawals()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve");
                await PoolWhileLive(WithdrawalsOf(TokenUid(3200), 260));

                var without = (await Proposed()).Count(t => others.Contains(t.Hash));
                var sale = AnEmptySale(1M);
                Assert.True(await PeerTakes(sale));
                var with = await Proposed();

                Assert.Contains(with, t => t.Hash == sale.Hash);
                Assert.InRange(with.Count(t => others.Contains(t.Hash)), without - 3, without + 3);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Rows can use the lane's time or checks up and take little room, or none: three heavy mints at the smallest fee that take
        /// half a second each to check, or more rows that read no code than the lane has checks, all refused for now. Each kind
        /// has half the lane's time and checks as it has half its room, so the other kind's rows are in.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneKindsChecks_DoNotUseUpTheOtherKindsHalf(bool slowReaders)
        {
            var priorChecks = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var others = new HashSet<string>();
                await PeersTopUp(others, slowReaders ? 300 : 200, 1_100, slowReaders ? "reserve" : "shop");
                var readers = Enumerable.Range(0, slowReaders ? 3 : 20).Select(_ => slowReaders ? AHeavyMintAt(1M) : AMintAt(1M)).ToList();
                foreach (var m in readers) Assert.True(await PeerTakes(m));
                if (slowReaders) SlowChecksOf(readers, 500);
                else
                {
                    TransactionData.FullCheckRefusalForTests = t => others.Contains(t.Hash) ? "refused for now" : null;
                    MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 4 * 200; // the lane's part of them: fewer than the refused rows
                    Assert.True(others.Count > 200);
                }

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.InRange(readers.Count(m => chosen.Contains(m.Hash)), slowReaders ? 1 : readers.Count, readers.Count);
                if (slowReaders) Assert.InRange(others.Count(chosen.Contains), 0.9 * RestPart / 660, others.Count); // nearly all the part holds
            }
            finally { MempoolSizeUtility.MaxCandidatesCheckedPerBlock = priorChecks; RestoreLanes(); }
        }

        /// <summary>
        /// With nonces enforced the pool takes only the next of a sender's transactions. One sender's transfer of a token that twenty
        /// others also move, its mint at fifty times the smallest fee and a row that reads no code, sent one after another or waiting
        /// together since before that rule, beside more mints at five times that fee than the part holds: the proposal checks none
        /// before an earlier one, a peer takes and applies every block, and all three are applied within five. Those that waited
        /// together keep waiting while the earlier ones go in.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WithNoncesEnforced_BlocksApplyASendersRowsOfBothKinds_InTheirOrder(bool waitedTogether)
        {
            var priorNonces = Globals.TXHeightRule4;
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var token = TokenUid(43);
                Token(token);
                var others = new HashSet<string>();
                await PeersTopUp(others, 5, 1_100, "shop");
                for (var i = 0; i < 20; i++) Assert.True(await PeerTakes(Transfer(Holder(token), token, AKey().Address, Now - 100 + i)));
                for (long bytes = 0; bytes < 300 * 1024;) { var t = AMintAt(5M, Now - 60); Assert.True(await PeerTakes(t)); bytes += PooledBytes(t); }
                var (sender, to, uid) = (Holder(token), AKey().Address, NewContractUid());
                var rows = new[]
                {
                    Transfer(sender, token, to, Now - 20),
                    SignAtFee(new Transaction { FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0.0M, Nonce = 1, TransactionType = TransactionType.NFT_MINT,
                        Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, sender.Address, null, name: "Plain"), MD5List = "NA" } }) }, sender, 50M, Now - 19),
                    Sign(new Transaction { FromAddress = sender.Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = 2, TransactionType = TransactionType.RESERVE }, sender, Now - 18),
                };
                if (waitedTogether) foreach (var t in rows) Assert.True(await PeerTakes(t));
                Globals.TXHeightRule4 = Tip - 1;
                var offered = new List<long>();
                TransactionData.FullCheckingForTests = tx => { if (tx.FromAddress == sender.Address) offered.Add(tx.Nonce); };

                var next = 0;
                for (var block = 1; block <= 5 && next < rows.Length; block++)
                {
                    await PeersTopUp(others, 5, 1_100, "shop");
                    foreach (var t in rows.Skip(next).Where(t => !InPool(t))) Assert.Equal(t.Nonce == next, await PeerTakes(t));
                    offered.Clear();

                    var own = (await CraftAndRelay()).Transactions.Where(t => t.FromAddress == sender.Address).ToList();

                    Assert.Equal(Enumerable.Range(next, offered.Count).Select(n => (long)n), offered);
                    if (own.Count > 0) Assert.NotEmpty(offered);
                    if (own.Count > 0) Assert.Equal(rows[next++].Hash, Assert.Single(own).Hash);
                    Assert.Equal(next, StateData.GetSpecificAccountStateTrei(sender.Address)!.Nonce);
                    if (waitedTogether) Assert.All(rows.Skip(next), t => Assert.True(InPool(t), $"nonce {t.Nonce} waits after {next} were applied"));
                }
                Assert.Equal(rows.Length, next);
                Assert.NotNull(SmartContractStateTrei.GetSmartContractState(uid));
                Assert.Equal(1M, Assert.Single(StateData.GetSpecificAccountStateTrei(to)!.TokenAccounts!).Balance);
            }
            finally { Globals.TXHeightRule4 = priorNonces; RestoreLanes(); }
        }

        /// <summary>
        /// A reserve's transaction and its later Recover() wait together as nonces come to be enforced. While a Recover() may be
        /// taken its reserve's others are withheld; this one is what the Recover() waits for, so it is in the first block and the
        /// Recover() in the second.
        /// </summary>
        [Fact]
        public async Task WithNoncesEnforced_ARecover_DoesNotKeepTheTransactionItWaitsForOut()
        {
            var priorNonces = Globals.TXHeightRule4;
            try
            {
                ClockStandsStill();
                await Start();
                var reserve = AReserve();
                var (earlier, recover) = (ReserveRow(reserve, 0, Now - 20, 0), Recover(reserve, nonce: 1, timestamp: Now - 10));
                foreach (var t in new[] { earlier, recover }) Assert.True(await PeerTakes(t));
                Globals.TXHeightRule4 = Tip - 1;

                foreach (var t in new[] { earlier, recover })
                    Assert.Equal(t.Hash, Assert.Single((await CraftAndRelay()).Transactions.Where(x => x.FromAddress == reserve.Address)).Hash);
            }
            finally { Globals.TXHeightRule4 = priorNonces; RestoreLanes(); }
        }

        /// <summary>
        /// A sender's payment and its later vault creation of about 200 KB wait together as nonces come to be enforced, beside
        /// more rows that read no code than the part holds and a full payments lane. Offered at the first place of the block that
        /// takes the payment, the creation waits for its nonce alone: it may take that place again, and does at the next even height.
        /// </summary>
        [Fact]
        public async Task WithNoncesEnforced_ALargeCreationThatWaitedForItsNonce_TakesTheFirstPlaceNext()
        {
            var (priorNonces, priorSize) = (Globals.TXHeightRule4, Globals.VbtcVaultTxSizeHeight);
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                if (Tip % 2 == 0) await NextTip(); // the next height is even
                var sender = Funded();
                var (payment, creation) = (Pay(sender, 0, Now - 30), AVaultCreation(440, 1M, sender, nonce: 1));
                foreach (var t in new[] { payment, creation }) Assert.True(await PeerTakes(t));
                Globals.TXHeightRule4 = Tip - 1;
                var others = new HashSet<string>();

                var blocks = new List<List<Transaction>>();
                for (var i = 0; i < 3; i++)
                {
                    await PeersTopUp(others, 270, 1_100, "shop");
                    blocks.Add((await CraftAndRelay()).Transactions.ToList());
                }

                Assert.Contains(blocks[0], t => t.Hash == payment.Hash);
                Assert.Contains(blocks[2], t => t.Hash == creation.Hash);
            }
            finally { (Globals.TXHeightRule4, Globals.VbtcVaultTxSizeHeight) = (priorNonces, priorSize); RestoreLanes(); }
        }

        /// <summary>
        /// A block crafted with the crowd, a full payments lane and twenty mints waiting holds the mints, keeps within its room,
        /// and a peer takes and applies it.
        /// </summary>
        [Fact]
        public async Task ABlockThatSharesThePart_IsTakenByAPeer()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var others = new HashSet<string>();
                await PeersTopUp(others, 270, 1_100, "reserve", "shop");
                var mints = Enumerable.Range(0, 20).Select(_ => AMintAt(1M)).ToList();
                foreach (var m in mints) Assert.True(await PeerTakes(m));
                var counted = TransactionData.GetPool().FindAll().ToDictionary(t => t.Hash, MempoolSizeUtility.CandidateBytes);

                var block = await CraftAndRelay();

                Assert.All(mints, m => Assert.Contains(block.Transactions, t => t.Hash == m.Hash));
                Assert.True(block.Transactions.Where(t => counted.ContainsKey(t.Hash)).Sum(t => counted[t.Hash]) <= MempoolSizeUtility.PriorityLaneBytes * 1.005M);
                Assert.All(mints, m => Assert.NotNull(SmartContractStateTrei.GetSmartContractState(CandidateFacts.Of(m).CreationInText!)));
            }
            finally { RestoreLanes(); }
        }
    }
}
