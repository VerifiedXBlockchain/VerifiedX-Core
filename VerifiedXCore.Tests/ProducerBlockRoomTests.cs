using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
    /// (BlockValidatorService.ValidateBlock): the room of every candidate the block does not keep is filled from the rest of the
    /// pool, so that an ordinary payment and a reserve's Recover() are not kept out by candidates that fail when checked, wait
    /// for the block's contract read allowance, or are left out by the proposal's closing passes. Every transaction but the
    /// failed Recover()s enters through the hub method peers call. Node-local: block validity is unchanged.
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
        /// Failed Recover()s of other reserves fill the first cut's priority lane (they sort first and the owner's does not fit),
        /// and ordinary payments, older than the owner's Recover(), are more than the rest of the 1 MB. The refill gives the
        /// owner's Recover() the priority place the failed ones held, ahead of the payments.
        /// </summary>
        [Fact]
        public async Task ARecoverThatDidNotFitTheFirstCut_GetsItsPriorityPlaceInTheRefill()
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
        /// to the payments. (The refill of room the closing passes leave is BridgeLockCeilingTests'
        /// ALockTheClosingPassesLeaveOut_GivesBackItsRoomUnderTheCeiling, which fails without the refill.)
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
        /// Below Globals.TypeDefinedFieldsHeight, with three reserves in the order a block is validated in (A, B, C): B's rows
        /// create X and then Y, and C's creates Y, so the first pass leaves C's out. A's creation of X comes in a refill (failed
        /// candidates held the first cut). C's, left out before and its room refilled, does not come back, and A's waits: the
        /// block holds no more than its room.
        /// </summary>
        [Fact]
        public async Task ATransactionTheClosingPassesLeftOut_DoesNotComeBackAfterItsRoomWasRefilled()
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
            // Past their time, as ones that aged in the pool: they fill the lane of the first cut, so A's row is left to a refill.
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

            // B's creation of X came first, so A's waits for a later block unchecked (ProposalPrecheck: the block creates that
            // contract already); the block holds one creation of each contract.
            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Contains(bX.Hash, hashes);
            Assert.Single(new[] { bY, cY }, t => hashes.Contains(t.Hash)); // one creation of Y
            Assert.DoesNotContain(aX.Hash, hashes);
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
    }
}
