using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Private transactions and the fields their payload does not define. Every unshield and private transfer is sent by
    /// Shielded_Pool, and the payload reader ignores members it does not know, so two of them carrying the same
    /// "Function": "Mint()" and "ContractUID" were read by the duplicate-creation rule as two creations of one contract:
    /// the second was refused in a block and cut by the block builder, and with it, keyed by their shared sender, every
    /// later private transaction. From Globals.TypeDefinedFieldsHeight a creation is read only from the types that create
    /// (block validation and the builder alike); at every height the builder's sender-keyed cuts leave the other private
    /// transactions in (node-local), and the node logs the undefined members it sees, names only, once per transaction.
    /// Through BlockValidatorService.ValidateBlock, TransactionData.ProcessTxPool and TransactionValidatorService.VerifyTX.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TypeDefinedFieldsPrivateTests : MembershipChainTestBase
    {
        private const string CreatedUid = "abcdef0123456789:1";
        private readonly long _priorGate = Globals.TypeDefinedFieldsHeight;
        private readonly long _priorSupplyRules = Globals.PrivateTxSupplyRulesHeight;
        private readonly Dictionary<string, decimal> _priorCorrections = new(Globals.ShieldedSupplyCorrections, StringComparer.Ordinal);
        private readonly Action<string> _priorSink = PrivateTxUnknownFields.Sink;
        private readonly Func<long> _priorNow = PrivateTxUnknownFields.Now;
        private readonly string _root = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        private readonly List<string> _logged = new();
        private long _stamp = TimeUtil.GetTime() - 100;

        public TypeDefinedFieldsPrivateTests()
        {
            Globals.PrivateTxSupplyRulesHeight = 1;
            Globals.ShieldedSupplyCorrections.Clear();
            var pool = ShieldedPoolService.GetOrCreateState("VFX");
            pool.TotalShieldedSupply = 0.5M;
            pool.CurrentMerkleRoot = _root;
            PrivacyDbContext.PoolState().Update(pool);
            PrivateTxUnknownFields.ResetForTests();
            PrivateTxUnknownFields.Sink = line => { lock (_logged) _logged.Add(line); };
        }

        public override void Dispose()
        {
            PrivateTxUnknownFields.Sink = _priorSink;
            PrivateTxUnknownFields.Now = _priorNow;
            PrivateTxUnknownFields.ResetForTests();
            try { TransactionData.GetPool()?.DeleteAll(); } catch { }
            Globals.TypeDefinedFieldsHeight = _priorGate;
            Globals.PrivateTxSupplyRulesHeight = _priorSupplyRules;
            Globals.ShieldedSupplyCorrections.Clear();
            foreach (var (k, v) in _priorCorrections) Globals.ShieldedSupplyCorrections[k] = v;
            base.Dispose();
        }

        private static string RandomScalar() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        /// <summary>A private payload with <paramref name="extra"/> members added beside the ones it defines.</summary>
        private string Payload(PrivateTxPayload payload, object? extra)
        {
            var json = JObject.Parse(PrivateTxPayloadCodec.SerializeToJson(payload));
            if (extra != null)
                foreach (var p in JObject.FromObject(extra).Properties())
                    json[p.Name] = p.Value;
            return json.ToString(Formatting.None);
        }

        /// <summary>A private transfer shaped as the honest builder shapes it, plus <paramref name="extra"/> members in its Data.</summary>
        private VfxTx PrivateTransfer(object? extra = null)
        {
            var tx = new VfxTx
            {
                FromAddress = PrivacyConstants.ShieldedPoolAddress, ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 0M, Fee = 0M, Nonce = 0, Timestamp = ++_stamp, TransactionType = TransactionType.VFX_PRIVATE_TRANSFER,
                Data = Payload(new PrivateTxPayload
                {
                    Version = 1, Kind = "private_transfer", SubType = "Transfer", Asset = "VFX",
                    NullsB64 = new() { RandomScalar() }, SpentCommitmentTreePositions = new() { 0L }, MerkleRootB64 = _root, Fee = Globals.PrivateTxFixedFee,
                }, extra),
                Signature = PrivacyConstants.PlonkSignatureSentinel,
            };
            tx.BuildPrivate();
            tx.TransactionRating = TransactionRating.A; // rated, as admission does
            return tx;
        }

        private VfxTx Unshield(decimal amount)
        {
            var to = NewKey().Address;
            var tx = new VfxTx
            {
                FromAddress = PrivacyConstants.ShieldedPoolAddress, ToAddress = to, Amount = amount, Fee = 0M, Nonce = 0, Timestamp = ++_stamp,
                TransactionType = TransactionType.VFX_UNSHIELD,
                Data = Payload(new PrivateTxPayload
                {
                    Version = 1, Kind = "unshield", SubType = "Unshield", Asset = "VFX",
                    NullsB64 = new() { RandomScalar() }, SpentCommitmentTreePositions = new() { 0L }, MerkleRootB64 = _root,
                    TransparentOutput = to, TransparentAmount = amount, Fee = Globals.PrivateTxFixedFee,
                }, null),
                Signature = PrivacyConstants.PlonkSignatureSentinel,
            };
            tx.BuildPrivate();
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        private static object CreationFields => new { Function = "Mint()", ContractUID = CreatedUid };

        private async Task<bool> Take(params VfxTx[] txs) => await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, txs)), false);

        private static void Pool(params VfxTx[] txs)
        {
            foreach (var tx in txs) TransactionData.GetPool().Insert(tx);
        }

        // ── The duplicate-creation rule (consensus, at the height) ───────────────────────────────────────────

        [Fact]
        public async Task TwoPrivateTransactionsCarryingTheSameCreationFields_AreBothTakenInABlockFromTheHeight_AndOneBlockBelowTheBlockIsRefused()
        {
            await Start();
            var first = PrivateTransfer(CreationFields);
            var second = PrivateTransfer(CreationFields);
            Assert.NotEqual(first.Hash, second.Hash);

            // One block below the height: read as two creations of one contract, the block is refused.
            Globals.TypeDefinedFieldsHeight = Tip + 2;
            var tip = Tip;
            var since = DateTime.UtcNow;
            Assert.False(await Take(first, second));
            Assert.Contains(BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since), r => r.Message.Contains("Duplicate creation"));
            Assert.Equal(tip, Tip);

            // At the height the same block is taken: neither creates anything.
            Globals.TypeDefinedFieldsHeight = Tip + 1;
            Assert.True(await Take(first, second));
            Assert.Equal(tip + 1, Tip);
            Assert.Null(SmartContractStateTrei.GetSmartContractState(CreatedUid));
        }

        /// <summary>Two real creations of one contract in a block are refused at the height as below it.</summary>
        [Fact]
        public async Task TwoCreationsOfOneContract_AreStillRefusedInABlock_AtTheHeight()
        {
            await Start();
            Globals.TypeDefinedFieldsHeight = Tip + 1;
            var uid = "fedcba9876543210:1";
            VfxTx Mint(V minter, string created)
            {
                var tx = new VfxTx
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = minter.Address, ToAddress = minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                    TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = created, Data = VbtcTestContracts.BuildContractData(created, minter.Address, null), MD5List = "NA" } }),
                };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, minter.Key, minter.Pub);
                return tx;
            }
            var one = Mint(Casters[0], uid);
            var two = Mint(Casters[1], uid);
            var (ok, why) = await TransactionValidatorService.VerifyTX(one, false, true, false, null, false, Tip + 1);
            Assert.True(ok, why);
            var tip = Tip;
            var since = DateTime.UtcNow;
            Assert.False(await Take(one, two));
            Assert.Contains(BlockDiagnostics.RollbackSnapshot().Where(r => r.TimeUtc >= since), r => r.Message.Contains("Duplicate creation"));
            Assert.Equal(tip, Tip);
            Assert.True(await Take(one));
            Assert.NotNull(SmartContractStateTrei.GetSmartContractState(uid));

            // The block builder keeps one of two such creations.
            var other = "0123456789abcdef:2";
            Assert.Single(TransactionData.DropDuplicateContractCreations(new List<VfxTx> { Mint(Casters[2], other), Mint(Casters[3], other) }));
        }

        // ── The block builder (node-local, any height) ───────────────────────────────────────────────────────

        [Fact]
        public async Task OnePrivateTransactionCutFromAProposal_DoesNotTakeTheLaterPrivateTransactionsWithIt()
        {
            await Start();

            // Below the height the second of two carrying the same creation fields is cut; the plain one after it stays.
            Globals.TypeDefinedFieldsHeight = Tip + 2;
            var first = PrivateTransfer(CreationFields);
            var second = PrivateTransfer(CreationFields);
            var plain = PrivateTransfer();
            Pool(first, second, plain);
            var proposed = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToList();
            Assert.Contains(first.Hash, proposed);
            Assert.DoesNotContain(second.Hash, proposed);
            Assert.Contains(plain.Hash, proposed);
            Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == second.Hash)); // left in the pool for a later block

            // From the height all three are proposed.
            Globals.TypeDefinedFieldsHeight = Tip + 1;
            CandidateFacts.ForgetAllForTests(); CandidateFacts.ReadRuleHeights(); // a node's rule heights are set before it reads its pool: the facts read under the old height go
            proposed = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToList();
            Assert.Equal(new[] { first.Hash, second.Hash, plain.Hash }.OrderBy(h => h), proposed.OrderBy(h => h));
            TransactionData.GetPool().DeleteAll();

            // An unshield the pool's supply cannot cover with the one before it is cut; the private transfer after it stays,
            // at the height and below it.
            foreach (var gate in new[] { Tip + 2, Tip + 1 })
            {
                Globals.TypeDefinedFieldsHeight = gate;
                CandidateFacts.ForgetAllForTests(); CandidateFacts.ReadRuleHeights(); // a node's rule heights are set before it reads its pool: the facts read under the old height go
                var taken = Unshield(0.3M);
                var over = Unshield(0.3M);
                var after = PrivateTransfer();
                Pool(taken, over, after);
                proposed = (await TransactionData.ProcessTxPool()).Select(t => t.Hash).ToList();
                Assert.Contains(taken.Hash, proposed);
                Assert.DoesNotContain(over.Hash, proposed);
                Assert.Contains(after.Hash, proposed);
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// The producer's read-work budget for carried contract bodies (LedgerIntegrityRules.WithinContractReadBudget, from
        /// Globals.ContractBlockReadBudgetHeight) counts nothing for a private transaction, as block validation counts
        /// nothing: its Data is its payload, and a "Data" member beside it is not a body. Private transfers padded with such
        /// members neither push out a transaction carrying a real body nor, keyed by their shared sender, the private
        /// transactions after them. Through BlockchainData.CraftBlock_V5, the block builder the validator loop calls.
        /// </summary>
        [Fact]
        public async Task PrivateTransactionsPaddedWithContractBodies_DoNotPushOutLaterPrivateOrContractTransactions()
        {
            var priorBudget = (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight, Globals.ContractBodyKeySpellingHeight);
            try
            {
                await Start();
                AccountData.GetAccounts().InsertSafe(new Account { Address = Producer.Address, PublicKey = Producer.Pub, PrivateKey = "0" + Producer.Key.secret.ToString("x") });
                Globals.ValidatorAddress = Producer.Address;
                var height = Tip + 1;
                Globals.ContractBlockReadBudgetHeight = height;
                Globals.ContractReadLimitsHeight = 1;          // bodies' reads are counted in a block
                Globals.ContractBodyKeySpellingHeight = 1;     // and found under a key in any spelling

                var uid = "0123456789abcdef:7";
                var minter = Casters[0];
                var body = VbtcTestContracts.BuildContractData(uid, minter.Address, null);
                var mint = new VfxTx
                {
                    Timestamp = ++_stamp, FromAddress = minter.Address, ToAddress = minter.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                    TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
                };
                mint.Fee = FeeCalcService.CalculateTXFee(mint);
                mint.Build();
                mint.Signature = SignatureService.CreateSignature(mint.Hash, minter.Key, minter.Pub);
                mint.TransactionRating = TransactionRating.A;
                long bodyUnits;
                using (var work = VerifiedXCore.Trillium.ContractReadWork.Begin())
                {
                    LedgerIntegrityRules.ContractBodyAllowed(mint, height); // as a mempool and a producer count it, the body's length with it
                    bodyUnits = work.Units;
                }
                Assert.True(bodyUnits > 0);
                // Room for one body's read work and no more.
                Globals.MaxBlockContractReadWork = bodyUnits * 10 / 9 + 10;

                var padded = new[] { "Data", "data", "DATA" }.Select(key => PrivateTransfer(new Dictionary<string, object> { [key] = body })).ToList();
                var later = PrivateTransfer();
                Pool(padded.Append(later).Append(mint).ToArray());

                var answer = ProofUtility.ComputeVrf(Producer.Pub, height, VrfSeed.ThirdInput(height, Globals.LastBlock.Hash) ?? Globals.LastBlock.Hash).ProofHash;
                var block = await BlockchainData.CraftBlock_V5(Producer.Address, 1, answer, height, false, true);
                Assert.NotNull(block);
                var carried = block!.Transactions.Select(t => t.Hash).ToList();
                foreach (var tx in padded) Assert.Contains(tx.Hash, carried);
                Assert.Contains(later.Hash, carried);
                Assert.Contains(mint.Hash, carried);
            }
            finally
            {
                (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork, Globals.ContractReadLimitsHeight, Globals.ContractBodyKeySpellingHeight) = priorBudget;
            }
        }

        // ── Log-only reporting of undefined fields (node-local, any height) ──────────────────────────────────

        [Fact]
        public async Task AFieldThePayloadDoesNotDefine_IsLoggedOnceWithItsNameAndNeverItsValue()
        {
            await Start();
            const string secret = "value-that-must-not-be-logged";
            var tx = PrivateTransfer(new { Function = "Mint()", ContractUID = CreatedUid, Memo = secret });

            // Admission, again, and block validation's verdict on it: one line.
            Assert.True((await TransactionValidatorService.VerifyTX(tx)).Item1);
            Assert.True((await TransactionValidatorService.VerifyTX(tx)).Item1);
            Assert.True((await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, Tip + 1)).Item1);
            var line = Assert.Single(_logged);
            Assert.Contains(tx.Hash, line);
            Assert.Contains(nameof(TransactionType.VFX_PRIVATE_TRANSFER), line);
            Assert.Contains("Function", line);
            Assert.Contains("ContractUID", line);
            Assert.Contains("Memo", line);
            Assert.DoesNotContain("Mint()", line);
            Assert.DoesNotContain(CreatedUid, line);
            Assert.DoesNotContain(secret, line);

            // Nothing is refused for it, and a transaction with only the payload's own fields (in any case, as the reader
            // binds them) logs nothing.
            _logged.Clear();
            var clean = PrivateTransfer();
            var upper = JObject.Parse(clean.Data!);
            upper["ASSET"] = upper["asset"];
            upper.Remove("asset");
            clean.Data = upper.ToString(Formatting.None);
            clean.BuildPrivate();
            await TransactionValidatorService.VerifyTX(clean);
            Assert.Empty(_logged);

            // Base64-wrapped Data is read as the payload reader reads it, and an output's own members are checked too.
            var wrapped = PrivateTransfer();
            var withOutput = JObject.Parse(wrapped.Data!);
            withOutput["outs"] = new JArray(new JObject { ["i"] = 0, ["c"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(PlonkNative.G1CompressedSize)), ["Hint"] = secret });
            wrapped.Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(withOutput.ToString(Formatting.None)));
            wrapped.BuildPrivate();
            var (wrappedOk, wrappedWhy) = await TransactionValidatorService.VerifyTX(wrapped);
            Assert.True(wrappedOk, wrappedWhy);
            var outLine = Assert.Single(_logged);
            Assert.Contains("outs[].Hint", outLine);
            Assert.DoesNotContain(secret, outLine);

            // A transaction refused by its own checks takes no line: here one whose hash is not its content's.
            _logged.Clear();
            var refused = PrivateTransfer(new { Function = "Mint()" });
            refused.Hash = new string('0', 64);
            Assert.False((await TransactionValidatorService.VerifyTX(refused)).Item1);
            Assert.Empty(_logged);
        }

        [Fact]
        public async Task TheUndefinedFieldsLog_TakesAtMostAFewLinesAMinute()
        {
            await Start();
            var now = 1_000_000L;
            PrivateTxUnknownFields.Now = () => now;
            var txs = Enumerable.Range(0, PrivateTxUnknownFields.MaxLinesPerMinute + 5).Select(i => PrivateTransfer(new { Extra = i })).ToList();
            foreach (var tx in txs) await TransactionValidatorService.VerifyTX(tx);
            Assert.Equal(PrivateTxUnknownFields.MaxLinesPerMinute, _logged.Count);

            // The next minute, those not yet logged are logged when seen again, and those logged are not logged again.
            now += 60;
            foreach (var tx in txs) await TransactionValidatorService.VerifyTX(tx);
            Assert.Equal(txs.Count, _logged.Count);
            Assert.Equal(txs.Count, _logged.Distinct().Count());
        }
    }
}
