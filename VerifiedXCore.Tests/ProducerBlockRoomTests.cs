using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whole blocks, crafted by BlockchainData.CraftBlock_V5 as a validator crafts them and taken by a peer
    /// (BlockValidatorService.ValidateBlock): room is taken only by what the producer approves, each lane from its own part
    /// (MempoolSizeUtility.Lane), and room the closing passes free is filled again, so that an ordinary payment and a reserve's
    /// Recover() are not kept out by candidates that fail when checked, wait for the block's contract read allowance, or are
    /// left out by the proposal's closing passes. Transactions enter through the hub method peers call unless a test says
    /// otherwise. Node-local: block validity is unchanged.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ProducerBlockRoomTests : MembershipChainTestBase
    {
        private readonly (long, long, long, long, long, long, long, long, long, long, long, long, long, long) _prior =
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight,
             Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight, Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight,
             Globals.TokenMintRulesHeight, Globals.OneMovePerContractHeight);

        private sealed record Key(PrivateKey Priv, string Pub, string Address);
        private sealed record Reserve(Key Vault, string Address, Key Recovery);

        public ProducerBlockRoomTests()
        {
            Globals.ReserveRecoverRulesHeight = 1;
            ContractAdmissionReads.Forget();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            MempoolEvictionUtility.InvalidateAdmissionStats();
        }

        public override void Dispose()
        {
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight,
             Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight, Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight,
             Globals.TokenMintRulesHeight, Globals.OneMovePerContractHeight) = _prior;
            ContractAdmissionReads.Forget();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            base.Dispose();
        }

        private static long Now => TimeUtil.GetTime();

        private static Key AKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Key(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static Key Funded(decimal balance = 1000M)
        {
            var k = AKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = balance, Nonce = 0 });
            return k;
        }

        private static Reserve AReserve(decimal balance = 1000M)
        {
            Key vault;
            string address;
            do
            {
                vault = AKey();
                address = ReserveAccount.GetHumanAddress(vault.Pub);
            } while (!address.StartsWith("xRBX", StringComparison.Ordinal));
            var recovery = AKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = balance, Nonce = 0, RecoveryAccount = recovery.Address });
            return new Reserve(vault, address, recovery);
        }

        private static Transaction Sign(Transaction tx, Key signer, long? timestamp = null)
        {
            tx.Timestamp = timestamp ?? Now;
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, signer.Priv, signer.Pub);
            return tx;
        }

        /// <summary>The size a transaction counts for once it is a row of the pool (rated, with an id).</summary>
        private static long PooledBytes(Transaction tx)
        {
            var row = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            row.TransactionRating = TransactionRating.A;
            row.Id = LiteDB.ObjectId.NewObjectId();
            return MempoolSizeUtility.CandidateBytes(row);
        }

        /// <summary>A transaction built by <paramref name="build"/> (given its padding) and filled to <paramref name="size"/> pooled bytes; 0: unpadded.</summary>
        private static Transaction Sized(Func<int, Transaction> build, int size) =>
            size == 0 ? build(0) : build(1 + Math.Max(0, size - (int)PooledBytes(build(1))));

        private static Transaction Recover(Reserve r, long nonce = 0, long? signedAt = null, long? timestamp = null, int size = 0, string? code = null)
        {
            var sigTime = signedAt ?? Now;
            var sig = SignatureService.CreateSignature($"{sigTime}{r.Recovery.Address}", r.Recovery.Priv, r.Recovery.Pub);
            return Sized(pad => Sign(new Transaction
            {
                FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
                Data = code != null
                    ? JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = r.Recovery.Address, RecoverySigScript = sig, SignatureTime = sigTime, Data = code, Pad = new string('p', pad) })
                    : pad == 0
                        ? JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = r.Recovery.Address, RecoverySigScript = sig, SignatureTime = sigTime })
                        : JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = r.Recovery.Address, RecoverySigScript = sig, SignatureTime = sigTime, Pad = new string('p', pad) }),
            }, r.Vault, timestamp), size);
        }

        private static Transaction Pay(Key from, long nonce, long? timestamp = null, int size = 0) => Sized(pad => Sign(new Transaction
        {
            FromAddress = from.Address, ToAddress = AKey().Address, Amount = (1M).ToNormalizeDecimal(), Nonce = nonce, TransactionType = TransactionType.TX,
            Data = pad == 0 ? null : JsonConvert.SerializeObject(new { Pad = new string('p', pad) }),
        }, from, timestamp), size);

        /// <summary>A RESERVE transaction of the reserve's that moves nothing; with <paramref name="mintOf"/> its data names Mint() of that contract.</summary>
        private static Transaction ReserveRow(Reserve r, long nonce, long timestamp, int size, string? mintOf = null) => Sized(pad => Sign(new Transaction
        {
            FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
            UnlockTime = TimeUtil.GetReserveTime(),
            Data = mintOf != null
                ? JsonConvert.SerializeObject(new { Function = "Mint()", ContractUID = mintOf, Pad = new string('p', pad) })
                : pad == 0 ? null : JsonConvert.SerializeObject(new { Pad = new string('p', pad) }),
        }, r.Vault, timestamp), size);

        private static int _peer;

        private static async Task<bool> PeerTakes(Transaction tx)
        {
            var context = new Mock<HubCallerContext>();
            var features = new FeatureCollection();
            var connection = new Mock<IHttpConnectionFeature>();
            var n = ++_peer;
            connection.Setup(x => x.RemoteIpAddress).Returns(IPAddress.Parse($"172.{20 + n / 62500 % 8}.{n / 250 % 250}.{n % 250 + 1}"));
            features.Set(connection.Object);
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            var wire = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!; // as the wire delivers it
            return await new P2PServer { Context = context.Object }.SendTxToMempool(wire) is "ATMP" or "AIMP";
        }

        private async Task<Block> CraftAndRelay()
        {
            AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
            Globals.ValidatorAddress = Producer.Address;
            var height = Tip + 1;
            var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
            var block = await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true);
            Assert.NotNull(block);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block!), false)); // a peer takes it and applies it
            return block!;
        }

        /// <summary>Thirty-five near the 30 KB cap, then smaller ones, then the smallest: whatever else the cut holds, they fill its corners.</summary>
        private static readonly List<int> FillSizes = Enumerable.Repeat(29_900, 35)
            .Concat(new[] { 16_000, 8_000, 8_000, 4_000, 4_000, 2_000, 2_000, 2_000, 2_000, 1_400, 1_200, 1_000, 1_000, 1_000, 1_000 })
            .Concat(Enumerable.Repeat(0, 30)).ToList();

        private static long PoolBytes() => TransactionData.GetPool().FindAll().Sum(MempoolSizeUtility.CandidateBytes);

        /// <summary>
        /// Recover()s of other reserves past their time, together the whole 1 MB, sort ahead of the owner's in the priority lane,
        /// and ordinary payments, older than the owner's Recover(), are more than the 1 MB. The dead ones take no room, so the
        /// owner's Recover() is proposed, and the payments in their own lane.
        /// </summary>
        [Fact]
        public async Task ARecoverBehindDeadOnes_IsProposed_BesideThePayments()
        {
            await Start();
            var now = Now;
            // Past their time, as ones that aged in the pool: 35 fill the lane to within 350 bytes, one more what the rest's
            // rounding to 1.00 MB leaves over.
            var lane = MempoolSizeUtility.PriorityLaneBytes - 350;
            for (var i = 0; i < 36; i++)
            {
                var size = i < 35 ? (int)(lane / 35) : 5_300; // pooled bytes (Sized measures the row with its id)
                var dead = Recover(AReserve(), 0, signedAt: now - 700, timestamp: now - 3300 + i, size: size);
                dead.TransactionRating = TransactionRating.A;
                Assert.NotNull(TransactionData.GetPool().InsertSafe(dead));
            }
            // Ordinary payments, all older than the owner's Recover(), filling more than the 1 MB to its corners.
            var payers = FillSizes.Select(_ => Funded()).ToList();
            foreach (var (payer, i) in payers.Select((p, i) => (p, i)))
                Assert.True(await PeerTakes(Pay(payer, 0, timestamp: now - 3000 + i, size: FillSizes[i])));
            var owners = Recover(AReserve());
            Assert.True(await PeerTakes(owners));
            Assert.True(PoolBytes() > 2 * MempoolSizeUtility.PriorityLaneBytes);

            var block = await CraftAndRelay();

            Assert.Contains(block.Transactions, t => t.Hash == owners.Hash);
            Assert.Contains(block.Transactions, t => t.FromAddress == payers[0].Address);
        }

        /// <summary>
        /// A reserve with its Recover() waiting and, beside it, its other RESERVE transactions filling more than the 1 MB (they
        /// sort first). A block carries the Recover() as the reserve's only transaction; the others are withheld from the cut
        /// (MempoolSizeUtility.BlockCut) and hold no room of the proposal.
        /// </summary>
        [Theory]
        [InlineData(false)] // mainnet's heights
        [InlineData(true)]  // with the rules devnet runs
        public async Task AReservesRowsBesideItsRecover_HoldNoRoom(bool devnetRules)
        {
            if (devnetRules) Globals.TypeDefinedFieldsHeight = Globals.TokenMintRulesHeight = Globals.OneMovePerContractHeight = 1;
            await Start();
            var now = Now;
            var reserve = AReserve(1M);
            var rows = FillSizes.Select((size, i) => ReserveRow(reserve, 1_000 + i, now - 3000 + i, size)).ToList();
            foreach (var row in rows) Assert.True(await PeerTakes(row));
            Assert.True(await PeerTakes(Recover(reserve, 0, signedAt: now - 5, timestamp: now - 3400)));
            var payer = Funded();
            var payments = Enumerable.Range(0, 3).Select(i => Pay(payer, i)).ToList();
            foreach (var p in payments) Assert.True(await PeerTakes(p));
            var owners = Recover(AReserve());
            Assert.True(await PeerTakes(owners));

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
            Assert.Contains(owners.Hash, hashes);
            Assert.Contains(block.Transactions, t => t.FromAddress == reserve.Address); // its Recover()
        }

        /// <summary>
        /// Below Globals.TypeDefinedFieldsHeight RESERVE transactions naming Mint() of one contract count as creations of it, and
        /// a block keeps one: the others wait for a later block before their full check (ProposalPrecheck), and their room goes
        /// to the payments. (Room the closing passes free is filled again: RoomTheClosingPassesFree_IsFilledAgain.)
        /// </summary>
        [Fact]
        public async Task SecondCreationsOfAContract_GiveTheirRoomToTheRest()
        {
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            await Start();
            var now = Now;
            var reserve = AReserve(1M);
            foreach (var (size, i) in FillSizes.Select((size, i) => (size, i)))
                Assert.True(await PeerTakes(ReserveRow(reserve, i, now - 3000 + i, size, mintOf: "abc:1")));
            var payer = Funded();
            var payments = Enumerable.Range(0, 3).Select(i => Pay(payer, i)).ToList();
            foreach (var p in payments) Assert.True(await PeerTakes(p));
            Assert.True(PoolBytes() > MempoolSizeUtility.PriorityLaneBytes);

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
            Assert.Single(block.Transactions, t => t.FromAddress == reserve.Address); // one creation of the contract
        }

        /// <summary>
        /// Below Globals.TypeDefinedFieldsHeight, three reserves' rows create contracts X and Y: B's create X and then Y, C's
        /// creates Y, A's creates X, beside a block's worth of failed Recover()s and more than a block of payments. Whichever
        /// comes first of each contract is proposed and the other waits: the block holds one creation of each contract and no
        /// more than its room. (Room the closing passes free is filled again: RoomTheClosingPassesFree_IsFilledAgain.)
        /// </summary>
        [Fact]
        public async Task CreationsOfOneContractByTwoReserves_OneIsProposed_WithinTheRoom()
        {
            Globals.TypeDefinedFieldsHeight = long.MaxValue;
            await Start();
            var now = Now;
            var reserves = Enumerable.Range(0, 3).Select(_ => AReserve(1M)).OrderBy(r => r.Address).ToList();
            var (a, b, c) = (reserves[0], reserves[1], reserves[2]);
            var bX = ReserveRow(b, 0, now - 3200, 0, mintOf: "aa:1");
            var bY = ReserveRow(b, 1, now - 3199, 0, mintOf: "bb:1");
            var cY = ReserveRow(c, 0, now - 3198, 29_900, mintOf: "bb:1");
            var aX = ReserveRow(a, 0, now - 3100, 29_900, mintOf: "aa:1");
            Assert.True(await PeerTakes(bX));
            Assert.True(await PeerTakes(bY));
            foreach (var row in new[] { cY, aX }) // admission takes no second creation of a contract waiting: as an older node's pool holds them
            {
                row.TransactionRating = TransactionRating.A;
                Assert.NotNull(TransactionData.GetPool().InsertSafe(row));
            }
            // Past their time, as ones that aged in the pool.
            var lane = MempoolSizeUtility.PriorityLaneBytes - 350 - PooledBytes(bX) - PooledBytes(bY) - PooledBytes(cY);
            for (var i = 0; i < 34; i++)
            {
                var dead = Recover(AReserve(), 0, signedAt: now - 700, timestamp: now - 3300 + i, size: (int)(lane / 34));
                dead.TransactionRating = TransactionRating.A;
                Assert.NotNull(TransactionData.GetPool().InsertSafe(dead));
            }
            // Payments after A's row, more than the 1 MB, to the corners.
            var payers = FillSizes.Select(_ => Funded()).ToList();
            foreach (var (payer, i) in payers.Select((p, i) => (p, i)))
                Assert.True(await PeerTakes(Pay(payer, 0, timestamp: now - 3000 + i, size: FillSizes[i])));

            var block = await CraftAndRelay();

            // The later creation of each waits for a later block unchecked (ProposalPrecheck: the block creates that contract
            // already), or the closing passes leave it out.
            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Single(new[] { aX, bX }, t => hashes.Contains(t.Hash)); // one creation of X
            Assert.Single(new[] { bY, cY }, t => hashes.Contains(t.Hash)); // one creation of Y
            var bytes = block.Transactions.Where(t => t.FromAddress != "Coinbase_BlkRwd").Sum(PooledBytes); // without the reward
            Assert.True(bytes <= MempoolSizeUtility.PriorityLaneBytes * 1.005M, $"{bytes} bytes");
        }

        /// <summary>
        /// This node's own Recover(), sent by its wallet, expires unmined and the pool's upkeep removes it; a peer's block then
        /// carries it, still valid by that block's time. Once the block is applied the reserve's wallet balance equals its
        /// state: the removal took nothing back that the block then takes again.
        /// </summary>
        [Fact]
        public async Task ThisNodesOwnRecover_RemovedUnmined_ThenMinedFromAPeersBlock_LeavesTheWalletEqualToState()
        {
            await Start();
            var reserve = AReserve();
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = reserve.Address, PublicKey = reserve.Vault.Pub, RecoveryAddress = reserve.Recovery.Address, AvailableBalance = 1000M });
            var signedAt = Now - 597;
            var recover = Recover(reserve, signedAt: signedAt);
            recover.TransactionRating = TransactionRating.A;
            recover.TransactionStatus = TransactionStatus.Pending;
            await TransactionData.SubmitOwnRecover(recover); // no peer here: it waits in this node's pool
            while (Now - 600 <= signedAt) await Task.Delay(200);
            await StartupService.ClearStaleMempool();
            Assert.False(TransactionData.GetPool().Exists(x => x.Hash == recover.Hash));

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, recover)), false));

            var state = StateData.GetSpecificAccountStateTrei(reserve.Address)!;
            Assert.Equal(0M, state.Balance); // swept to its recovery address
            Assert.Equal(state.Balance, ReserveAccount.GetReserveAccountSingle(reserve.Address)!.AvailableBalance);
        }

        private static string Pack(string source)
        {
            using var packed = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.SmallestSize))
                gzip.Write(System.Text.Encoding.Unicode.GetBytes(source));
            return Convert.ToBase64String(packed.ToArray());
        }

        /// <summary>
        /// With the block's contract read allowance in force, valid Recover()s whose Data carries contract code fill the priority
        /// lane; past the first ones they do not fit the allowance and wait for a later block. Their room and their priority
        /// places go to the owner's Recover() and a payment.
        /// </summary>
        [Theory]
        [InlineData(2_000)]
        [InlineData(10)] // they use none of the block's full checks
        public async Task CandidatesLeftForTheReadAllowance_GiveTheirRoomAndPlaceToTheRest(int checks)
        {
            var priorChecks = MempoolSizeUtility.MaxCandidatesCheckedPerBlock;
            MempoolSizeUtility.MaxCandidatesCheckedPerBlock = checks;
            try
            {
                await HeldByTheReadAllowance();
            }
            finally
            {
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = priorChecks;
            }
        }

        private async Task HeldByTheReadAllowance()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = 1;
            Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = 1;
            Globals.TypeDefinedFieldsHeight = 1;
            Globals.ContractBlockReadBudgetHeight = 1;
            await Start();
            var minter = AKey();
            var made = 0;
            string Code() => Pack(NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(Guid.NewGuid().ToString("N") + ":" + Now, minter.Address, null, description: "n" + made++)) + new string('\n', 1_000_000));
            var now = Now;
            var held = new List<Transaction>();
            var refused = 0;
            while (true)
            {
                // The lane's bytes so far; the last Recover() is sized to leave about 350 of the 1 MB.
                var left = MempoolSizeUtility.PriorityLaneBytes - TransactionData.GetPool().FindAll().Where(MempoolSizeUtility.InPriorityLane).Sum(MempoolSizeUtility.CandidateBytes) - 350;
                if (left < 1_000) break;
                var size = (int)Math.Min(29_900, left);
                if (left - size is > 0 and < 5_000) size -= 5_000; // never leave a corner too small for one more
                var tx = Recover(AReserve(0.1M), signedAt: now, timestamp: now - 3000 + held.Count, size: size, code: Code());
                if (await PeerTakes(tx)) held.Add(tx); else if (++refused > 3) break;
            }
            Assert.True(held.Count >= 30);
            // What the rest's rounding to 1.00 MB leaves over, filled by an older payment.
            Assert.True(await PeerTakes(Pay(Funded(), 0, timestamp: now - 2900, size: 5_242)));
            var owners = Recover(AReserve());
            Assert.True(await PeerTakes(owners));
            var payment = Pay(Funded(), 0);
            Assert.True(await PeerTakes(payment));

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Contains(owners.Hash, hashes);
            Assert.Contains(payment.Hash, hashes);
            Assert.True(held.Count(t => !hashes.Contains(t.Hash)) > 0); // some waited for the allowance
        }

        // ── Lanes: what one lane's candidates fail or wait for costs no other lane ─────────────────────────────────────────

        private readonly (int, int, long, long, long) _priorLanes =
            (MempoolSizeUtility.MaxCandidatesCheckedPerBlock, MempoolSizeUtility.MaxRowsLookedAtPerBlock,
             Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight);

        private readonly Func<long> _priorClock = TransactionData.ProposalMilliseconds;

        /// <summary>The proposal's clock stands still: on a loaded machine its time would end a lane before its room or checks.</summary>
        private static void ClockStandsStill() => TransactionData.ProposalMilliseconds = () => 0;

        private void RestoreLanes()
        {
            (MempoolSizeUtility.MaxCandidatesCheckedPerBlock, MempoolSizeUtility.MaxRowsLookedAtPerBlock,
             Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight) = _priorLanes;
            TransactionData.FullCheckRefusalForTests = null;
            TransactionData.ProposalMilliseconds = _priorClock;
        }

        private static void Pooled(Transaction tx)
        {
            tx.TransactionRating = TransactionRating.A;
            Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));
        }

        private static bool InPool(Transaction tx) => TransactionData.GetPool().Exists(x => x.Hash == tx.Hash);

        private static async Task<List<Transaction>> Payments(int count = 5)
        {
            var list = Enumerable.Range(0, count).Select(_ => Pay(Funded(), 0)).ToList();
            foreach (var p in list) Assert.True(await PeerTakes(p));
            return list;
        }

        /// <summary>A token contract, its transfers counted from <see cref="TokenEntryRules"/>.</summary>
        private void Token(string uid) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = uid, OwnerAddress = Producer.Address, MinterAddress = Producer.Address, ContractData = "x", Nonce = 0,
            TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = Producer.Address, TokenMintable = true, DecimalPlaces = 2 },
        });

        private static string TokenUid(int i) => $"0123456789abcdef0123456789ab{i:x4}:1790600001";

        /// <summary>From the next block, a Recover() may name tokens to leave its recovery address (RecoveryTokens).</summary>
        private static void TokenEntryRules() => Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = Globals.RecoveryTokensNamedHeight = Tip + 1;

        private static Key Holder(params string[] tokens)
        {
            var k = AKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = k.Address, Balance = 1M, Nonce = 0,
                TokenAccounts = tokens.Select(t => TokenAccount.CreateTokenAccount(t, "T", "T", 10M, 2, 0)).ToList(),
            });
            return k;
        }

        /// <summary>A transfer of a token as the wallet builds it (TokenContractService), grown to <paramref name="size"/> pooled bytes (0: as built).</summary>
        private static Transaction Transfer(Key from, string token, string to, long timestamp, int size = 0) => Sized(pad => Sign(new Transaction
        {
            FromAddress = from.Address, ToAddress = to, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.FTKN_TX,
            Data = pad == 0 ? JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = token, FromAddress = from.Address, ToAddress = to, Amount = 1M })
                : JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = token, FromAddress = from.Address, ToAddress = to, Amount = 1M, Pad = new string('p', pad) }),
        }, from, timestamp), size);

        /// <summary>A Recover() that names <paramref name="leave"/> to stay on the reserve (RecoveryTokens).</summary>
        private static Transaction RecoverLeaving(Reserve r, string[] leave, long timestamp)
        {
            var now = Now;
            var named = new RecoveryTokens(new[] { "ffffffffffffffffffffffffffffff01:1790600002" }, leave);
            var sig = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(now, r.Recovery.Address, r.Address, named), r.Recovery.Priv, r.Recovery.Pub);
            return Sign(new Transaction
            {
                FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = r.Recovery.Address, RecoverySigScript = sig, SignatureTime = now, Tokens = new { named.Take, named.Leave } }),
            }, r.Vault, timestamp);
        }

        /// <summary>Counts the full checks of <paramref name="of"/> that the check's own rules passed.</summary>
        private static Func<int> CountFullChecks(Func<Transaction, bool> of)
        {
            var count = 0;
            TransactionData.FullCheckRefusalForTests = tx => { if (of(tx)) Interlocked.Increment(ref count); return null; };
            return () => count;
        }

        /// <summary>
        /// Payments of 29 KB, together more than the block, past their hour in the pool: each leaves the pool when its turn
        /// comes and takes no room, so the payments after them are proposed.
        /// </summary>
        [Fact]
        public async Task PaymentsPastTheirHour_TakeNoRoom()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var now = Now;
                var aged = Enumerable.Range(0, 40).Select(i => Pay(Funded(1.01M), 0, timestamp: now - Globals.MaxTxAgeSeconds - 60 + i, size: 29_000)).ToList();
                foreach (var tx in aged) Pooled(tx);
                Assert.True(PoolBytes() > MempoolSizeUtility.PriorityLaneBytes);
                var payments = await Payments();

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
                Assert.All(aged, tx => Assert.False(InPool(tx)));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Mints of a contract already minted, 29 KB each and together more than the block, leave the pool unchecked and take
        /// no room. With the rows a proposal looks at lowered so that the mints use up the rest lane's part, the payments,
        /// whose lane has its own part, are still proposed.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MintsOfAMintedContract_TakeNoRoom_AndCostNoOtherLane(bool fewRows)
        {
            try
            {
                ClockStandsStill();
                Globals.TypeDefinedFieldsHeight = long.MaxValue;
                if (fewRows) MempoolSizeUtility.MaxRowsLookedAtPerBlock = 40; // the rest lane looks at 15
                await Start();
                const string minted = "ef:3";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = minted, MinterAddress = Producer.Address, OwnerAddress = Producer.Address, ContractData = "x" });
                var now = Now;
                var mints = Enumerable.Range(0, 40).Select(i =>
                {
                    var k = Funded();
                    return Sized(pad => Sign(new Transaction
                    {
                        FromAddress = k.Address, ToAddress = k.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                        Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = minted, Data = new string('p', pad), MD5List = "" } }),
                    }, k, now - 3000 + i), 29_000);
                }).ToList();
                foreach (var tx in mints) Pooled(tx);
                var payments = await Payments();

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
                Assert.DoesNotContain(mints, m => hashes.Contains(m.Hash));
                if (fewRows) Assert.Contains(mints, InPool); // looked at in a later block
                else Assert.All(mints, m => Assert.False(InPool(m)));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Transfers of tokens a Recover() in the block names to leave its recovery address, to that address: they wait for a
        /// later block before their full check (SameBlockDebitGuard.TouchesEntryARecoverLeaves), however many tokens the
        /// Recover() names and however large they are. The Recover() and the payments are proposed.
        /// </summary>
        [Theory]
        [InlineData(1, 40, 29_000)]  // one token, transfers together more than the block
        [InlineData(9, 21, 0)]       // nine tokens, 21 small transfers of each
        [InlineData(7, 20, 0)]       // seven tokens, 20 of each, with few full checks
        public async Task TransfersOfTokensARecoverNames_WaitUnchecked(int tokens, int each, int size)
        {
            try
            {
                ClockStandsStill();
                if (tokens == 7) MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 141;
                await Start();
                TokenEntryRules();
                var uids = Enumerable.Range(1, tokens).Select(TokenUid).ToArray();
                foreach (var u in uids) Token(u);
                var reserve = AReserve(1M);
                var now = Now;
                var recover = RecoverLeaving(reserve, uids, now - 3200);
                Assert.True(await PeerTakes(recover));
                var transfers = new List<Transaction>();
                foreach (var u in uids)
                    for (var i = 0; i < each; i++)
                    {
                        var tx = Transfer(Holder(u), u, reserve.Recovery.Address, now - 3000 + transfers.Count, size);
                        Assert.True(await PeerTakes(tx));
                        transfers.Add(tx);
                    }
                var payments = await Payments();
                var transferHashes = transfers.Select(t => t.Hash).ToHashSet();
                var checkedInFull = CountFullChecks(tx => transferHashes.Contains(tx.Hash));

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(recover.Hash, hashes);
                Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
                Assert.Equal(0, checkedInFull());
                Assert.All(transfers, t => Assert.True(InPool(t))); // valid: they wait for a later block
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// An ordinary transfer of a token, to somebody else, beside many transfers of the same token to the address a
        /// Recover() names it to leave: it is proposed, also with more than a block of others' valid payments waiting, all
        /// newer than it.
        /// </summary>
        [Theory]
        [InlineData(130, false)]
        [InlineData(25, true)]
        public async Task AnOrdinaryTransferOfAToken_IsProposed_BesideTransfersARecoverLeavesOut(int toTheRecovery, bool fullPool)
        {
            try
            {
                ClockStandsStill();
                await Start();
                TokenEntryRules();
                var uid = TokenUid(1);
                Token(uid);
                var reserve = AReserve(1M);
                var now = Now;
                Assert.True(await PeerTakes(RecoverLeaving(reserve, new[] { uid }, now - 3200)));
                for (var i = 0; i < toTheRecovery; i++)
                    Assert.True(await PeerTakes(Transfer(Holder(uid), uid, reserve.Recovery.Address, now - 3000 + i)));
                var ordinary = Transfer(Holder(uid), uid, AKey().Address, now - 1000, 5_000); // larger than any corner the payments leave
                Assert.True(await PeerTakes(ordinary));
                if (fullPool)
                {
                    for (var i = 0; i < 45; i++) Assert.True(await PeerTakes(Pay(Funded(), 0, timestamp: now - 500 + i, size: 27_000)));
                    // Small payments, enough to fill the corners the large ones leave.
                    for (var i = 0; i < 120; i++) Assert.True(await PeerTakes(Pay(Funded(), 0, timestamp: now - 400 + i)));
                    Assert.True(PoolBytes() > MempoolSizeUtility.PriorityLaneBytes);
                }

                var block = await CraftAndRelay();

                Assert.Contains(block.Transactions, t => t.Hash == ordinary.Hash);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Valid transfers of one token that the full check refuses for a reason no precheck knows (a rule made up here, through
        /// TransactionData.FullCheckRefusalForTests), more than the block's full checks: they use the rest lane's checks only.
        /// The payments are proposed, and so is a transfer of another token, which takes its turns beside them.
        /// </summary>
        [Fact]
        public async Task CandidatesRefusedForAReasonNoPrecheckKnows_CostOnlyTheirLane()
        {
            try
            {
                ClockStandsStill();
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 40; // the rest lane checks 15 in its own part
                await Start();
                var (refused, other) = (TokenUid(1), TokenUid(2));
                Token(refused);
                Token(other);
                var now = Now;
                var transfers = new List<Transaction>();
                for (var i = 0; i < 60; i++)
                {
                    var tx = Transfer(Holder(refused), refused, AKey().Address, now - 3000 + i);
                    Assert.True(await PeerTakes(tx));
                    transfers.Add(tx);
                }
                var otherTransfer = Transfer(Holder(other), other, AKey().Address, now - 100);
                Assert.True(await PeerTakes(otherTransfer));
                var payments = await Payments();
                var refusedHashes = transfers.Select(t => t.Hash).ToHashSet();
                var refusals = 0;
                TransactionData.FullCheckRefusalForTests = tx => refusedHashes.Contains(tx.Hash) && Interlocked.Increment(ref refusals) > 0 ? "refused by a rule of the test" : null;

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
                Assert.Contains(otherTransfer.Hash, hashes);
                Assert.InRange(refusals, 1, MempoolSizeUtility.MaxCandidatesCheckedPerBlock - payments.Count - 1);
                Assert.All(transfers, t => Assert.True(InPool(t)));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Pairs of a Transfer() and an Update() of one contract by its holder, which a block cannot carry together
        /// (DropContractSiblingConflicts leaves one out), half as many as the block's full checks: they cost the rest lane alone.
        /// A sender's two payments and a payment of 0.05 VFX are proposed.
        /// </summary>
        [Fact]
        public async Task PairsTheClosingPassesLeaveOneOf_CostOnlyTheirLane()
        {
            try
            {
                ClockStandsStill();
                Globals.TypeDefinedFieldsHeight = long.MaxValue;
                MempoolSizeUtility.MaxCandidatesCheckedPerBlock = 100;
                await Start();
                var now = Now;
                Transaction Call(Key from, object call, long nonce, long timestamp, string? to = null) => Sign(new Transaction
                {
                    FromAddress = from.Address, ToAddress = to ?? from.Address, Amount = 0M, Nonce = nonce, TransactionType = TransactionType.NFT_TX,
                    Data = JsonConvert.SerializeObject(new[] { call }),
                }, from, timestamp);
                var pairs = new List<Transaction>();
                for (var i = 0; i < 50; i++)
                {
                    var k = Funded(0.01M);
                    var uid = Guid.NewGuid().ToString("N") + ":" + (now - 100);
                    SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                    {
                        SmartContractUID = uid, ContractData = VbtcTestContracts.BuildContractData(uid, k.Address, null), MinterAddress = k.Address, OwnerAddress = k.Address, Nonce = 0,
                    });
                    var to = AKey().Address;
                    var move = Call(k, new { Function = "Transfer()", ContractUID = uid, ToAddress = to, Data = "", Locators = "", MD5List = "" }, 0, now - 3000 + i, to);
                    var update = Call(k, new { Function = "Update()", ContractUID = uid, Data = "" }, 1, now - 2990 + i);
                    foreach (var tx in new[] { move, update })
                        if (await PeerTakes(tx)) pairs.Add(tx);
                }
                Assert.True(pairs.Count >= 50);
                var payer = Funded();
                var smallPayer = Funded();
                var (first, second) = (Pay(payer, 0), Pay(payer, 1));
                var small = Sign(new Transaction
                {
                    FromAddress = smallPayer.Address, ToAddress = AKey().Address, Amount = (0.05M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                }, smallPayer);
                foreach (var p in new[] { first, second, small }) Assert.True(await PeerTakes(p));

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(first.Hash, hashes);
                Assert.Contains(second.Hash, hashes);
                Assert.Contains(small.Hash, hashes);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// A transaction the closing passes leave out gives its room back, and the room is filled again in the same proposal: a
        /// holder's two transfers of a token that its balance covers only one of are both approved (each alone is valid), the
        /// closing passes leave the second out (SameBlockDebitGuard.DropSameBlockOverspends), and the last of the other
        /// transfers, which did not fit before, is proposed in its room.
        /// </summary>
        [Fact]
        public async Task RoomTheClosingPassesFree_IsFilledAgain()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var (spentToken, laterToken, othersToken) = (TokenUid(1), TokenUid(2), TokenUid(3));
                foreach (var u in new[] { spentToken, laterToken, othersToken }) Token(u);
                var now = Now;
                const int size = 29_500; // 35 fit the block, 36 do not
                Assert.True(35 * (long)size < 1_053_800 && 36 * (long)size > 1_053_800);
                var spender = AKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
                {
                    Key = spender.Address, Balance = 1M, Nonce = 0,
                    TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(spentToken, "T", "T", 1.5M, 2, 0) }, // one transfer and a half
                });
                var (spent, overspent) = (Transfer(spender, spentToken, AKey().Address, now - 300, size), Transfer(spender, spentToken, AKey().Address, now - 299, size));
                var later = Holder(laterToken);
                var (laterFirst, laterSecond) = (Transfer(later, laterToken, AKey().Address, now - 298, size), Transfer(later, laterToken, AKey().Address, now - 297, size));
                var others = Enumerable.Range(0, 32).Select(i => Transfer(Holder(othersToken), othersToken, AKey().Address, now - 250 + i, size)).ToList();
                Assert.True(await PeerTakes(spent));
                // An older node's pool holds the holder's second; admission here takes none its holder cannot cover beside its first.
                Pooled(overspent);
                foreach (var tx in new[] { laterFirst, laterSecond }.Concat(others)) Assert.True(await PeerTakes(tx));

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(spent.Hash, hashes);
                Assert.DoesNotContain(overspent.Hash, hashes);
                Assert.True(InPool(overspent)); // left for a later block
                Assert.All(others.Concat(new[] { laterFirst, laterSecond }), t => Assert.Contains(t.Hash, hashes)); // the last in the room the second left
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Below Globals.TypeDefinedFieldsHeight a block counts a payment whose Data reads as Mint() of a contract as a creation
        /// of it. Such a payment, offered beside the contract's real mint, does not take the mint's place: the mint is proposed.
        /// </summary>
        [Fact]
        public async Task APaymentWhoseDataReadsAsAMint_DoesNotKeepTheRealMintOut()
        {
            try
            {
                ClockStandsStill();
                Globals.TypeDefinedFieldsHeight = long.MaxValue;
                await Start();
                var owner = Funded();
                var uid = Guid.NewGuid().ToString("N") + ":" + Now;
                var mint = Sign(new Transaction
                {
                    FromAddress = owner.Address, ToAddress = owner.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, owner.Address, null, name: "Plain"), MD5List = "" } }),
                }, owner, Now - 60);
                Assert.True(await PeerTakes(mint));
                var payer = Funded();
                var payment = Sign(new Transaction
                {
                    FromAddress = payer.Address, ToAddress = AKey().Address, Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid } }),
                }, payer);
                Assert.True(await PeerTakes(payment));

                var block = await CraftAndRelay();

                Assert.Contains(block.Transactions, t => t.Hash == mint.Hash);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// 29 other reserves' Recover()s (five of them near the 30 KB cap) wait beside an owner's, and the other two lanes are
        /// full to the corners: the priority lane's quarter of the block holds them all, the owner's among them.
        /// </summary>
        [Fact]
        public async Task ManyRecoversBesideFullLanes_AllFitThePriorityLane()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var token = TokenUid(1);
                Token(token);
                var now = Now;
                var sizes = new[] { 29_800, 29_800, 29_800, 29_800, 9_000 }.Concat(Enumerable.Repeat(0, 24)).ToArray();
                for (var i = 0; i < sizes.Length; i++) Assert.True(await PeerTakes(Recover(AReserve(), 0, timestamp: now - 3000 + i, size: sizes[i])));
                foreach (var size in Enumerable.Repeat(29_000, 13).Concat(Enumerable.Repeat(0, 40))) Assert.True(await PeerTakes(Transfer(Holder(token), token, AKey().Address, now - 2000, size)));
                foreach (var size in Enumerable.Repeat(29_000, 18).Concat(Enumerable.Repeat(0, 60))) Assert.True(await PeerTakes(Pay(Funded(), 0, now - 1000, size)));
                var owners = Recover(AReserve());
                Assert.True(await PeerTakes(owners));

                var block = await CraftAndRelay();

                Assert.Contains(block.Transactions, t => t.Hash == owners.Hash);
                Assert.Equal(sizes.Length + 1, block.Transactions.Count(t => t.TransactionType == TransactionType.RESERVE));
            }
            finally { RestoreLanes(); }
        }
    }
}
