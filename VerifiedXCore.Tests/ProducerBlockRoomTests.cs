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
    public partial class ProducerBlockRoomTests : MembershipChainTestBase
    {
        private readonly (long, long, long, long, long, long, long, long, long, long, long, long, long, long) _prior =
            (Globals.ContractTextReadCountHeight, Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.StoredReadBudgetHeight,
             Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight, Globals.ContractReadLimitsHeight, Globals.ContractRunLimitsHeight,
             Globals.RewriteRuleTypesHeight, Globals.RoyaltyRewriteRulesHeight, Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight,
             Globals.TokenMintRulesHeight, Globals.OneMovePerContractHeight);
        /// <summary>The three heights TokenEntryRules() sets.</summary>
        private readonly (long, long, long) _priorTokenEntry = (Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight);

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
            (Globals.CsReportV3RulesHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight) = _priorTokenEntry;
            ContractAdmissionReads.Forget();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            base.Dispose();
        }

        private static long Now => TimeUtil.GetTime();

        private static Key AKey()
        {
            while (true)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                // About one key in 50,000 has a public key that begins with two zero bytes, which this signer does not sign
                // with ("ERROR"); a test that makes thousands of keys takes another.
                if (SignatureService.CreateSignature("a key that signs", key, pub) != "ERROR")
                    return new Key(key, pub, AccountData.GetHumanAddress(pub));
            }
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

        // Admission stops at one sender's byte limit. A pool carried across an upgrade
        // can already contain more than a block of the reserve's rows.
        private static async Task FillFromOneReserve(IEnumerable<Transaction> rows)
        {
            var pool = TransactionData.GetPool();
            long bytes = 0;
            foreach (var row in rows)
            {
                bytes += SenderWaitingLimit.Measure(row);
                if (bytes <= SenderWaitingLimit.MaximumBytes) Assert.True(await PeerTakes(row));
                else
                {
                    Assert.False(await PeerTakes(row));
                    Assert.Contains("bytes waiting", SenderWaitingLimit.Refusal(row, pool));
                    row.TransactionRating = TransactionRating.A;
                    Assert.NotNull(pool.InsertSafe(row));
                }
            }
            Assert.True(PoolBytes() > MempoolSizeUtility.PriorityLaneBytes);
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
            await FillFromOneReserve(rows);
            var recovery = Recover(reserve, 0, signedAt: now - 5, timestamp: now - 3400);
            Assert.True(await PeerTakes(recovery));
            Assert.Equal(rows.Count + 1, TransactionData.GetPool().Count());
            var payer = Funded();
            var payments = Enumerable.Range(0, 3).Select(i => Pay(payer, i)).ToList();
            foreach (var p in payments) Assert.True(await PeerTakes(p));
            var owners = Recover(AReserve());
            Assert.True(await PeerTakes(owners));

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
            Assert.Contains(owners.Hash, hashes);
            Assert.Equal(recovery.Hash, Assert.Single(block.Transactions, t => t.FromAddress == reserve.Address).Hash);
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
            await FillFromOneReserve(FillSizes.Select((size, i) => ReserveRow(reserve, i, now - 3000 + i, size, mintOf: "abc:1")));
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
            // What the producer counts for each row, as the pool holds it (MempoolSizeUtility.CandidateBytes).
            var counted = TransactionData.GetPool().FindAll().ToDictionary(t => t.Hash, MempoolSizeUtility.CandidateBytes);

            var block = await CraftAndRelay();

            // The later creation of each waits for a later block unchecked (ProposalPrecheck: the block creates that contract
            // already), or the closing passes leave it out.
            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Single(new[] { aX, bX }, t => hashes.Contains(t.Hash)); // one creation of X
            Assert.Single(new[] { bY, cY }, t => hashes.Contains(t.Hash)); // one creation of Y
            var bytes = block.Transactions.Where(t => counted.ContainsKey(t.Hash)).Sum(t => counted[t.Hash]); // without the reward
            Assert.True(bytes <= MempoolSizeUtility.PriorityLaneBytes * 1.005M, $"{bytes} bytes"); // the cut's 1.00 MB, to two places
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

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task ADownloadStartingAfterPoolLoad_DoesNotProposeAnExpiredRecovery(bool v2, bool spendShare)
        {
            await Start();
            var signedAt = Now - 597;
            var recovery = Recover(AReserve(), signedAt: signedAt);
            var payment = Pay(Funded(), 0);
            Assert.True(await PeerTakes(recovery));
            var other = spendShare ? Recover(AReserve(), signedAt: signedAt) : null;
            if (other != null) Assert.True(await PeerTakes(other));
            Assert.True(await PeerTakes(payment));
            while (Now - 600 <= signedAt) await Task.Delay(200);
            var gate = v2 ? Globals.BlocksDownloadV2Slim : Globals.BlocksDownloadSlim;
            var held = false;
            var before = TransactionData.LoadedForTests;
            var prior = (TransactionData.ProposalMilliseconds, TransactionData.PrecheckingForTests);
            var clock = 0L;
            var prechecked = 0;
            try
            {
                TransactionData.LoadedForTests = () => held = gate.Wait(0);
                if (spendShare)
                {
                    // The first refusal spends the lane's preliminary time. The next recovery
                    // still has to meet the producer's deadline while downloading.
                    TransactionData.ProposalMilliseconds = () => Interlocked.Read(ref clock);
                    TransactionData.PrecheckingForTests = tx =>
                    {
                        if (tx.Hash != recovery.Hash && tx.Hash != other!.Hash) return;
                        Interlocked.Increment(ref prechecked);
                        Interlocked.Add(ref clock, MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, MempoolSizeUtility.Lane.Priority) / 2);
                    };
                }
                var chosen = await TransactionData.ProcessTxPool();
                Assert.True(held);
                Assert.Contains(chosen, t => t.Hash == payment.Hash);
                if (spendShare) Assert.Equal(1, prechecked);
                Assert.DoesNotContain(chosen, t => t.Hash == recovery.Hash || t.Hash == other?.Hash);
            }
            finally
            {
                (TransactionData.ProposalMilliseconds, TransactionData.PrecheckingForTests) = prior;
                TransactionData.LoadedForTests = before;
                if (held) gate.Release();
            }
        }

        [Fact]
        public async Task AStartupBalanceCheck_KeepsALivePendingReservePayment()
        {
            await Start();
            var reserve = AReserve(10M);
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = reserve.Address, PublicKey = reserve.Vault.Pub, RecoveryAddress = reserve.Recovery.Address, AvailableBalance = 10M });
            var send = Sign(new Transaction
            {
                FromAddress = reserve.Address, ToAddress = AKey().Address, Amount = (2M).ToNormalizeDecimal(), Nonce = 0,
                TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, reserve.Vault);
            send.TransactionRating = TransactionRating.A;
            send.TransactionStatus = TransactionStatus.Pending;
            Assert.True(await TransactionData.AddToPool(send));
            await TransactionData.AddTxToWallet(send, true);
            ReserveAccount.UpdateLocalBalance(reserve.Address, send.Fee + send.Amount, send.Amount);
            DbContext.CloseDB();
            DbContext.Initialize();
            await WalletService.BalanceRectify();
            await StartupService.ClearStaleMempool();
            Assert.True(TransactionData.GetPool().Exists(x => x.Hash == send.Hash));
            var wallet = ReserveAccount.GetReserveAccountSingle(reserve.Address)!;
            Assert.Equal((8M - send.Fee, 2M), (wallet.AvailableBalance, wallet.LockedBalance));
        }

        [Fact]
        public async Task ARecoveryMinedByAPeer_LeavesNoLockedBalanceForAPaymentStillInOurPool()
        {
            await Start();
            var reserve = AReserve();
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = reserve.Address, PublicKey = reserve.Vault.Pub, RecoveryAddress = reserve.Recovery.Address, AvailableBalance = 1000M });
            var send = Sign(new Transaction
            {
                FromAddress = reserve.Address, ToAddress = AKey().Address, Amount = (2M).ToNormalizeDecimal(), Nonce = 0,
                TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, reserve.Vault);
            send.TransactionRating = TransactionRating.A;
            send.TransactionStatus = TransactionStatus.Pending;
            Assert.True(await TransactionData.AddToPool(send));
            await TransactionData.AddTxToWallet(send, true);
            ReserveAccount.UpdateLocalBalance(reserve.Address, send.Fee + send.Amount, send.Amount);
            Assert.Equal(2M, ReserveAccount.GetReserveAccountSingle(reserve.Address)!.LockedBalance);

            var recover = Recover(reserve);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, recover)), false));
            var state = StateData.GetSpecificAccountStateTrei(reserve.Address)!;
            Assert.Equal((0M, 0M), (state.Balance, state.LockedBalance));
            var wallet = ReserveAccount.GetReserveAccountSingle(reserve.Address)!;
            Assert.Equal((0M, 0M), (wallet.AvailableBalance, wallet.LockedBalance));

            // A new deposit cannot cover the original payment. It is available for a smaller one.
            var payer = Funded();
            var deposit = Sign(new Transaction { FromAddress = payer.Address, ToAddress = reserve.Address, Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX }, payer);
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, deposit)), false));
            Assert.True(TransactionData.GetPool().Exists(x => x.Hash == send.Hash));
            state = StateData.GetSpecificAccountStateTrei(reserve.Address)!;
            Assert.Equal((1M, 0M), (state.Balance, state.LockedBalance));
            wallet = ReserveAccount.GetReserveAccountSingle(reserve.Address)!;
            Assert.Equal((1M, 0M), (wallet.AvailableBalance, wallet.LockedBalance));
            var smaller = Sign(new Transaction
            {
                FromAddress = reserve.Address, ToAddress = AKey().Address, Amount = (0.1M).ToNormalizeDecimal(), Nonce = state.Nonce,
                TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, reserve.Vault);
            Assert.True(await PeerTakes(smaller));
        }

        /// <summary>
        /// One block carries a send of 2 VFX of a reserve of this wallet (recorded by its wallet as it sent it, or not) and a
        /// payment of 3 VFX to that reserve, in either order: right after the block the reserve's wallet figures equal its state,
        /// the incoming amount counted once.
        /// </summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task AReservesOwnSendAndAPaymentToIt_InOneBlock_LeaveTheWalletEqualToState(bool recorded, bool sendFirst)
        {
            await Start();
            var reserve = AReserve();
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = reserve.Address, PublicKey = reserve.Vault.Pub, RecoveryAddress = reserve.Recovery.Address, AvailableBalance = 1000M });
            var send = Sign(new Transaction
            {
                FromAddress = reserve.Address, ToAddress = AKey().Address, Amount = (2M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX, UnlockTime = TimeUtil.GetReserveTime(),
            }, reserve.Vault);
            if (recorded)
            {
                send.TransactionRating = TransactionRating.A;
                send.TransactionStatus = TransactionStatus.Pending;
                Assert.True(await TransactionData.AddToPool(send));
                await TransactionData.AddTxToWallet(send, true);
                ReserveAccount.UpdateLocalBalance(reserve.Address, send.Fee + send.Amount, send.Amount);
            }
            var payer = Funded();
            var payment = Sign(new Transaction { FromAddress = payer.Address, ToAddress = reserve.Address, Amount = (3M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX }, payer);
            foreach (var tx in new[] { send, payment }) { var (ok, why) = await TransactionValidatorService.VerifyTX(tx); Assert.True(ok, why); }

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, sendFirst ? new[] { send, payment } : new[] { payment, send })), false));

            var state = StateData.GetSpecificAccountStateTrei(reserve.Address)!;
            var wallet = ReserveAccount.GetReserveAccountSingle(reserve.Address)!;
            Assert.Equal((state.Balance, state.LockedBalance), (wallet.AvailableBalance, wallet.LockedBalance));
        }

        /// <summary>
        /// This node's own CallBack() of a pending payment of its reserve, sent by its wallet, is removed by the pool's upkeep once
        /// the payment's time has come by this node's clock (its fee given back); a peer's block then carries it, still valid by
        /// that block's time. Once the block is applied the reserve's wallet balances equal its state: the fee is taken once and
        /// the payment's amount comes back once.
        /// </summary>
        [Fact]
        public async Task ThisNodesOwnCallBack_RemovedUnmined_ThenMinedFromAPeersBlock_LeavesTheWalletEqualToState()
        {
            await Start();
            var reserve = AReserve();
            const decimal amount = 5M;
            var settles = Now + 3;
            var paymentHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            Assert.True(ReserveTransactions.SaveReserveTx(new ReserveTransactions
            {
                Hash = paymentHash, FromAddress = reserve.Address, ToAddress = AKey().Address, Amount = amount, Fee = 0.00001M, Nonce = 0,
                ConfirmTimestamp = settles, UnlockTime = settles, Timestamp = Now - 100, TransactionType = TransactionType.TX,
                ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            }));
            var held = StateData.GetSpecificAccountStateTrei(reserve.Address)!; // the payment's amount locked until it settles
            (held.Balance, held.LockedBalance, held.Nonce) = (1000M - amount, amount, 1);
            StateData.GetAccountStateTrei().UpdateSafe(held);
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = reserve.Address, PublicKey = reserve.Vault.Pub, RecoveryAddress = reserve.Recovery.Address, AvailableBalance = held.Balance, LockedBalance = amount });
            var callBack = Sign(new Transaction
            {
                FromAddress = reserve.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 1, TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = paymentHash }),
            }, reserve.Vault);
            var (valid, why) = await TransactionValidatorService.VerifyTX(callBack);
            Assert.True(valid, why);
            callBack.TransactionRating = TransactionRating.A;
            callBack.TransactionStatus = TransactionStatus.Pending;
            // As the wallet sends it: into the pool and the wallet, its fee off the reserve's available balance.
            Assert.True(await TransactionData.AddToPool(callBack));
            await TransactionData.AddTxToWallet(callBack, true);
            ReserveAccount.UpdateOnlyBalance(reserve.Address, callBack.Fee + callBack.Amount);
            while (Now <= settles) await Task.Delay(200);
            await StartupService.ClearStaleMempool();
            Assert.False(TransactionData.GetPool().Exists(x => x.Hash == callBack.Hash));

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, callBack)), false));

            var state = StateData.GetSpecificAccountStateTrei(reserve.Address)!;
            Assert.Equal(1000M - callBack.Fee, state.Balance); // the amount back, the fee taken
            var wallet = ReserveAccount.GetReserveAccountSingle(reserve.Address)!;
            Assert.Equal((state.Balance, state.LockedBalance), (wallet.AvailableBalance, wallet.LockedBalance));
        }

        private static string Pack(string source)
        {
            using var packed = new System.IO.MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.SmallestSize))
                gzip.Write(System.Text.Encoding.Unicode.GetBytes(source));
            return Convert.ToBase64String(packed.ToArray());
        }

        /// <summary>
        /// With the block's contract read allowance in force, a Recover() whose Data carries contract code is larger than a wallet
        /// writes one (SameBlockDebitGuard.RecoverOverItsSize): no mempool takes it, so none takes the priority lane's room or the
        /// allowance. The owner's Recover() and a payment are proposed.
        /// </summary>
        [Fact]
        public async Task ARecoverCarryingContractCode_IsNotTaken_AndTheOwnersIsProposed()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = 1;
            Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = 1;
            Globals.TypeDefinedFieldsHeight = 1;
            Globals.ContractBlockReadBudgetHeight = 1;
            await Start();
            var minter = AKey();
            string Code() => Pack(NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(Guid.NewGuid().ToString("N") + ":" + Now, minter.Address, null, description: "n")) + new string('\n', 1_000_000));
            var now = Now;
            var heavy = Recover(AReserve(0.1M), signedAt: now, timestamp: now - 3000, size: 29_900, code: Code());
            Assert.NotNull(SameBlockDebitGuard.RecoverOverItsSize(heavy));
            Assert.False(await PeerTakes(heavy));
            var owners = Recover(AReserve());
            Assert.True(await PeerTakes(owners));
            var payment = Pay(Funded(), 0);
            Assert.True(await PeerTakes(payment));

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Contains(owners.Hash, hashes);
            Assert.Contains(payment.Hash, hashes);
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
            TransactionData.FullCheckingForTests = null;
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

        /// <summary>Counts the full checks begun of <paramref name="of"/>, whatever their outcome.</summary>
        private static Func<int> CountFullChecks(Func<Transaction, bool> of)
        {
            var count = 0;
            TransactionData.FullCheckingForTests = tx => { if (of(tx)) Interlocked.Increment(ref count); };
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
        /// Pairs of a Transfer() and an Update() of one contract by its holder, both admitted, which a block cannot carry together
        /// (the closing passes leave such a pair out: DropContractSiblingConflicts), half as many as the block's full checks:
        /// they cost the rest lane alone.
        /// A sender's two payments and a payment of 0.05 VFX are proposed.
        /// </summary>
        [Fact]
        public async Task PairsTheClosingPassesLeaveOut_CostOnlyTheirLane()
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
                var pairs = new List<(Transaction Move, Transaction Update)>();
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
                    Assert.True(await PeerTakes(move));
                    // Admission refuses a call of a contract its sender's waiting transfer moves: as an older node's pool holds them.
                    update.TransactionRating = TransactionRating.A;
                    Assert.NotNull(TransactionData.GetPool().InsertSafe(update)); // both of every pair are waiting
                    pairs.Add((move, update));
                }
                var payer = Funded();
                var smallPayer = Funded();
                var (first, second) = (Pay(payer, 0), Pay(payer, 1));
                var small = Sign(new Transaction
                {
                    FromAddress = smallPayer.Address, ToAddress = AKey().Address, Amount = (0.05M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                }, smallPayer);
                foreach (var p in new[] { first, second, small }) Assert.True(await PeerTakes(p));
                var checkedInFull = new HashSet<string>();
                TransactionData.FullCheckingForTests = tx => checkedInFull.Add(tx.Hash);

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(first.Hash, hashes);
                Assert.Contains(second.Hash, hashes);
                Assert.Contains(small.Hash, hashes);
                Assert.All(pairs, p => Assert.False(hashes.Contains(p.Move.Hash) && hashes.Contains(p.Update.Hash))); // never both
                // Pairs both of which were checked in full and approved, and which the closing passes then left out, waiting.
                Assert.Contains(pairs, p => checkedInFull.Contains(p.Move.Hash) && checkedInFull.Contains(p.Update.Hash) && !hashes.Contains(p.Move.Hash) && !hashes.Contains(p.Update.Hash)
                    && TransactionData.GetPool().Exists(x => x.Hash == p.Move.Hash) && TransactionData.GetPool().Exists(x => x.Hash == p.Update.Hash));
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
        public Task RoomTheClosingPassesFree_IsFilledAgain() => RoomAfterTheClosingPasses(false);

        [Fact]
        public Task MeasuredTime_RoomTheClosingPassesFree_IsFilledAgain() => RoomAfterTheClosingPasses(true);

        private async Task RoomAfterTheClosingPasses(bool timed)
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

                var seen = new HashSet<string>();
                if (timed)
                {
                    long clock = 0;
                    TransactionData.ProposalMilliseconds = () => clock;
                    TransactionData.FullCheckingForTests = tx =>
                    {
                        seen.Add(tx.Hash);
                        if (seen.Count == 1)
                            clock += MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, MempoolSizeUtility.Lane.Rest) / 8;
                    };
                }

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(spent.Hash, hashes);
                Assert.DoesNotContain(overspent.Hash, hashes);
                Assert.True(InPool(overspent)); // left for a later block
                if (timed)
                {
                    Assert.Contains(overspent.Hash, seen);
                    Assert.Equal(36, seen.Count);
                }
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
        /// 29 other reserves' Recover()s (five of them near the most a mempool takes of one) wait beside an owner's, and the other
        /// two lanes are full to the corners: the priority lane's quarter of the block holds them all, the owner's among them. A
        /// Recover() padded past that most is not taken at all.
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
                Assert.False(await PeerTakes(Recover(AReserve(), 0, timestamp: now - 3001, size: 29_800)));
                var sizes = new[] { 4_500, 4_500, 4_500, 4_500, 3_000 }.Concat(Enumerable.Repeat(0, 24)).ToArray();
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

        /// <summary>
        /// Recover()s of ten reserves enter through the hub while live, then pass their ten minutes waiting in the pool. The
        /// producer's block carries the owner's live Recover() and none of them, and removes them; a peer takes and applies the
        /// block completely. The state it applies: the owner's reserve is swept to its recovery address, less the fee, and each
        /// of the ten reserves, and its recovery address, holds what it held.
        /// </summary>
        [Fact]
        public async Task RecoversAdmittedLive_ThenExpiredInThePool_AreLeftOutOfTheBlock_AndTheAppliedBalancesAreTheirOwn()
        {
            await Start();
            var now = Now;
            var expiring = Enumerable.Range(0, 10).Select(_ => AReserve(5M)).ToList();
            var late = expiring.Select(r => Recover(r, signedAt: now - 597)).ToList(); // three seconds left
            foreach (var tx in late) Assert.True(await PeerTakes(tx));
            await Task.Delay(4_000); // their ten minutes pass in the pool
            var owner = AReserve(7M);
            var owners = Recover(owner);
            Assert.True(await PeerTakes(owners));
            decimal BalanceOf(string address) => StateData.GetSpecificAccountStateTrei(address)?.Balance ?? 0M;
            var before = expiring.ToDictionary(r => r.Address, r => (Reserve: BalanceOf(r.Address), Recovery: BalanceOf(r.Recovery.Address)));

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Contains(owners.Hash, hashes);
            Assert.DoesNotContain(late, t => hashes.Contains(t.Hash));
            Assert.All(late, t => Assert.False(TransactionData.GetPool().Exists(x => x.Hash == t.Hash)));
            Assert.NotEqual(true, StateTreiStatusService.GetStatus()?.IncompleteApply); // applied whole
            Assert.Equal(0M, BalanceOf(owner.Address));
            Assert.Equal(7M - owners.Fee, BalanceOf(owner.Recovery.Address));
            Assert.All(expiring, r => Assert.Equal(before[r.Address], (BalanceOf(r.Address), BalanceOf(r.Recovery.Address))));
        }

        /// <summary>
        /// Payments of one sender, each of which its balance covers but not together (a debit elsewhere left 5 of 10): the
        /// proposal takes the first in its lane's order and the next waits, the block is taken and applied by a peer, and the
        /// ones its balance no longer covers leave the pool in the next proposal. In either order of arrival.
        /// </summary>
        [Theory]
        [InlineData(2, false)]
        [InlineData(2, true)]
        [InlineData(3, false)]
        [InlineData(3, true)]
        public async Task PaymentsAffordableAloneButNotTogether_OneIsProposed_AndTheBlockIsTaken(int count, bool reversed)
        {
            await Start();
            var sender = Funded(10M);
            var now = Now;
            var payments = Enumerable.Range(0, count).Select(i => Sign(new Transaction
            {
                FromAddress = sender.Address, ToAddress = AKey().Address, Amount = (3M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
            }, sender, reversed ? now - 10 * i : now - 100 + 10 * i)).ToList();
            foreach (var tx in payments) Assert.True(await PeerTakes(tx));
            var row = StateData.GetSpecificAccountStateTrei(sender.Address)!;
            row.Balance = 5M; // a debit elsewhere was confirmed
            StateData.GetAccountStateTrei().UpdateSafe(row);

            var block = await CraftAndRelay();

            var taken = payments.Where(p => block.Transactions.Any(t => t.Hash == p.Hash)).ToList();
            Assert.Single(taken);
            Assert.Equal(payments.OrderBy(p => p.Timestamp).First().Hash, taken[0].Hash); // the first in the lane's order
            Assert.Equal(5M - 3M - taken[0].Fee, StateData.GetSpecificAccountStateTrei(sender.Address)!.Balance);
            Assert.All(payments.Except(taken), p => Assert.True(InPool(p))); // waited, not deleted

            var next = await TransactionData.ProcessTxPool();
            Assert.DoesNotContain(next, t => payments.Any(p => p.Hash == t.Hash));
            Assert.All(payments, p => Assert.False(InPool(p))); // what its balance no longer covers is gone
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATokenTransferNoLongerCoveredLeavesBeforeItsFullCheck(bool missing)
        {
            try
            {
                await Start();
                var token = TokenUid(77);
                Token(token);
                var holder = Holder(TokenUid(76), token);
                var transfer = Transfer(holder, token, AKey().Address, Now - 5);
                Assert.True(await PeerTakes(transfer));
                var row = StateData.GetSpecificAccountStateTrei(holder.Address)!;
                var account = row.TokenAccounts!.Single(t => t.SmartContractUID == token);
                account.Balance = 1M;
                StateData.GetAccountStateTrei().UpdateSafe(row);
                Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(transfer));
                if (missing) row.TokenAccounts!.Remove(account);
                else account.Balance = 0.99M;
                StateData.GetAccountStateTrei().UpdateSafe(row);

                var refusal = (await TransactionValidatorService.VerifyTX(transfer)).Item2;
                Assert.Contains(missing ? "No tokens exist for this account" : "Insufficient Balance", refusal);
                var checks = CountFullChecks(tx => tx.Hash == transfer.Hash);
                Assert.DoesNotContain(await TransactionData.ProcessTxPool(), tx => tx.Hash == transfer.Hash);
                Assert.False(InPool(transfer));
                Assert.Equal(0, checks());
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// The same for token transfers: two of 3 each from a holder of 5, each covered alone. One is proposed and the block is
        /// taken; the other's full check refuses it once the block stands.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TokenTransfersAffordableAloneButNotTogether_OneIsProposed_AndTheBlockIsTaken(bool reversed)
        {
            await Start();
            var token = TokenUid(77);
            Token(token);
            var holder = Holder(token);
            var now = Now;
            Transaction Of(long at)
            {
                var to = AKey().Address;
                return Sign(new Transaction
                {
                    FromAddress = holder.Address, ToAddress = to, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.FTKN_TX,
                    Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = token, FromAddress = holder.Address, ToAddress = to, Amount = 3M }),
                }, holder, at);
            }
            var transfers = new[] { Of(reversed ? now - 10 : now - 100), Of(reversed ? now - 100 : now - 10) };
            foreach (var tx in transfers) Assert.True(await PeerTakes(tx));
            var row = StateData.GetSpecificAccountStateTrei(holder.Address)!;
            row.TokenAccounts![0].Balance = 5M; // a transfer elsewhere was confirmed
            StateData.GetAccountStateTrei().UpdateSafe(row);

            var block = await CraftAndRelay();

            Assert.Single(transfers, t => block.Transactions.Any(b => b.Hash == t.Hash));
            Assert.Equal(2M, StateData.GetSpecificAccountStateTrei(holder.Address)!.TokenAccounts!.Single(t => t.SmartContractUID == token).Balance);
            var next = await TransactionData.ProcessTxPool();
            Assert.DoesNotContain(next, t => transfers.Any(x => x.Hash == t.Hash));
            Assert.All(transfers, t => Assert.False(InPool(t)));
        }

        /// <summary>
        /// Transfers of a token taken by the mempool one block before a Recover() may name tokens, and still waiting after: once
        /// the rule is in force and a Recover() names the entry they credit, they wait for a later block before their full check,
        /// as those taken after the height do, with or without a restart between (the facts read before the height are read again
        /// once the chain passes it).
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TransfersTakenBeforeARuleHeight_AreJudgedByTheRuleOnceItIsInForce(bool restart)
        {
            try
            {
                ClockStandsStill();
                await Start();
                var activation = Tip + 2; // the block after the next one
                Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = Globals.RecoveryTokensNamedHeight = activation;
                var token = TokenUid(5);
                Token(token);
                var reserve = AReserve(1M);
                var now = Now;
                var transfers = new List<Transaction>();
                for (var i = 0; i < 3; i++)
                {
                    var tx = Transfer(Holder(token), token, reserve.Recovery.Address, now - 3000 + i);
                    Assert.True(await PeerTakes(tx));
                    transfers.Add(tx);
                }
                Assert.All(transfers, t => Assert.Null(CandidateFacts.Of(t).TokenCredit)); // read before the rule
                // The next block takes a payment and none of them (refused for now, so they stay): the chain passes the height.
                Assert.True(await PeerTakes(Pay(Funded(), 0)));
                var waitingHashes = transfers.Select(t => t.Hash).ToHashSet();
                TransactionData.FullCheckRefusalForTests = tx => waitingHashes.Contains(tx.Hash) ? "held for the next block" : null;
                await CraftAndRelay();
                TransactionData.FullCheckRefusalForTests = null;
                Assert.True(Tip + 1 >= activation);
                Assert.All(transfers, t => Assert.True(InPool(t)));
                var recover = RecoverLeaving(reserve, new[] { token }, now - 3200);
                Assert.True(await PeerTakes(recover));
                if (restart) CandidateFacts.ForgetAllForTests();
                var transferHashes = transfers.Select(t => t.Hash).ToHashSet();
                var checkedInFull = CountFullChecks(tx => transferHashes.Contains(tx.Hash));

                var block = await CraftAndRelay();

                Assert.Contains(block.Transactions, t => t.Hash == recover.Hash);
                Assert.DoesNotContain(block.Transactions, t => transferHashes.Contains(t.Hash));
                Assert.Equal(0, checkedInFull());
                Assert.All(transfers, t => Assert.True(InPool(t)));
                Assert.All(transfers, t => Assert.NotNull(CandidateFacts.Of(t).TokenCredit)); // read again past the height
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// The largest Recover() an honest wallet writes: 100 distinct tokens to take and 100 to leave, each id at its longest
        /// (128 characters), signed by the recovery key over both lists. The mempool takes it and the proposal carries it; the
        /// same with an extra field is over the most a Recover() carries, and the mempool does not take it.
        /// </summary>
        [Fact]
        public async Task TheLargestHonestRecover_IsTakenAndProposed_AndOneLargerIsNot()
        {
            await Start();
            TokenEntryRules();
            Assert.Equal(2 * RecoveryTokens.MaxNames, LargestNamed.Take.Concat(LargestNamed.Leave).Distinct().Count());
            Transaction Of(Reserve r, int pad) => LargestHonestRecover(r, Now, pad);
            var largest = Of(AReserve(), pad: 0);
            // Over the most a Recover() naming 200 ids carries, and within the most any transaction's Data may hold, so that it
            // is the Recover()'s own cap that refuses it.
            var most = SameBlockDebitGuard.MostRecoverChars + 2 * RecoveryTokens.MaxNames * (RecoveryTokens.MaxIdLength + 4);
            var larger = Of(AReserve(), pad: most + 100 - largest.Data.Length - ",\"Pad\":\"\"".Length);
            Assert.True(largest.Data.Length > 25_000);
            Assert.InRange(larger.Data.Length, most + 1, most + 200);
            Assert.True(larger.Data.Length < 30_720, $"{larger.Data.Length}: within the general limit");
            Assert.Null(SameBlockDebitGuard.RecoverOverItsSize(largest));
            Assert.NotNull(SameBlockDebitGuard.RecoverOverItsSize(larger));

            Assert.True(await PeerTakes(largest));
            Assert.Contains("A Recover() carries at most", (await TransactionValidatorService.VerifyTX(larger)).Item2);
            Assert.False(await PeerTakes(larger));
            Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == largest.Hash);
        }

        private static Transaction ShieldOf(Key from, decimal amount, long at, long nonce = 0)
        {
            var units = (ulong)(amount * 100_000_000M);
            var blinding = VerifiedXCore.Privacy.PrivacyField.RandomCanonical();
            var commitment = new byte[VerifiedXCore.Privacy.PlonkNative.G1CompressedSize];
            VerifiedXCore.Privacy.PlonkNative.pedersen_commit(units, blinding, commitment);
            var payload = new VerifiedXCore.Models.Privacy.PrivateTxPayload
            {
                Version = 1, Kind = "shield", Asset = "VFX", TransparentInput = from.Address, TransparentAmount = amount,
                Outs = { new VerifiedXCore.Models.Privacy.PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(commitment), NoteHashB64 = Convert.ToBase64String(VerifiedXCore.Privacy.PoseidonV1.NoteHash(units, blinding)) } },
            };
            var tx = new Transaction
            {
                Timestamp = at, FromAddress = from.Address, ToAddress = VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress,
                Amount = LedgerIntegrityRules.AsWrittenInABlock(amount), Fee = LedgerIntegrityRules.AsWrittenInABlock(0.00001M), Nonce = nonce,
                TransactionType = TransactionType.VFX_SHIELD, Data = VerifiedXCore.Privacy.PrivateTxPayloadCodec.SerializeToJson(payload),
            };
            tx.BuildPrivate((Globals.LastBlock?.Height ?? 0) + 1);
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Priv, from.Pub);
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        /// <summary>
        /// Each block 70 shields of new senders come beside one honest shield (the first 8 blocks), and a block takes 50 private
        /// transactions: half their places by arrival, half by hash. A shield that waits because the block's private places are
        /// taken is not marked as one that waited, so it keeps its arrival places: each honest shield is taken within
        /// ceil((the private transactions that came before it and still wait, plus one) / 25) blocks, 25 being the arrival half of
        /// the 50 places.
        /// </summary>
        [Fact]
        public async Task HonestShieldsBesideMoreThanABlockOfOthers_AreTakenWithinTheirArrivalBound()
        {
            await Start();
            var tip = Globals.LastBlock;
            try
            {
                var arrival = new List<string>();
                var honest = new Dictionary<string, (int Block, int Bound)>();
                var takenIn = new Dictionary<string, int>();
                var places = Globals.MaxPrivateTxPerBlock / 2;
                const int blocks = 14;
                for (var b = 0; b < blocks; b++)
                {
                    var rows = Enumerable.Range(0, 70).Select(_ => ShieldOf(Funded(), 0.001M, Now)).ToList();
                    if (b < 8) rows.Insert(rows.Count / 2, ShieldOf(Funded(), 0.001M, Now));
                    foreach (var t in rows)
                    {
                        Assert.NotNull(TransactionData.GetPool().InsertSafe(t));
                        CandidateFacts.Note(t);
                        if (b < 8 && ReferenceEquals(t, rows[rows.Count / 2]))
                        {
                            var olderWaiting = arrival.Count(h => !takenIn.ContainsKey(h));
                            honest[t.Hash] = (b, (olderWaiting + 1 + places - 1) / places);
                        }
                        arrival.Add(t.Hash);
                    }
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                    var chosen = VerifiedXCore.Privacy.PrivateTransactionTypes.TakeWhilePrivateTxCap(await TransactionData.ProcessTxPool());
                    foreach (var c in chosen) { takenIn.TryAdd(c.Hash, b); TransactionData.GetPool().DeleteManySafe(x => x.Hash == c.Hash); }
                    Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1, Hash = $"block{b}", PrevHash = Globals.LastBlock.Hash, Timestamp = Globals.LastBlock.Timestamp, StateRoot = Globals.LastBlock.StateRoot };
                }
                foreach (var (hash, (block, bound)) in honest)
                    if (block + bound < blocks)
                        Assert.True(takenIn.TryGetValue(hash, out var at) && at - block < bound,
                            $"the honest shield of block {block} taken {(takenIn.TryGetValue(hash, out var t) ? "in block " + t : "never")}, within {bound} blocks");
                Assert.Contains(honest, h => takenIn.ContainsKey(h.Key));
            }
            finally { Globals.LastBlock = tip; }
        }

        /// <summary>100 distinct token ids to take and 100 to leave, each at its longest (128 characters).</summary>
        private static readonly RecoveryTokens LargestNamed = new(
            Enumerable.Range(0, RecoveryTokens.MaxNames).Select(LongestId), Enumerable.Range(RecoveryTokens.MaxNames, RecoveryTokens.MaxNames).Select(LongestId));
        private static string LongestId(int i) => i.ToString("x4") + new string('a', RecoveryTokens.MaxIdLength - 4);

        /// <summary>The largest Recover() an honest wallet writes (<see cref="LargestNamed"/>), signed at <paramref name="signedAt"/>; with <paramref name="pad"/> an extra field.</summary>
        private static Transaction LargestHonestRecover(Reserve r, long signedAt, int pad = 0)
        {
            var named = LargestNamed;
            var sig = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(signedAt, r.Recovery.Address, r.Address, named), r.Recovery.Priv, r.Recovery.Pub);
            return Sign(new Transaction
            {
                FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.RESERVE,
                Data = pad > 0
                    ? JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = r.Recovery.Address, RecoverySigScript = sig, SignatureTime = signedAt, Tokens = new { named.Take, named.Leave }, Pad = new string('p', pad) })
                    : JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = r.Recovery.Address, RecoverySigScript = sig, SignatureTime = signedAt, Tokens = new { named.Take, named.Leave } }),
            }, r.Vault);
        }

        /// <summary>
        /// The whole of it in one block: 40 of the largest honest Recover()s of other reserves, more than the old cut of a block,
        /// let in through the hub while live, pass their ten minutes waiting; then the owner's live Recover() and five ordinary
        /// payments come. The block carries the owner's Recover() and the five payments and none of the expired ones, and a peer
        /// takes and applies it: the owner's reserve is swept, the payments paid, the other reserves hold what they held.
        /// </summary>
        [Fact]
        public async Task LiveRecoversPastTheOldCut_ExpireWhileWaiting_AndTheBlockTakesTheOwnersAndThePayments()
        {
            await Start();
            TokenEntryRules();
            var expiring = Enumerable.Range(0, 40).Select(_ => AReserve(5M)).ToList();
            var signedAt = Now - 585; // fifteen seconds left
            var late = expiring.Select(r => LargestHonestRecover(r, signedAt)).ToList();
            Assert.True(late.Sum(MempoolSizeUtility.CandidateBytes) > MempoolSizeUtility.PriorityLaneBytes); // more than the old cut held
            foreach (var tx in late) Assert.True(await PeerTakes(tx));
            while (Now - 600 <= signedAt) await Task.Delay(250); // their ten minutes pass in the pool
            var owner = AReserve(7M);
            var owners = Recover(owner);
            Assert.True(await PeerTakes(owners));
            var payments = await Payments();
            decimal BalanceOf(string address) => StateData.GetSpecificAccountStateTrei(address)?.Balance ?? 0M;
            var held = expiring.ToDictionary(r => r.Address, r => BalanceOf(r.Address));

            var block = await CraftAndRelay();

            var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
            Assert.Contains(owners.Hash, hashes);
            Assert.All(payments, p => Assert.Contains(p.Hash, hashes));
            Assert.DoesNotContain(late, t => hashes.Contains(t.Hash));
            Assert.NotEqual(true, StateTreiStatusService.GetStatus()?.IncompleteApply);
            Assert.Equal(0M, BalanceOf(owner.Address));
            Assert.All(expiring, r => Assert.Equal(held[r.Address], BalanceOf(r.Address)));
            Assert.All(late, t => Assert.False(InPool(t))); // gone from the pool by the proposal that made the block
        }

        /// <summary>
        /// Loading the pool alone took 4 s, or 6 s, of the proposal's clock (all of the lanes' checking time, or more): each lane
        /// still keeps half its own part, so a waiting payment, a Recover() and a rest-lane row are each checked and taken; the
        /// whole proposal's limit (MempoolSizeUtility.MostProposalMs) is what bounds them.
        /// </summary>
        [Theory]
        [InlineData(4_000)]
        [InlineData(6_000)]
        [InlineData(7_000)]
        public async Task ALongLoadOfThePool_LeavesEachLaneTimeUntilTheCheckDeadline(long loadMs)
        {
            await Start();
            var (priorClock, priorLoaded, priorChecking) = (TransactionData.ProposalMilliseconds, TransactionData.LoadedForTests, TransactionData.FullCheckingForTests);
            long clock = 0;
            try
            {
                var payment = Pay(Funded(), 0);
                var owners = Recover(AReserve());
                var reserveRow = ReserveRow(AReserve(1M), 0, Now, 0);
                foreach (var tx in new[] { payment, owners, reserveRow }) Assert.True(await PeerTakes(tx));
                TransactionData.ProposalMilliseconds = () => Interlocked.Read(ref clock);
                TransactionData.LoadedForTests = () => Interlocked.Add(ref clock, loadMs);
                TransactionData.FullCheckingForTests = _ => Interlocked.Add(ref clock, 50);

                var chosen = await TransactionData.ProcessTxPool();

                if (loadMs == 7_000)
                {
                    Assert.Empty(chosen);
                    Assert.Equal(loadMs, Interlocked.Read(ref clock));
                    TransactionData.LoadedForTests = null;
                    chosen = await TransactionData.ProcessTxPool();
                }
                Assert.Contains(chosen, t => t.Hash == payment.Hash);
                Assert.Contains(chosen, t => t.Hash == owners.Hash);
                Assert.Contains(chosen, t => t.Hash == reserveRow.Hash);
                Assert.True(Interlocked.Read(ref clock) <= MempoolSizeUtility.MostProposalMs + 50);
            }
            finally { (TransactionData.ProposalMilliseconds, TransactionData.LoadedForTests, TransactionData.FullCheckingForTests) = (priorClock, priorLoaded, priorChecking); }
        }
    }
}
