using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcBlock = NBitcoin.Block;
using BtcTx = NBitcoin.Transaction;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Shared ground for the Bitcoin attestation tests: a fresh state, vBTC validators registered on chain (four holding
    /// the validator balance, one not), and helpers that go through the node's own entry points:
    /// TransactionValidatorService.VerifyTX to judge a transaction and StateData.UpdateTreis to apply a block.
    /// </summary>
    public abstract partial class BtcAttestTestBase : IDisposable
    {
        /// <summary>The recording height (H1) these tests run with.</summary>
        protected const long H1 = 100;

        protected sealed record V(PrivateKey Key, string Pub, string Address);

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly VfxBlock _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorTestNet = Globals.IsTestNet;
        private readonly long _priorObserve = Globals.BitcoinAttestationObserveHeight;
        private readonly long _priorRecord = Globals.BitcoinAttestationRecordHeight;
        private readonly long _priorEnforce = Globals.BitcoinAttestationHeight;
        private readonly long _priorCheckpointHeight = Globals.BitcoinCheckpointHeightMainnet;
        private readonly string _priorCheckpointHeaders = Globals.BitcoinCheckpointHeadersMainnet;
        // The withdrawal rules that both networks are already past. The recording height is always above them.
        private readonly long[] _priorWithdrawalGates =
        {
            Globals.WithdrawalEscrowHeight, Globals.V2WithdrawalExpiryFixHeight, Globals.V2WithdrawalOwnerAddBackFixHeight,
            Globals.VbtcWithdrawalConcurrencyHeight, Globals.VbtcCancellationVoteRulesHeight, Globals.WithdrawalUniqueIdRulesHeight,
        };

        /// <summary>Four registered validators that hold the validator balance.</summary>
        private readonly long _priorPathAudit = Globals.PathAuditRulesHeight;
        private readonly bool _priorFrostLibrary = Globals.FrostFFIAvailable;
        /// <summary>A peer takes what this node sends from its wallet routes: what they relay is not what these tests check.</summary>
        private readonly PeersTakeEverySend _peers = new();
        protected readonly List<V> Signers = Enumerable.Range(0, 4).Select(_ => NewKey()).ToList();
        /// <summary>Registered and active, but without the validator balance.</summary>
        protected readonly V Unfunded = NewKey();
        protected readonly V Minter = NewKey();

        protected BtcAttestTestBase(bool realMainnetRules)
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"btcattest_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.IsTestNet = false; // Bitcoin mainnet addresses and transactions
            Globals.BitcoinAttestationObserveHeight = H1;
            Globals.BitcoinAttestationRecordHeight = H1;
            Globals.BitcoinAttestationHeight = long.MaxValue; // no enforcement height unless a test sets one
            Globals.PathAuditRulesHeight = H1;               // as released: the second path audit's rules start with recording
            Globals.FrostFFIAvailable = true;                // the validators here have a FROST library that passed its check
            BtcChainRules.OverrideForTests = realMainnetRules ? null : BtcChainRules.Regtest;
            BtcAttestRules.DepthOverride = realMainnetRules ? null : 3;
            // The signers' wait for a pin's block to settle is a matter of blocks passing, tested on its own
            // (BtcAttest10); the other tests have the signers act in the block after the pin.
            BtcWithdrawalSigner.SettleBlocksOverride = 0;
            VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.SigningDepthOverride = 0;
            Globals.WithdrawalEscrowHeight = 1;
            Globals.V2WithdrawalExpiryFixHeight = 1;
            Globals.V2WithdrawalOwnerAddBackFixHeight = 1;
            Globals.VbtcWithdrawalConcurrencyHeight = 1;
            Globals.VbtcCancellationVoteRulesHeight = 1;
            Globals.WithdrawalUniqueIdRulesHeight = 1;
            StateWriteContext.Clear();
            DbContext.Initialize();
            Globals.LastBlock = new VfxBlock { Height = H1 - 2 }; // a chain two blocks short of the recording height

            long h = 10;
            foreach (var v in Signers.Append(Unfunded))
            {
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = h, Hash = $"h{h}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx>
                    {
                        new VfxTx
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + h,
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = false }),
                        },
                    },
                });
                h++;
            }
            AppliedBlocks.Clear();
            SeedAccounts();
            GiveBackLocksOracle.Watch();
        }

        /// <summary>The balances the fixture starts from (state that no block of the test creates; seeded again before a replay).</summary>
        protected virtual void SeedAccounts()
        {
            foreach (var v in Signers)
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Unfunded.Address, Balance = 4_999M, Nonce = 0 });
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Minter.Address, Balance = 100M, Nonce = 0 });
        }

        /// <summary>What is kept in short of a fixed withdrawal (<see cref="FixedFigures"/>) is, at the end of every test, what its row says.</summary>
        private static List<string> KeptInShortWrongly()
        {
            if (DbContext.DB_BtcAttest == null) return new List<string>();
            try
            {
                return BtcAttestStore.Db.GetCollection<FixedFigures>(FixedFigures.Collection).FindAll().ToList()
                    .Select(kept => (Kept: kept, Row: BtcAttestStore.Withdrawal(kept.Ref)))
                    .Where(k => k.Row != null && (k.Row.State != VaultWithdrawalState.Pinned || JsonConvert.SerializeObject(FixedFigures.Of(k.Row)) != JsonConvert.SerializeObject(k.Kept)))
                    .Select(k => $"{k.Kept.Ref} ({k.Row!.State}) is kept in short as {JsonConvert.SerializeObject(k.Kept)}").ToList();
            }
            catch (ObjectDisposedException) { return new List<string>(); } // a test that closes the databases itself
        }

        /// <summary>Every block applied by this test, in order.</summary>
        protected static readonly List<VfxBlock> AppliedBlocks = new();

        public virtual void Dispose()
        {
            var keptWrong = new List<string>();
            try
            {
                keptWrong.AddRange(GiveBackLocksOracle.StopAndTell());
                keptWrong.AddRange(KeptInShortWrongly());
            }
            finally { PutBack(); } // also when the store can no longer be read: what stays set is set for every test after this one
            Assert.True(keptWrong.Count == 0, string.Join(Environment.NewLine, keptWrong));
        }

        private void PutBack()
        {
            _peers.Dispose();
            try { DbContext.CloseDB(); } catch { }
            KeptPaymentsCache.ClearForTests(); // nothing kept in memory of this test's stores
            (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (null, null);
            // Tests only: a rule of the large vaults' matching left out for a whole run (VFX_LARGE_RULE_OFF), to show which tests fail without it.
            BtcWithdrawals.LargeRuleOffForTests = Environment.GetEnvironmentVariable("VFX_LARGE_RULE_OFF");
            (BtcWithdrawals.LargeTurnsForTests, BtcWithdrawals.LargeTurnReadsAfreshForTests, BtcWithdrawals.LargeVaultUnitsForTests) = (null, false, null);
            (BtcWithdrawals.CheckFixesAgainstKeptForTests, BtcWithdrawals.OnClosingForTests) = (false, null);
            StateWriteContext.Clear();
            BtcChainRules.OverrideForTests = null;
            BtcAttestRules.DepthOverride = null;
            BtcAttestRules.StuckPinBlocksOverride = null;
            BtcWithdrawalSigner.SettleBlocksOverride = null;
            VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.SigningDepthOverride = null;
            VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.UnwatchedVaultsSignedForTests = false;
            Globals.BitcoinAttestationObserveHeight = _priorObserve;
            Globals.BitcoinAttestationRecordHeight = _priorRecord;
            Globals.BitcoinAttestationHeight = _priorEnforce;
            Globals.PathAuditRulesHeight = _priorPathAudit;
            Globals.FrostFFIAvailable = _priorFrostLibrary;
            Globals.BitcoinCheckpointHeightMainnet = _priorCheckpointHeight;
            Globals.BitcoinCheckpointHeadersMainnet = _priorCheckpointHeaders;
            Globals.WithdrawalEscrowHeight = _priorWithdrawalGates[0];
            Globals.V2WithdrawalExpiryFixHeight = _priorWithdrawalGates[1];
            Globals.V2WithdrawalOwnerAddBackFixHeight = _priorWithdrawalGates[2];
            Globals.VbtcWithdrawalConcurrencyHeight = _priorWithdrawalGates[3];
            Globals.VbtcCancellationVoteRulesHeight = _priorWithdrawalGates[4];
            Globals.WithdrawalUniqueIdRulesHeight = _priorWithdrawalGates[5];
            Globals.IsTestNet = _priorTestNet;
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        protected static V NewKey()
        {
            var key = TestKeys.New();
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new V(key, pub, AccountData.GetHumanAddress(pub));
        }

        protected static string NewTaprootAddress() =>
            FrostDkgAttestation.DeriveTaprootAddress(Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant(), Network.Main)!;

        protected static NBitcoin.Script ScriptOf(string address) => BitcoinAddress.Create(address, Network.Main).ScriptPubKey;

        protected static string Outpoint(BtcTx tx, long vout) => BtcAttestStore.OutpointKey(tx.GetHash().ToString(), vout);

        // ── The node's entry points ─────────────────────────────────────────────────────────────────────────

        /// <summary>Applies a block the way the node does, and moves the tip to it.</summary>
        protected static async Task Apply(long height, params VfxTx[] txs)
        {
            var block = new VfxBlock { Height = height, Hash = $"b{height}", StateRoot = "root" + height, Timestamp = TimeUtil.GetTime(), Transactions = txs.ToList() };
            RecordedBlocks?.Add((block, SettingsNow()));
            if (!await StateData.UpdateTreis(block)) Assert.True(false, WhyTheApplyFailed(height));
            Globals.LastBlock = block;
            AppliedBlocks.Add(block);
            if (RecordedBlocks != null) RecordedStates.Add(StateAsText());
        }

        /// <summary>What the node logged while the block at <paramref name="height"/> failed to apply (its error log is written in the background).</summary>
        private static string WhyTheApplyFailed(long height)
        {
            System.Threading.Thread.Sleep(500);
            var log = Path.Combine(Globals.CustomPath ?? "", "RBX", "Databases", "errorlog.txt");
            var lines = File.Exists(log) ? File.ReadAllLines(log).Where(l => l.Length > 0).TakeLast(6).Select(l => l.Length > 600 ? l[..600] : l) : new[] { "no error log" };
            // The whole log kept beside the test's files: the first fault of the block is often not among the last lines.
            var kept = Path.Combine(Path.GetTempPath(), $"apply-failed-{height}-{Guid.NewGuid():N}.log");
            if (File.Exists(log)) File.Copy(log, kept);
            return $"block {height} did not apply; node-local fault {StateData.LastApplyHadNodeLocalFault}; whole error log in {kept}; error log ends:\n{string.Join("\n", lines)}";
        }

        /// <summary>Block validation's verdict on a transaction of the block at <paramref name="height"/>.</summary>
        protected static async Task<(bool Ok, string Why)> Verify(VfxTx tx, long height)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, false, true, false, null, false, height);
            return (ok, why);
        }

        /// <summary>
        /// Moves the chain to <paramref name="height"/> the way a node gets there over a long stretch: the validators
        /// kept registering (they count as active for 1,000 blocks) and the first block of every epoch on the way
        /// stored its signer set.
        /// </summary>
        protected async Task AdvanceTo(long height)
        {
            while (true)
            {
                var tip = Globals.LastBlock.Height;
                var epochStart = H1 + ((tip - H1) / BtcAttestRules.EpochBlocks + 1) * BtcAttestRules.EpochBlocks;
                if (epochStart > height) break;
                var h = epochStart - 20;
                foreach (var v in Signers)
                {
                    BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                    {
                        Height = h, Hash = $"h{h}-{Guid.NewGuid():N}",
                        Transactions = new List<VfxTx>
                        {
                            new VfxTx
                            {
                                TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + h,
                                Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = false }),
                            },
                        },
                    });
                    h++;
                }
                await Apply(epochStart);
            }
            if (Globals.LastBlock.Height < height) await Apply(height);
        }

        /// <summary>The block at the recording height: the Bitcoin view starts and the first signer set is stored.</summary>
        /// <summary>The other rules for withdrawals and exits Marigold runs, from block 1; returns what puts them back.</summary>
        protected static Action MarigoldExitRulesFromOne()
        {
            var names = "ExitShareGivenBackHeight ExitReopenFromVoidingBlockHeight ShownPaymentHoldsItsCoinsHeight RewindMustDivergeHeight VaultShortfallSharedFromStartHeight VaultFiguresHeight SharedCoinReplacementHeight VaultBlockTotalExactHeight TakeoverPayoutBoundHeight CoinBacksHeight DepthAtCreditHeight ReplacedKeyCoinsHeight VaultFeesBookedHeight SweepRateRingHeight RekeyFloorStepHeight ExpiredExitRefundHeight HeldRowsTurnHeight WithdrawalOwnScriptAttributionHeight StoredReadOncePerBlockHeight BridgeGiveBackMinimumHeight BackingFourInputsHeight VaultRemainderMinimumHeight ExitPartRefundHeight ExitPartUnpaidRefundHeight ExitPartTakeoverHeight".Split(' ');
            var back = new List<Action>();
            foreach (var name in names)
            {
                var field = typeof(Globals).GetField(name);
                var property = typeof(Globals).GetProperty(name);
                if (field != null) { var was = field.GetValue(null); field.SetValue(null, 1L); back.Add(() => field.SetValue(null, was)); }
                else if (property != null) { var was = property.GetValue(null); property.SetValue(null, 1L); back.Add(() => property.SetValue(null, was)); }
                else throw new InvalidOperationException(name);
            }
            return () => back.ForEach(b => b());
        }

        protected static Task Start()
        {
            BtcWithdrawals.LargeRuleOffForTests = Environment.GetEnvironmentVariable("VFX_LARGE_RULE_OFF"); // tests only: see Dispose
            return Apply(H1);
        }

        /// <summary>What <paramref name="work"/> returns, and how many signature checks it ran (each held up by <paramref name="slowBy"/>).</summary>
        protected static async Task<(T Result, int Checks)> CountingChecks<T>(Func<Task<T>> work, int slowBy = 0)
        {
            var checks = 0;
            var prior = SignatureService.BeforeVerifyForTests;
            SignatureService.BeforeVerifyForTests = () =>
            {
                System.Threading.Interlocked.Increment(ref checks);
                if (slowBy > 0) System.Threading.Thread.Sleep(slowBy);
            };
            try { return (await work(), checks); }
            finally { SignatureService.BeforeVerifyForTests = prior; }
        }

        /// <summary>
        /// Creates a vBTC V2 vault on chain (a contract creation applied in a block) and returns its identity.
        /// <paramref name="keyHolders"/> are the validators that hold its key shares (the four funded validators when given).
        /// </summary>
        protected async Task<(string Uid, string Address, NBitcoin.Script Script)> CreateVault(long vfxHeight, string? depositAddress = null, IEnumerable<V>? keyHolders = null, bool isS3C = false, string? named = null)
        {
            var address = depositAddress ?? NewTaprootAddress();
            var uid = named ?? FrostDkgAttestation.NewContractUid();
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, address, isS3C: isS3C, snapshot: keyHolders?.Select(k => k.Address));
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Build();
            await Apply(vfxHeight, tx);
            return (uid, address, ScriptOf(address));
        }

        // ── Reports ─────────────────────────────────────────────────────────────────────────────────────────

        protected static BtcReportSignature Sign(V validator, BtcReport report) => new()
        {
            ValidatorAddress = validator.Address,
            Signature = SignatureService.CreateSignature(BtcReport.SigningMessage(report.Hash()), validator.Key, validator.Pub),
        };

        /// <summary>Signs a report (by three of the four funded validators unless told otherwise) and wraps it in its transaction.</summary>
        protected VfxTx Signed(BtcReport report, IEnumerable<V>? signers = null)
        {
            report.Signatures = (signers ?? Signers.Take(3)).Select(v => Sign(v, report)).ToList();
            return Tx(report);
        }

        /// <summary>The transaction that carries a report; a rewind travels in its own type.</summary>
        protected static VfxTx Tx(BtcReport report) =>
            BtcAttestTxValidator.Create(report.Rewind == true ? TransactionType.VBTC_V2_BTC_REORG : TransactionType.VBTC_V2_BTC_REPORT, report.ToCanonicalJson());

        /// <summary>The event for the transaction at <paramref name="position"/> of a block, with its proof.</summary>
        protected static BtcReportEvent EventFor(BtcBlock block, int position)
        {
            var txids = block.Transactions.Select(t => t.GetHash().ToString()).ToList();
            return new BtcReportEvent { Position = position, TxHex = BtcTxInclusion.ToStrippedHex(block.Transactions[position]), Branch = BtcMerkle.BranchFor(txids, position) };
        }

        // ── A Bitcoin chain made for the test (regtest proof-of-work) ───────────────────────────────────────

        /// <summary>
        /// A chain of real Bitcoin blocks at regtest difficulty: real transactions, real Merkle roots, headers that meet
        /// their target. Built with NBitcoin, checked by the node's own code.
        /// </summary>
        protected sealed class Btc
        {
            private readonly long _firstHeight;
            private readonly List<BtcBlock> _blocks = new();
            private readonly List<BtcHeader> _headers = new();
            private uint _time;
            private bool _easyNext;
            /// <summary>
            /// The target of this chain's ordinary blocks. Regtest's easiest by default; a test of the testnet rule
            /// sets a harder one, and <see cref="MineEasy"/> then makes the blocks that use the easiest.
            /// </summary>
            public uint Bits = 0x207fffffu;
            /// <summary>The version of the blocks mined next.</summary>
            public int Version = 0x20000000;
            /// <summary>Moves this chain's clock on, so the next block is timed that much later than it would be.</summary>
            public void Skip(uint seconds) => _time += seconds;

            public Btc(long firstHeight, uint time = 1_760_000_000)
            {
                _firstHeight = firstHeight;
                _time = time;
            }

            public long Tip => _firstHeight + _blocks.Count - 1;
            public BtcBlock Block(long height) => _blocks[(int)(height - _firstHeight)];
            public BtcHeader Header(long height) => _headers[(int)(height - _firstHeight)];
            public List<string> HeaderHexes(long from, long to) =>
                Enumerable.Range(0, (int)Math.Max(0, to - from + 1)).Select(i => Header(from + i).Hex).ToList();

            /// <summary>A second chain that shares this one's blocks up to <paramref name="height"/> and differs after it.</summary>
            public Btc ForkAfter(long height)
            {
                var fork = new Btc(_firstHeight, 0);
                for (var h = _firstHeight; h <= height; h++)
                {
                    fork._blocks.Add(Block(h));
                    fork._headers.Add(Header(h));
                }
                fork._time = Header(height).Time;
                fork.Bits = Bits;
                return fork;
            }

            /// <summary>Mines the next block with these transactions after its coinbase; returns its height.</summary>
            public long Mine(params BtcTx[] txs) => MineWithCoinbase(null, txs);

            /// <summary>
            /// Mines a block as the testnet rule allows: timed more than twenty minutes after its parent, at the
            /// easiest target. What anyone can make in a moment.
            /// </summary>
            public long MineEasy(params BtcTx[] txs)
            {
                _easyNext = true;
                try { return MineWithCoinbase(null, txs); }
                finally { _easyNext = false; }
            }

            /// <summary>As <see cref="Mine"/>, with further outputs on the coinbase transaction (a miner paying out directly).</summary>
            public long MineWithCoinbase(IEnumerable<(NBitcoin.Script Script, long Sats)>? coinbaseOutputs, params BtcTx[] txs)
            {
                var height = _firstHeight + _blocks.Count;
                var block = Network.Main.Consensus.ConsensusFactory.CreateBlock();
                block.Header.Version = Version;
                block.Header.HashPrevBlock = _headers.Count == 0 ? uint256.Zero : uint256.Parse(_headers[^1].Hash);
                _time += _easyNext ? 1201u : 600u;
                block.Header.BlockTime = DateTimeOffset.FromUnixTimeSeconds(_time);
                block.Header.Bits = new Target(_easyNext ? 0x207fffffu : Bits);

                var coinbase = Network.Main.CreateTransaction();
                coinbase.Inputs.Add(new TxIn(new OutPoint(uint256.Zero, uint.MaxValue), new NBitcoin.Script(Op.GetPushOp(height), Op.GetPushOp(RandomUtils.GetBytes(8)))));
                coinbase.Outputs.Add(Money.Coins(3.125m), new NBitcoin.Key().PubKey.Hash.ScriptPubKey);
                foreach (var (script, sats) in coinbaseOutputs ?? Array.Empty<(NBitcoin.Script, long)>())
                    coinbase.Outputs.Add(Money.Satoshis(sats), script);
                block.Transactions.Add(coinbase);
                foreach (var tx in txs) block.Transactions.Add(tx);
                block.UpdateMerkleRoot();

                BtcHeader? header;
                while (!BtcHeader.TryParse(Convert.ToHexString(block.Header.ToBytes()).ToLowerInvariant(), out header) || !header!.MeetsOwnTarget())
                    block.Header.Nonce++;
                _blocks.Add(block);
                _headers.Add(header!);
                return height;
            }

            public void MineEmpty(int count)
            {
                for (var i = 0; i < count; i++) Mine();
            }
        }

        /// <summary>A Bitcoin transaction spending <paramref name="spends"/> (or a coin from nowhere) and paying these outputs.</summary>
        protected static BtcTx Pay(IEnumerable<OutPoint>? spends, params (NBitcoin.Script Script, long Sats)[] outputs)
        {
            var tx = Network.Main.CreateTransaction();
            foreach (var prev in spends ?? new[] { new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0) })
                tx.Inputs.Add(new TxIn(prev));
            foreach (var (script, sats) in outputs)
                tx.Outputs.Add(Money.Satoshis(sats), script);
            return tx;
        }

        protected static BtcTx Pay(NBitcoin.Script script, long sats) => Pay(null, (script, sats));

        protected static NBitcoin.Script Elsewhere() => new NBitcoin.Key().PubKey.Hash.ScriptPubKey;
    }
}
