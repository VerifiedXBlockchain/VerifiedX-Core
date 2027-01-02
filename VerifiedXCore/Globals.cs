using ImageMagick;
using Microsoft.AspNetCore.SignalR;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.DST;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security;
using System.Collections.Generic;

namespace VerifiedXCore
{
    public static partial class Globals
    {
        static Globals()
        {
            var Source = new CancellationTokenSource();
            Source.Cancel();
            CancelledToken = Source.Token;

            if (MaxBlockCasters < 3)
                MaxBlockCasters = 3;
            else if (MaxBlockCasters > 5)
                MaxBlockCasters = 5;
        }

        public class MethodCallCount
        {
            public int Enters { get; set; }
            public int Exits { get; set; }
            public int Exceptions { get; set; }
        }

        public class SwaggerResponse
        {
            public bool Success { get; set; }
            public string Message { get; set; }
        }


        #region Timers
        public static bool IsTestNet = false;
        public static bool IsCustomTestNet = false;
        public static string CustomTestNetName = "";
        /// <summary>
        /// The chain epochs in force (Services.ChainEpochs): set from <see cref="ChainEpochsMainnet"/>,
        /// <see cref="ChainEpochsTestnet"/> or a custom testnet's configuration when the heights are applied.
        /// </summary>
        public static IReadOnlyList<Services.ChainEpochs.Entry> ChainEpochList = Array.Empty<Services.ChainEpochs.Entry>();
        /// <summary>Mainnet's chain epochs, pinned in the release ("height:number,..."; empty: epoch 0 throughout).</summary>
        public const string ChainEpochsMainnet = "";
        /// <summary>The live testnet's chain epochs, pinned in the release.</summary>
        public const string ChainEpochsTestnet = "";
        /// <summary>A custom testnet's chain epochs, from its configuration (ChainEpochs=...).</summary>
        public static string CustomTestNetChainEpochs = "";

        public static string LeadAddress = "RBXpH37qVvNwzLjtcZiwEnb3aPNG815TUY";      
        public static Timer? ValidatorListTimer;//checks currents peers and old peers and will request others to try. 
        public static Timer? DBCommitTimer;//checks dbs and commits log files. 
        public static Timer? ConnectionHistoryTimer;//process connections and history of them
        public static Timer? ValidatorRegistryCleanupTimer;//HAL-11 Fix: cleans up stale pending validators and reconciles registry

        #endregion

        #region Global General Variables
        public static byte AddressPrefix = 0x3C; //address prefix 'R'        
        public static ConcurrentDictionary<string, AdjNodeInfo> AdjNodes = new ConcurrentDictionary<string, AdjNodeInfo>(); // IP Address        
        public static ConcurrentDictionary<string, bool> Signers = new ConcurrentDictionary<string, bool>();
        public static ConcurrentDictionary<string, bool> RetiredSigners = new ConcurrentDictionary<string, bool>();
        public static ConcurrentDictionary<string, MethodCallCount> MethodDict = new ConcurrentDictionary<string, MethodCallCount>();
        public static ConcurrentDictionary<string, ReserveTransactions> ReserveTransactionsDict = new ConcurrentDictionary<string, ReserveTransactions>();
        public static ConcurrentDictionary<string, string> SeedDict = new ConcurrentDictionary<string, string>();
        public static ConcurrentDictionary<string, TokenDetails> Tokens = new ConcurrentDictionary<string, TokenDetails>();
        public static ConcurrentDictionary<long, string> ProofBlockHashDict = new ConcurrentDictionary<long, string>();
        public static ConcurrentDictionary<string, ReserveAccountUnlockKey> ReserveAccountUnlockKeys = new ConcurrentDictionary<string, ReserveAccountUnlockKey>();
        public static string SignerCache = "";
        public static string IpAddressCache = "";
        public static object SignerCacheLock = new object();
        public static string FortisPoolCache = "";
        public static Block LastBlock = new Block { Height = -1 };
        public static Block NextValidatorBlock = new Block { Height = -1 };
        public static Adjudicators? LeadAdjudicator = null;
        public static Guid AdjudicatorKey = Adjudicators.AdjudicatorData.GetAdjudicatorKey();
        public static BeaconReference BeaconReference = new BeaconReference();
        public static Beacons? SelfBeacon = null;
        public static long LastBlockAddedTimestamp = TimeUtil.GetTime();
        public static long BlockTimeDiff = 0;
        public static Block? LastWonBlock = null;
        public static Process GUIProcess;
        public static bool IsFork = false;
        public static bool ElectrumXConnected = false;
        public static DateTime ElectrumXLastCommunication = DateTime.Now;
        public static bool BTCAccountCheckRunning = false;
        public static Blockchain Blockchain { get; set; }
        public static List<ClientSettings> ClientSettings { get; set; }
        public static NBitcoin.Network BTCNetwork { get; set; }
        public static string SegwitP2SHStartPrefix { get; set; }
        public static string SegwitTaprootStartPrefix { get; set; }
        public static Bitcoin.Bitcoin.BitcoinAddressFormat BitcoinAddressFormat { get; set; }
        public static Account ArbiterSigningAddress { get; set; }
        public static NBitcoin.ScriptPubKeyType ScriptPubKeyType { get; set; }
        public static DateTime BTCAccountLastCheckedDate = DateTime.Now;
        public static DateTime LastRanBTCReset = DateTime.Now.AddMinutes(-5);
        public static decimal BTCMinimumAmount = 0.00001M;
        public static bool BTCSyncing = false;  

        public static DateTime? RemoteCraftLockTime = null;        
        public static DateTime? CLIWalletUnlockTime = null;
        public static DateTime? APIUnlockTime = null;
        public static DateTime? ExplorerValDataLastSend = null;

        public const int    ValidatorRequiredRBX = 5_000;
        public const decimal ADNRRequiredRBX = 5.0M;
        public const decimal ADNRTransferRequiredRBX = 1.0M;
        public const decimal ADNRDeleteRequiredRBX = 0.0M;
        public const decimal TopicRequiredRBX = 10.0M;
        public const decimal DecShopRequiredRBX = 10.0M;
        public const decimal DecShopUpdateRequiredRBX = 1.0M;
        public const decimal DecShopDeleteRequiredRBX = 1.0M; //0
        public const decimal RSRVAccountRegisterRBX = 4.0M;
        public static bool HeadlessMode = false;

        public const int ADNRLimit = 65;
        public static int BlockLock = 1079488;

        // Both startup paths select these mainnet values in ApplyNetworkHeights.
        internal const string MainnetGenesisValidator = "RBdwbhyqwJCTnoNe1n7vTXPJqi5HKc6NTH";
        internal const long MainnetV4Height = 3_074_181;
        internal const long MainnetV2ValHeight = 3_074_180;
        internal const long MainnetSpecialBlockHeight = 3_074_185;
        internal const long MainnetVbtcPrivacyDisableHeight = 7_281_000L;
        internal const long MainnetV2WithdrawalExpiryFixHeight = 7_281_000L;
        internal const long MainnetV2WithdrawalOwnerAddBackFixHeight = 7_281_000L;
        internal const long MainnetVbtcLegacyTransferBypassFixHeight = 7_281_000L;
        internal const long MainnetV2TransferMultiHeight = 7_281_000L;
        internal const long MainnetBridgeBurnBindingHeight = 7_281_000L;
        internal const long MainnetBridgeIntraBlockGuardHeight = 7_296_200L;
        internal const long MainnetWithdrawalEscrowHeight = 7_296_200L;

        public static long V3Height = 579015;
        public static long V4Height = 0;
        public static long V1ValHeight = 832000;
        public static long V2ValHeight = 999999999999;
        public static long SpecialBlockHeight = 999999999999;
        public static long TXHeightRule1 = 820457; //March 31th, 2023 at 03:44 UTC
        public static long TXHeightRule2 = 847847; //around April 7, 2023 at 18:30 UTC
        public static long TXHeightRule3 = 1079488; //around June 13th, 2023 at 19:30 UTC
        public static long TXHeightRule4 = 999999999999; //HAL-067: Nonce validation activation height
        public static long TXHeightRule5 = 5436312; //vBTC Lead signer changes
        /// <summary>
        /// vBTC withdrawal-gate consensus fixes activation height. At/after this height:
        /// (a) legacy mined withdrawal requests with RequestBlockHeight==0 (pre-upgrade rows) stop
        ///     blocking their contract after a grace window instead of blocking forever;
        /// (b) the consensus gate ignores local-only rows (TransactionHash==""), which exist on a
        ///     single API node and were a fork vector;
        /// (c) a per-requestor repeat-offense cooldown applies after an expired-incomplete request.
        /// Inert (rule never active) until set. Testnet/mainnet values assigned in Program/WardenService.
        /// </summary>
        public static long V2WithdrawalExpiryFixHeight = MainnetV2WithdrawalExpiryFixHeight;
        /// <summary>
        /// vBTC owner add-back consensus fix activation height. At/after this height the owner
        /// balance add-back (VBTCWithdrawalRequest.GetCompletedWithdrawalAmount) counts ALL
        /// completed withdrawals on the contract instead of only the owner's own: every completed
        /// withdrawal shrank the shared BTC deposit pot, but only the requestor got a burn row, so
        /// an owner-only add-back understated the owner by the sum of non-owner completed
        /// withdrawals. Permissive-only (owner balances can only rise), so historical replay is
        /// safe; the gate exists for the mixed-fleet upgrade window (the legacy TransferVBTCV2()
        /// validator site enforces the owner formula at block acceptance with no crafter-trust
        /// bypass). Inert (legacy owner-only behavior) until set. Testnet/mainnet values assigned
        /// in Program/WardenService.
        /// </summary>
        public static long V2WithdrawalOwnerAddBackFixHeight = MainnetV2WithdrawalOwnerAddBackFixHeight;
        /// <summary>
        /// Activation height for the legacy TransferVBTCV2() dispatcher's blockVerify bypass.
        /// At/after this height an owner-balance shortfall in that path is bypassed during block
        /// verification (trust the block crafter's ElectrumX check), matching VBTC_V2_TRANSFER,
        /// VBTC_V2_WITHDRAWAL_REQUEST, and the bridge-lock path. Before it, the legacy path
        /// hard-enforced the owner formula at block acceptance with ElectrumX skipped — the one
        /// site where divergent local withdrawal stores or a mixed-version fleet could reject
        /// otherwise-valid blocks. Permissive-only. Inert until set; values assigned in
        /// Program/WardenService.
        /// </summary>
        public static long VbtcLegacyTransferBypassFixHeight = MainnetVbtcLegacyTransferBypassFixHeight;
        /// <summary>
        /// vBTC V2 multi-contract transfer activation height. At/after this height a
        /// VBTC_V2_TRANSFER whose Data.Function == "TransferVBTCMultiV2()" is validated and
        /// applied as one transaction debiting N contracts (Inputs array) to a single recipient.
        /// Before it, ALL nodes (old and new) ignore Function and treat the TX by its single-shape
        /// top-level fields — a multi-shaped Data has no ContractUID, so pre-gate/old nodes
        /// deterministically reject it ("ContractUID cannot be null"). The gate must guard BOTH
        /// the validator branch and the StateData dispatch: gating only one side would let a
        /// hybrid TX (multi Function + valid single fields) validate one way and apply the other
        /// during the mixed-fleet window. Inert until set. Testnet/mainnet values assigned in
        /// Program/WardenService.
        /// </summary>
        public static long V2TransferMultiHeight = MainnetV2TransferMultiHeight;

        /// <summary>
        /// Bridge burn-binding hardening (security fix): at/after this height, bridge unlock /
        /// pool-unlock / exit-to-BTC TXs require caster votes from the committee governing the block
        /// height that also bind the burned amount + destination, the Base receipt must carry the
        /// matching burn event on the bridge contract, burn hashes are single-use, and allocations
        /// are validated against lock state. Before it, legacy (unbound) verification applies so
        /// historical blocks stay valid.
        /// </summary>
        public static long BridgeBurnBindingHeight = MainnetBridgeBurnBindingHeight;

        /// <summary>
        /// Bridge intra-block guard (security fix): at/after this height, a block may not contain two
        /// bridge transactions that redeem the same Base burn or draw on the same lock, and
        /// pool-unlock apply consumes the burn and debits each lock BEFORE crediting. Before it, the
        /// legacy behaviour applies so historical blocks stay valid.
        /// </summary>
        public static long BridgeIntraBlockGuardHeight = MainnetBridgeIntraBlockGuardHeight;

        /// <summary>
        /// NEW-26: vBTC V2 deposit-address binding. At/after this height a contract creation carrying a TokenizationV2
        /// feature must name the Taproot address of its FROST group key as its DepositAddress and carry validator
        /// attestations of the DKG (FrostDkgAttestation). Earlier contracts stay as recorded (creator-trusted; disclosed).
        /// Inert until set at rollout (mainnet and testnet), after the validators run the attesting build.
        /// </summary>
        public static long VbtcV2DkgAttestationHeight = 7_400_500L;

        /// <summary>
        /// NEW-28: legacy V1 vBTC (arbiter tokenization) is retired. At/after this height no V1 contract is created, no V1
        /// transfer or withdrawal is accepted, and nothing may touch an existing V1 contract - balances are frozen as they
        /// stand (owner decision: holders were told to withdraw beforehand). Same activation as the rest of this upgrade.
        /// </summary>
        public static long VbtcV1RetirementHeight = 7_400_500L;

        /// <summary>
        /// Withdrawal escrow (security fix): at/after this height a vBTC withdrawal REQUEST debits the
        /// requester's ledger immediately (escrow); COMPLETE only finalizes (no second burn) and an
        /// approved cancellation refunds. Before it, the legacy burn-at-completion applies. Without
        /// escrow a holder could receive the BTC, never complete, keep the vBTC and repeat after the
        /// request expired — draining a shared contract's vault.
        /// </summary>
        public static long WithdrawalEscrowHeight = MainnetWithdrawalEscrowHeight;

        /// <summary>
        /// vBTC withdrawal concurrency (S3C §0 revision). At/after this height:
        /// (a) a withdrawal request no longer locks its contract: the per-contract active-request gate, the requester
        ///     repeat cooldown and the one-request-per-contract-per-block guard stop applying. Any number of holders - and
        ///     one holder many times - may have requests open on one contract; each is escrowed at REQUEST, and
        ///     SameBlockDebitGuard keeps pending and same-block requests within the holder's balance;
        /// (b) every request must leave a relayable payout after the smallest Bitcoin fee it can pay
        ///     (VBTCService.GetWithdrawalFeeFloorError), both request shapes, per input.
        /// Off-chain, the same height switches validators from one outstanding signed transaction per contract to any
        /// number whose coins do not overlap (FrostWithdrawalSigningTracker). Must be at or after WithdrawalEscrowHeight:
        /// concurrent withdrawals are only safe when every request is escrowed. Inert until set.
        /// </summary>
        public static long VbtcWithdrawalConcurrencyHeight = 7_400_500L;

        /// <summary>
        /// vBTC V2 withdrawal-cancellation voting rules (public and S3C contracts alike; see
        /// Bitcoin.Services.VBTCCancellationVoting). For cancel and vote transactions at/after this height:
        /// (a) voters and the approval denominator are the contract's voter set that is ACTIVE at the block before the
        ///     vote (was: the full DKG snapshot, dead validators included, so a contract with over a quarter of its
        ///     validators gone could never refund escrow), read from committed blocks so replay gives the same answer;
        /// (b) a reject vote that names the Bitcoin transaction its validator signed for the withdrawal rejects the
        ///     cancellation outright: a payable transaction exists, and refunding the escrow would pay twice;
        /// (c) a cancellation is decided (approved or rejected) or lapses after VOTE_WINDOW_BLOCKS; votes on a lapsed or
        ///     decided cancellation are refused;
        /// (d) a withdrawal may be cancelled again once its previous cancellation was rejected or lapsed.
        /// Before it, the legacy rules apply unchanged. Must be above the tip when EVERY node runs a build with these
        /// rules: a cancel mined at/after it is recorded differently by an older build. Testnet value in Program.cs.
        /// </summary>
        public static long VbtcCancellationVoteRulesHeight = 7_400_500L;

        /// <summary>
        /// vBTC V2 vault transaction size. Since NEW-26 a vault's contract body carries every ceremony participant three
        /// times (snapshot, proof participant list, one signed attestation each): about 460 bytes of transaction per
        /// validator, so the 30 KB transaction cap admits a vault only up to ~60 validators (mainnet has 160+). At/after
        /// this height a VBTC_V2_CONTRACT_CREATE, and a Transfer() that resends a vault's stored code unchanged, may be up
        /// to MaxVbtcVaultTxSizeBytes; every other transaction keeps the 30 KB cap. A relaxation checked in block
        /// validation: a block carrying a larger vault transaction is refused by an older build. Testnet value in Program.cs.
        /// </summary>
        public static long VbtcVaultTxSizeHeight = 7_410_000L;
        /// <summary>Covers FrostDkgAttestation.MaxParticipants (512 participants is ~221 KB).</summary>
        public const int MaxVbtcVaultTxSizeBytes = 256 * 1024;

        // ── Fund-loss audit (Oct 2026) ─────────────────────────────────────────────────────────────────────────
        // One release, one fork point: every consensus rule from the Oct 8 2026 fund-loss audit activates at the same
        // mainnet height. Each rule keeps its own constant (so one can be moved alone if ever needed); all are set to
        // FundLossAuditHeight. Must be above the tip when every validator runs this build. Testnet values in Program.cs.
        /// <summary>
        /// Shared mainnet activation height of the fund-loss audit rules: tip 7,567,040 on 2026-10-24 00:00 UTC plus about
        /// 4.5 hours (~12.4 s/block over the 3,000 blocks before it, ~1,310 blocks), for 2026-10-23 23:30 CDT. It was
        /// 7,554,250 (set 2026-10-20; the chain passed it before the build was deployed), before that 7,517,000 (reset
        /// 2026-10-13, also passed). The same height as <see cref="BitcoinAttestationRecordHeight"/>.
        /// </summary>
        public const long FundLossAuditHeight = 7_568_350L;
        /// <summary>
        /// Testnet activation of the same rules (GlobalsNetworkHeights / WardenService). Set 2026-10-22 for the testnet
        /// reset to genesis (the move to the VFX signet): block 400, one block after the validator bonds start (399) and
        /// 100 after the bond grandfather height (<see cref="BitcoinAttestationObserveTestnetHeight"/>, 300), so the
        /// validators registered and funded before block 300 count as aged at once and vBTC works from block 400. It
        /// cannot be 1: the bonds would start at block 0, which genesis never applies, and every node would stop at block 1.
        /// It was 1,168,050 on the chain before the reset.
        /// </summary>
        public const long FundLossAuditTestnetHeight = 400L;

        /// <summary>
        /// Shared mainnet activation height of the ledger and consensus rules fixed in the issue batch of 2026-10-16 to 18
        /// (ReserveRecoverReadsEveryRowHeight through BtcNameSignerOwnsAddressHeight), which shipped in 9.0 inactive: tip
        /// 7,568,059 on 2026-10-24 04:00 UTC plus 25 hours (~12.5 s/block, ~7,200 blocks). A node that does not run a
        /// build with this height refuses no block the rules refuse, and VrfSeedHeight changes who may produce, so every
        /// validator and caster runs it before the height. Each rule keeps its own field, so one can be moved alone.
        /// </summary>
        public const long LedgerRulesBatchHeight = 7_575_250L;
        /// <summary>Testnet activation of the same rules (GlobalsNetworkHeights): tip 7,102 on 2026-10-24 03:59 UTC plus about an hour (~12.4 s/block).</summary>
        public const long LedgerRulesBatchTestnetHeight = 7_400L;

        /// <summary>
        /// Item 1 (stage 1): a ZK-authorized private transaction (VFX/vBTC unshield, private transfer) may not take more
        /// than its shielded pool holds, must carry at least one nullifier and a Merkle root, and an unshield's outer
        /// recipient and amount must equal the ones inside its (hashed) payload. Before this height no proof was ever
        /// required or attached, so a forged unshield minted VFX from nothing (used on mainnet 2026-09-08: 100,033 VFX
        /// against 4.5 ever shielded). Stage 2 (real PLONK proofs required and verified) follows under its own height.
        /// </summary>
        public static long PrivateTxSupplyRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// Item 1 (stage 1): what the supply floor adds back to a pool's recorded TotalShieldedSupply before judging a
        /// transaction. The four forged VFX unshields of 2026-09-08 (blocks 7,255,776 to 7,257,080) subtracted
        /// 2 + 2 + 29 + 100,000 VFX plus four fixed fees of 0.000003 from the VFX pool counter, which now reads about
        /// -100,029 while honest holders' notes (about 4.1 VFX) are unspent in the tree. Without this the floor would
        /// refuse every honest unshield until that much VFX was shielded again. The counter itself is left as the chain
        /// wrote it (no state write, nothing to replay or rebuild); only the judgement is corrected. Mainnet only: the
        /// testnet pool was never forged against (Program.cs clears it there).
        /// </summary>
        public static Dictionary<string, decimal> ShieldedSupplyCorrections = new(StringComparer.Ordinal)
        {
            ["VFX"] = 100_033.000012M,
        };

        /// <summary>
        /// The block of the last forged debit the correction adds back (7,257,080). A pool counter last written before it
        /// does not hold those debits - a privacy rebuild that stopped early, or a row made again from nothing - and gets
        /// no correction: added to it, the correction is supply that was never in the pool.
        /// </summary>
        public static long ShieldedSupplyCorrectionsThroughHeight = 7_257_080L;

        /// <summary>
        /// Item 2: Sale_Complete / M_Sale_Complete naming a contract with no state record is refused (every sale check sat
        /// inside "if the record exists" with no else, so the apply credited the inner payment and debited the signer
        /// against no contract: VFX from nothing, or a negative inner amount draining any address), the inner-payment
        /// positivity rule runs before the record lookup, Evolve()/Devolve() on a missing contract are refused, and the
        /// sale apply is a no-op without a record. No such transaction exists on mainnet (history scan 2026-10-08).
        /// </summary>
        public static long SaleCompleteContractRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// From this height a sale is tied to its listing. Sale_Start records its purchase key on the contract's state
        /// (SmartContractStateTrei.SaleKey); a completion must carry that key, and Sale_Cancel retires it with the keys
        /// already used, so neither the cancelled listing's key nor a completion written for it settles a later
        /// listing. A sale started below the height has no recorded key and completes or cancels as before, except
        /// that when it is cancelled at or above the height its buyer is recorded
        /// (SmartContractStateTrei.CancelledSaleBuyers) and the contract is not listed for sale to that buyer again.
        /// A node without the rule accepts every block a node with it does, but its state lacks the keys the rule
        /// records, so every node upgrades before the height. Unset (long.MaxValue) on both networks until the
        /// release that activates it.
        /// </summary>
        public static long SaleListingKeyHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long SaleListingKeyTestnetHeight = 205_615L;

        /// <summary>
        /// Item 3: a reserve Recover() must carry RecoveryAddress, RecoverySigScript and SignatureTime (every recovery
        /// check sat under "if both strings are non-empty", and a missing SignatureTime threw into an empty catch, so the
        /// vault key alone swept a reserve at once to any address named in the transaction), a malformed RESERVE
        /// transaction is refused instead of swallowed, and the apply sends the sweep to the recovery address recorded in
        /// state, not the one carried. All 5 mainnet recoveries carried a signature (history scan 2026-10-08).
        /// </summary>
        public static long ReserveRecoverRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// Item 4: vault-ness is immutable in both directions. NEW-26 freezes a stored vault's code; this adds the inverse:
        /// a contract that is not a vault cannot be given a TokenizationV2 feature by Update(), Transfer(), Evolve(),
        /// Devolve() or ChangeEvolveStateSpecific() (the DKG attestation runs on creations only, so an NFT owner could
        /// rewrite a plain NFT into a vault carrying any deposit address and FROST group key - including a victim
        /// vault's). No such rewrite exists on mainnet (history scan 2026-10-08: 30 body-changing rewrites, none adds
        /// TokenizationV2).
        /// </summary>
        public static long VaultRewriteRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// A vBTC V2 vault is never burned, and a vault's UID is never created twice (LedgerIntegrityRules.VaultNotBurned,
        /// VaultUidIsNew). Burn() deletes the contract's state record, and for a vault that record is the ledger: every
        /// holder's balance and every debit the owner ever made. The tables beside it survive (completed withdrawals,
        /// bridge locks, attested coins), and the creation proof could be sent again, so an owner could burn its vault
        /// and create it again with an empty ledger: the holders' vBTC gone, and its own balance restored to the whole
        /// deposit plus everything it had already withdrawn. Found by the Oct 12 2026 path audit. For a vault the chain
        /// watches the rule needs no height (such a vault exists only under these rules); for every other vault it
        /// starts here.
        /// </summary>
        public static long VaultBurnRuleHeight = FundLossAuditHeight;

        /// <summary>
        /// The rules found by the second path audit (14 October 2026) that refuse something older builds accepted
        /// start here: a contract call must be readable by the rules exactly as the dispatcher reads it; a reserve
        /// account's delayed moves are judged again when they fall due; a withdrawal's completion names a request
        /// that exists on its own contract; and the others listed in docs/IMPL-vBTC-Bitcoin-Attestation.md, section I.
        /// The same fork point as the rest.
        /// </summary>
        public static long PathAuditRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// The times of the block before <see cref="PathAuditRulesHeight"/> and of the block at it, as this network's chain
        /// holds them (mainnet blocks 7,568,349 and 7,568,350; testnet and devnet values in GlobalsNetworkHeights.cs), and the
        /// height they belong to. Rules that measure from the start of the path-audit rules read this node's own copy of those
        /// blocks; a node past them that does not hold one reads these instead, so it judges as every other node does
        /// (<see cref="Data.BlockchainData.PathAuditRulesBlockTime"/>).
        /// </summary>
        public static long PathAuditRulesTimesHeight = FundLossAuditHeight;
        public static long PathAuditRulesPriorBlockTime = 1_792_817_998L;
        public static long PathAuditRulesBlockTime = 1_792_818_013L;

        /// <summary>
        /// From this height a block may not carry a contract body past the size, nesting and call limits of
        /// LedgerIntegrityRules.ContractBodyAllowed; mempool admission applies them at every height. Older builds mined
        /// such bodies on testnet (blocks 140762 and 146639), so the limits judge only blocks from here on. Above the tip
        /// when every validator runs this build. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ContractBodyLimitsHeight = 7_850_000L;
        public const long ContractBodyLimitsTestnetHeight = 152_000L;

        /// <summary>
        /// From this height a block may not carry ChangeEvolveStateSpecific() on a contract that is not in the state, as
        /// Evolve() and Devolve() may not from SaleCompleteContractRulesHeight; mempool admission refuses it at every
        /// height. With no stored contract there was no owner to check, so anyone's change in the block that mints a
        /// contract overwrote it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long EvolveSpecificNeedsContractHeight = 7_850_000L;
        public const long EvolveSpecificNeedsContractTestnetHeight = 152_000L;

        /// <summary>
        /// From this height a block may not carry a transaction whose Data holds a JSON comment; mempool admission refuses
        /// it at every height. The rules that read Data see a comment as no call, while the code that runs the call skips
        /// it. Set to the tip at release. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long JsonCommentDataRuleHeight = long.MaxValue;
        public const long JsonCommentDataRuleTestnetHeight = 205_615L;

        /// <summary>
        /// From this height a withdrawal or bridge-exit part is not fixed on coins while its Bitcoin destination is an
        /// address of the vault that pays it, checked each time it would be fixed (a re-key can give the vault that address
        /// after the request was mined). It waits instead, and is cancelled or expires and is refunded. Set to the tip at
        /// release. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long WithdrawalDestinationRecheckHeight = long.MaxValue;
        public const long WithdrawalDestinationRecheckTestnetHeight = 205_615L;

        /// <summary>
        /// From this height a Bitcoin output that pays a script of a withdrawal's or bridge-exit part's own vault (any key
        /// the vault has had) is never taken for that row's payment: not when a transaction the chain had not fixed for it
        /// confirms, and not when it claims a payment kept for a later request. Such an output leaves the Bitcoin in the
        /// vault, so it pays nobody: a release, or a sweep, to the vault's current key settled a withdrawal asked for to
        /// that address before the re-key gave it to the vault. Below it they are matched by script as before. Unset
        /// (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long WithdrawalOwnScriptAttributionHeight = long.MaxValue;
        public const long WithdrawalOwnScriptAttributionTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a voided part of a bridge exit gives its locks back for use, as an expired exit does, instead
        /// of blacklisting them: a void is proven on Bitcoin (every pinned transaction's coins spent elsewhere or never
        /// to exist), so the exit was not paid and the locks' value is intact, and a blacklisted lock left its owner, and
        /// any minter whose backing it was, with nothing to redeem against. The vault is kept out of exit plans for a day
        /// instead (FrostContractBlacklist). Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeVoidKeepsLocksHeight = 7_850_000L;
        public const long BridgeVoidKeepsLocksTestnetHeight = 152_000L;

        /// <summary>
        /// From this height a failed bridge exit on an older vault (VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL) gives back what it
        /// reserved on its locks and leaves them in use, instead of blacklisting them: a blacklisted lock still backed
        /// vBTC.b on Base, which then had nothing to redeem against. The caster that failed it keeps the vault out of its
        /// own exit plans for a while (FrostContractBlacklist). At this exact block the locks earlier failures blacklisted
        /// are given back once. Set to the tip at release. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeFailKeepsLocksHeight = long.MaxValue;
        public const long BridgeFailKeepsLocksTestnetHeight = 205_615L;

        /// <summary>
        /// From this height a holder's balance on a watched vault is nothing or at least BtcVaultLedger.MinPositionBtc:
        /// a debit moves at least that much or the whole balance and leaves nothing or at least that much, and an owner's
        /// transfer moves at least that much. One-satoshi positions filled the vault's holder limit for the price of
        /// fees. Set to the tip at release. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultMinimumPositionHeight = long.MaxValue;
        public const long VaultMinimumPositionTestnetHeight = 205_615L;

        /// <summary>
        /// From this height the smallest position of a watched vault (BtcVaultLedger.MinPositionBtc) also holds for what is
        /// left after a block: a bridge allocation (an unlock back to VFX or an exit to Bitcoin) draws a lock on a watched
        /// vault whole or leaves it at least that much, and a pool unlock's credit to a holder counts in what the block's
        /// other transactions leave that holder, so it ends the block with nothing or at least that much in either order.
        /// A tightening rule: a node without it accepts every block a node with it does. Unset (long.MaxValue) on mainnet
        /// and testnet until the release that activates it; the devnet's value is in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultRemainderMinimumHeight = long.MaxValue;
        public const long VaultRemainderMinimumTestnetHeight = 420_700L;

        /// <summary>
        /// The testnet height from which the input, contract-run, bridge-lock-minimum and VRF-mix rules apply together:
        /// RawDataVerbatim, ContractBodyKeySpelling, ContractRunLimits, BridgeLockMinimum, VrfMix, CanonicalInput and
        /// StrictDataReader. Set 25 Nov 2026 at testnet tip 229,833, about three hours ahead at the 12 s block time.
        /// </summary>
        public const long ReleaseRulesTestnetHeight = 230_750L;

        /// <summary>
        /// From this height (the next block's, as the API sees the tip) the raw-transaction routes keep a Data sent as a
        /// JSON object or array exactly as it appears in the request body: the same text is hashed and stored, with no
        /// re-serialization. Below it the node writes such a Data back in its own form (numbers through double, whitespace
        /// removed, escapes decoded, date-like strings in the node's time zone), which clients that check the node's hash
        /// mirror today. Not a block rule: the stored Data is what was hashed either way. Unset (long.MaxValue) on mainnet until
        /// the release that activates it; testnet from ReleaseRulesTestnetHeight. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RawDataVerbatimHeight = long.MaxValue;
        public const long RawDataVerbatimTestnetHeight = ReleaseRulesTestnetHeight;

        /// <summary>
        /// From this height a block's contract bodies are found as the code that runs them reads Data: a body under the
        /// key written as <c>"\u0044ata"</c>, <c>'Data'</c>, a bare <c>Data</c> or in another letter case is judged by
        /// the contract-body rules, where below it the rules looked only for the exact text <c>"Data"</c> and passed such a
        /// body unread while the node still ran it. Mempool admission finds them so at every height. A tightening rule: a
        /// node without it accepts every block a node with it does. Unset (long.MaxValue) on mainnet until the
        /// release that activates it; testnet from ReleaseRulesTestnetHeight. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ContractBodyKeySpellingHeight = long.MaxValue;
        public const long ContractBodyKeySpellingTestnetHeight = ReleaseRulesTestnetHeight;

        /// <summary>
        /// From this height a block's contract code runs within ContractRunLimits.Contract (steps, the length of any one
        /// string, the text it works through), and a block carrying a body whose run a limit stops is refused. Below it a
        /// block's code runs as before the limits. Admission and every reader outside a block use the limits at every
        /// height. A tightening rule: no mined body on mainnet comes near the limits. Unset (long.MaxValue) on mainnet until
        /// the release that activates it; testnet from ReleaseRulesTestnetHeight. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ContractRunLimitsHeight = long.MaxValue;
        public const long ContractRunLimitsTestnetHeight = ReleaseRulesTestnetHeight;

        /// <summary>
        /// From this height a block carrying a contract body is refused when reading the bodies of one transaction would
        /// cost more than the limits of LedgerIntegrityRules.ContractBodyAllowed allow in all: the syntax depth and compile
        /// work of each body (a body with a syntax error included), the work each call makes the evaluator lay out, the
        /// clock calls, a call to validateSig(), and the runs, compile work, steps and text of every read of the
        /// transaction's bodies together (ContractReadBudget). Below it a block's bodies are judged as before. Admission
        /// applies the limits at every height. A tightening rule: a node without it accepts every block a node with it
        /// does. Unset (long.MaxValue) on mainnet and testnet until the release that activates it; the devnet's value is in
        /// GlobalsNetworkHeights.
        /// </summary>
        public static long ContractReadLimitsHeight = long.MaxValue;
        public const long ContractReadLimitsTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a block carrying a vBTC V2 bridge lock below VBTCService.MinBridgeLockSats (the smallest
        /// withdrawal) is refused. Admission refuses one at every height. A tightening rule. Unset (long.MaxValue) on mainnet until
        /// the release that activates it; testnet from ReleaseRulesTestnetHeight. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeLockMinimumHeight = long.MaxValue;
        public const long BridgeLockMinimumTestnetHeight = ReleaseRulesTestnetHeight;

        /// <summary>
        /// From this height a contract's vBTC ledger is kept as one entry per (contract, holder) in a collection of its own,
        /// not as a list of rows inside the contract's state document: every ledger in state moves there at the start of the
        /// block at this height (Bitcoin.Attestation.VaultLedgerStore.MoveAll). A balance is then one read, a write touches
        /// only the entries it changes, and no ledger can outgrow what one document holds. The holder limit counts entries
        /// that hold a balance (or are claimed by an open withdrawal or lock). Unset (long.MaxValue) on mainnet and testnet
        /// until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultLedgerHeight = long.MaxValue;
        public const long VaultLedgerTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a vBTC V2 bridge pool unlock credits its VfxCreditAddress, a VFX address, and a block refuses one
        /// whose VfxCreditAddress is missing, is not a VFX address, or is not the address its VfxDestinationAddress (the
        /// destination burned on Base, an address or a registered name) names. Below it the unlock credits
        /// VfxDestinationAddress as written, and a name was credited as a ledger key nobody can spend from. A
        /// consensus change to apply: every validator runs it from the same height. Unset (long.MaxValue) on mainnet and
        /// testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long PoolUnlockCreditsAddressHeight = long.MaxValue;
        public const long PoolUnlockCreditsAddressTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a block refuses a bridge exit or pool unlock that draws on a lock of a vault whose Bitcoin key
        /// had fewer holders that count than it needs to sign at the last look (BtcVaultKeys.CannotSignRefusal): an exit
        /// part on it could not be paid, and vBTC unlocked on it could be neither withdrawn nor bridged again. Bridge locks
        /// and withdrawals on such a vault were already refused. A tightening rule. Unset (long.MaxValue) on mainnet and
        /// testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeAllocationsSignableHeight = long.MaxValue;
        public const long BridgeAllocationsSignableTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a block refuses a vBTC V2 bridge lock whose EvmDestination is not "0x" and 40 hex digits, or is
        /// the zero address: Base mints to neither, and the lock debited vBTC that could never be minted. Admission refuses
        /// one at every height. A tightening rule. Unset (long.MaxValue) on mainnet and testnet until the release that
        /// activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeLockEvmAddressHeight = long.MaxValue;
        public const long BridgeLockEvmAddressTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a vBTC V2 bridge lock is at least VBTCService.MinBridgeLockPartSats, the smallest part a vault
        /// pays in an exit to Bitcoin, so a fresh lock can pay an exit part by itself. Smaller locks, made one by one at a
        /// VFX fee, were spread across vaults where no exit could use them together, and the cost of combining them fell
        /// on whoever redeemed against them. Admission refuses a smaller one from the same height (the block it would
        /// enter). A tightening rule. Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeLockPartMinimumHeight = long.MaxValue;
        public const long BridgeLockPartMinimumTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a bridge exit to Bitcoin carries its Allocations as a JSON array of at least one allocation, and
        /// apply reads a bridge exit's or pool unlock's Allocations only as an array. Within a block each allocation's lock is
        /// claimed once under its trimmed, lower-cased id (the lock look-up ignores case), whatever the exit's outer LockId says.
        /// An exit whose parts cannot all be drawn at apply draws nothing and records nothing. Admission refuses a non-array
        /// Allocations at every height. A tightening rule: an un-upgraded node accepts every block an upgraded one does.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeAllocationsArrayHeight = long.MaxValue;
        public const long BridgeAllocationsArrayTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a pinned bridge exit part whose Bitcoin fee the rule can raise no further (the next doubling
        /// leaves too little to pay, passes the highest fee rate, or the part has its most transactions) and whose newest
        /// transaction has been unconfirmed for BtcAttestRules.StuckPinBlocks no longer keeps its coins to itself: a
        /// withdrawal that pays a higher fee rate may be fixed on them, as on a stuck withdrawal's. Whichever confirms is
        /// paid; a voided part's exit is failed and its locks restored only once the voiding spend is buried
        /// (BtcAttestRules.ExitReopenBurialBlocks), so its signed transaction cannot also confirm after a reorganisation.
        /// Below it an exit part is never taken and a voided part with no other part paying fails its exit at once. A
        /// consensus change to apply: every validator runs it from the same height. Unset (long.MaxValue) on mainnet and
        /// testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitPartTakeoverHeight = long.MaxValue;
        public const long ExitPartTakeoverTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a Base burn for a Bitcoin exit that VFX cannot pay (below BtcWithdrawals.MinExitPartSats) is
        /// refunded instead of left unpaid: the caster committee agrees on it and sends a VBTC_V2_BRIDGE_BURN_REFUND, whose
        /// apply records a VBTCBridgeRefundState and consumes the burn, and the validators sign that record for the vBTCb
        /// contract's refundBurn. Below it the type is not accepted. A consensus change to apply: an un-upgraded node refuses
        /// the block that carries one. Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeBurnRefundHeight = long.MaxValue;
        public const long BridgeBurnRefundTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a refund (BridgeBurnRefundHeight) is also accepted for two more burns VFX cannot pay: a Bitcoin
        /// exit burn whose destination is not a Bitcoin address on this network (the refund carries the destination, and
        /// the casters' votes bind it), and an exit to VFX below the smallest position a holder keeps on a watched vault
        /// (BtcVaultLedger.MinPositionBtc), which no pool unlock may pay to a destination without a position. Below it
        /// those refunds are refused as before. A loosening rule: an un-upgraded node refuses a block that carries one.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it; the devnet's value is in
        /// GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeUnpayableBurnRefundHeight = long.MaxValue;
        public const long BridgeUnpayableBurnRefundTestnetHeight = 420_700L;

        /// <summary>
        /// From this height the least payout a holder names on Base (burnForBTCExitWithMinPayout's BTCExitMinPayout) is part
        /// of the exit: the exit transaction carries it (MinPayoutSats), the exit votes are bound to it, it is checked against
        /// the burn at admission and recorded with the exit; each part of the exit is first pinned only on a transaction that
        /// pays it at least its share (rounded up), and its fee is not raised past that share. An exit with a minimum that is
        /// failed by rule may be refunded (VBTC_V2_BRIDGE_BURN_REFUND) instead of made again. Below it the minimum is ignored.
        /// A consensus change to apply: an un-upgraded node judges the exit's votes on the message without the minimum and
        /// refuses the block. Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in
        /// GlobalsNetworkHeights.
        /// </summary>
        public static long ExitMinPayoutHeight = long.MaxValue;
        public const long ExitMinPayoutTestnetHeight = 261_100L;

        /// <summary>
        /// From this height an exit records the Base address that burned (BaseBurner, bound by the exit votes and checked
        /// against the burn at admission), and a part of an exit whose other part is paid, pinned or refunded, voided and
        /// still waiting BtcAttestRules.ExitPartRefundBlocks Bitcoin blocks after the voiding spend is buried (its vault cannot
        /// pay it), is closed void by rule: its locks are given back once and the chain records a refund of exactly that
        /// part's satoshis to the burner (VBTCBridgeRefundState "{burn}#{vault}"), which the validators sign for refundBurn.
        /// The exit completes once every part is paid, closed as never payable, or refunded. An exit recorded without a burner
        /// keeps waiting as before. A consensus change to apply: an un-upgraded node judges the exit votes without the burner
        /// and refuses the block. Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet
        /// value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitPartRefundHeight = long.MaxValue;
        public const long ExitPartRefundTestnetHeight = 261_100L;

        /// <summary>
        /// From this height (with <see cref="ExitPartRefundHeight"/>, whose recorded burner it needs) two more parts of an exit
        /// that is paying (another part paid, pinned or refunded) are refunded to the exit's burner, as a part refunded by rule
        /// is (VBTCBridgeRefundState "{burn}#{vault}", EXIT_PART_UNPAID): a part closed void as never payable (its destination
        /// is an address of its own vault), when it is closed; and a part never pinned that is still waiting past the exit's
        /// window, after one more try on its vault's free coins. An exit with a part refunded by rule is never failed by
        /// rule. Below it such parts give their locks back unrefunded, or wait for good. A consensus change to apply. Unset
        /// (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitPartUnpaidRefundHeight = long.MaxValue;
        public const long ExitPartUnpaidRefundTestnetHeight = 307_500L;

        /// <summary>
        /// A bridge exit applied at or after this height is named to its vaults' signers by its whole burn id
        /// ("btcexit_{burn id}_{vault}"); an earlier one keeps the burn's first 16 characters, which two burns can share
        /// (BtcWithdrawals.ExitSigningReference). No block or transaction changes meaning, but a signer gives a share only
        /// for the exact reference, so an exit from this height is signed only by key holders that run this rule: set it
        /// once enough of them do. Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeExitFullReferenceHeight = long.MaxValue;
        public const long BridgeExitFullReferenceTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a vault's Bitcoin payment the chain keeps as made for nothing open can be booked against the
        /// withdrawal request it was made for (VBTC_V2_PAYMENT_BOOKED): after a rewind removed the request, its requester is
        /// debited, never below zero. Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long OrphanedPaymentBookingHeight = long.MaxValue;
        public const long OrphanedPaymentBookingTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a block's payment booking carries one attestation for each address, and every attestation from a
        /// holder of the paying key is valid: the first that is not refuses the booking before the rest are checked
        /// (BtcPaymentBookingAttest.Refusal). Admission applies the rule at every height. Unset (long.MaxValue) on mainnet
        /// and testnet until the release that activates it.
        /// </summary>
        public static long StrictBookingAttestationsHeight = long.MaxValue;
        public const long StrictBookingAttestationsTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a payment booking of a withdrawal request (versions 1 and 2) spells the id of its payment exactly as
        /// the chain does, as one of a bridge exit (version 3) always does (BtcPaymentBooking.PaymentRefusal), and a fee raise it
        /// carries names the withdrawal by the hash of its request and the UID of its vault, in capitals or not
        /// (BtcPaymentBooking.SignedRaiseRefusal). A mempool and a proposal apply the rule at every height; below this one a block is
        /// judged as before. From it, no more than BtcWithdrawals.MostSignedFor withdrawals are written down on one payment. On mainnet
        /// it starts no later than bookings do (OrphanedPaymentBookingHeight); on testnet, which took bookings before this rule, set it no
        /// later than SignedPaymentSettlesHeight, from which a booking can carry a raise.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long PaymentNamedExactlyHeight = long.MaxValue;
        public const long PaymentNamedExactlyTestnetHeight = long.MaxValue;

        /// <summary>
        /// From this height a block carries at most Services.BlockWithdrawalCap.MaxBookingsPerBlock payment bookings, and a block built
        /// here takes one of every vault's in turn. On mainnet it starts no later than bookings do (OrphanedPaymentBookingHeight).
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long PaymentBookingsPerBlockHeight = long.MaxValue;
        public const long PaymentBookingsPerBlockTestnetHeight = long.MaxValue;

        /// <summary>
        /// From this height a token icon (TokenFeature.TokenImageBase) in any contract body a transaction carries is empty or
        /// a PNG or JPEG image of at most Utilities.TokenIconFormat.MaxBytes bytes, checked by its signature and structure
        /// (TokenIconFormat). Wallets draw the icon of every token their addresses hold. A tightening rule: a node without it
        /// accepts every block a node with it does. Unset (long.MaxValue) on mainnet and testnet until the release that
        /// activates it; the devnet's value is in GlobalsNetworkHeights.
        /// </summary>
        public static long TokenIconFormatHeight = long.MaxValue;
        public const long TokenIconFormatTestnetHeight = 420_700L;

        /// <summary>
        /// From this height the last reads that took more than one spelling of a value take one: a transaction's signature has
        /// the low form of s, a signer's key whose first two or more bytes are zero is read as its 64 bytes, the block's bridge
        /// guard reads a transaction's Data with every string kept as written (no dates in the node's time zone), a vBTC
        /// amount or fee rate in Data is a JSON number (a whole one for sats and fee rates), and a payment booking's request
        /// and a re-key's ceremony proof are each the one text of what they read as. Unset (long.MaxValue) on mainnet and
        /// testnet until the release that activates it.
        /// </summary>
        public static long CanonicalReadsHeight = long.MaxValue;
        public const long CanonicalReadsTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a signature is accepted only in its one spelling (Services.SignatureSpelling): no extra leading
        /// "1"s in its key, no whitespace or stray bits in its Base64, no longer DER lengths or padded integers. Unset
        /// (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CanonicalSignatureHeight = long.MaxValue;
        public const long CanonicalSignatureTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a Bitcoin transaction the chain fixes in place of others on the same coins (a release, a fee
        /// raise, a withdrawal or sweep taking a stopped withdrawal's coins) must pay a higher fee rate than each of them by
        /// their real signed sizes, as Bitcoin nodes judge a replacement (BtcCanonicalWithdrawal.Outbids). Unset
        /// (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ReplacementRealSizeHeight = long.MaxValue;
        public const long ReplacementRealSizeTestnetHeight = 307_500L;

        /// <summary>
        /// From this height, where the membership chain judges a block's height (MembershipChain), a block taken by download behind
        /// the tip needs its committee certificate, as the next block on a synced node does (BlockValidatorService.DownloadNeedsCertificate).
        /// The committee there is read from the blocks below the block, the same on every node, so a node catching up no longer takes
        /// a block no committee signed from the peer it syncs from.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long DownloadCertificateHeight = long.MaxValue;
        public const long DownloadCertificateTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a later rung of an election keeps the members of the rung before it and replaces only those its electors
        /// found unreachable (VreeElection.Composition): the record names them (Replaced), and every elector that signs it has found
        /// each one down by its own probe. A rung no longer draws a fresh window of the ranking, so an elector who withholds its
        /// signature can delay an election but not choose who sits.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VreeRungReplaceHeight = long.MaxValue;
        public const long VreeRungReplaceTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a block certificate is judged by at most one entry for each committee member, and only until enough
        /// have verified (ConsensusCertificateVerifier.CountAttestations), in block validation and in fork choice: a certificate
        /// padded with entries for a member cost one signature check each.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CertificateCheckBoundHeight = long.MaxValue;
        public const long CertificateCheckBoundTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a vault's retired keys are looked at with its current one while they still hold coins: a retired
        /// key too few of whose holders count to sign is marked stranded (BtcVaultKeys.CheckHealth), its coins stop backing the
        /// vault's vBTC (BtcAttestBalance.DepositBtc), and the vault takes no new bridge lock (BtcVaultKeys.StrandedLockRefusal).
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RetiredKeyHealthHeight = long.MaxValue;
        public const long RetiredKeyHealthTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a block may not carry a transaction whose Data starts or ends with whitespace (admission refuses one
        /// at any height): the block store trimmed text before the store kept it as given, so such a block failed its hash on every
        /// node that took it from a peer's store.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long DataEdgeWhitespaceHeight = long.MaxValue;
        public const long DataEdgeWhitespaceTestnetHeight = 307_500L;

        /// <summary>
        /// From this height the remaining rules and state steps that read a transaction's Data through JObject keep date-shaped
        /// text as the text it is (ConsensusData.ParseObjectNoDates): JObject.Parse read an ISO 8601 date with an offset in the
        /// node's own time zone, so nodes in different time zones could judge one block differently.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long DataDatesAsTextHeight = long.MaxValue;
        public const long DataDatesAsTextTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a watched vault that holds less Bitcoin than its holders are owed shares the difference among
        /// its payments from the first one: a withdrawal or bridge-exit part fixed or settled at or after it leaves its
        /// share of the shortfall in the vault whatever caused the shortfall (BtcWithdrawals.ShortfallShare). Below it the
        /// share starts only once the vault has paid a sweep's Bitcoin fee, and until then such a vault pays in full in
        /// the order its holders withdraw. From it, too, what a settled payment left of its share is recorded as owed to
        /// who asked for the payment, behind every holder's claim: once the vault holds more than it owes, and the
        /// payment's Bitcoin transaction is buried (BtcAttestRules.ShareReturnBlocks), it is paid back oldest first, to a
        /// withdrawal's requester as vBTC, to a bridge exit's burner as a refund on Base under "{burn}#{vault}#share"
        /// with the same amount given back on the part's locks (BtcWithdrawals.PayBackShares). Below it the share is the
        /// owner's for good. A bridge exit names its burner only from ExitPartRefundHeight, so this height is never
        /// before that one (GlobalsNetworkHeights). A consensus change to apply: the amount of the transaction the chain
        /// fixes for a payment changes, and so do balances and bridge refunds. Unset (long.MaxValue) on mainnet and
        /// testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultShortfallSharedFromStartHeight = long.MaxValue;
        public const long VaultShortfallSharedFromStartTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a vault that can lock for the bridge is as strong as the bridge's own rule. Its key signs with
        /// the re-key count (67% of its holders, never all) and a re-key of it takes the same 90% of the eligible validators
        /// a creation does. A public key below that count falls due for replacement, and a bridge lock is refused on a vault
        /// whose key is below it or due (FrostDkgAttestation.KeyFloorActive, BtcVaultKeys.BridgeLockKeyRefusal). Unset
        /// (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeVaultKeyFloorHeight = long.MaxValue;
        public const long BridgeVaultKeyFloorTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a re-key is refused unless the ceremony time in its new key's UID can be read as a number and
        /// is not later than the re-key transaction's own time plus the clock skew every transaction is allowed
        /// (BtcVaultKeys.CeremonyTimeRefusal). Before it, a time too large to read is not judged at all and a time may lie
        /// any distance ahead. Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RekeyCeremonyTimeHeight = long.MaxValue;
        public const long RekeyCeremonyTimeTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a public vault's key, made new or by re-key, takes at least 90% of the eligible validators and
        /// signs at exactly 55% of its holders, both counted in integers (FrostDkgAttestation.PairActive). Before it a
        /// re-key signs at 67%, which a group under a third of the holders can freeze by withholding, and the key has no
        /// other path to its coins. Keys made before the height keep their count until they are replaced. Unset
        /// (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultKeyPairHeight = long.MaxValue;
        public const long VaultKeyPairTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a rewind's headers must leave the stored chain at the height it rewinds to: its first header is not the
        /// stored one there (BtcChainRules.BranchRefusal, as a report's header replacement already required). A rewind of the stored
        /// headers plus the next real one carried more work and passed, undoing applied deposits and settlements with no reorg.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RewindMustDivergeHeight = long.MaxValue;
        public const long RewindMustDivergeTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a voided exit part's burial wait starts at the block of the report part that voided it: while a report
        /// split in several parts is applied, the pending block (BtcWithdrawals.VoidExitPart). The events-through height read before
        /// moves only with the last part, so the wait could start up to a whole wait early and the part be paid twice after a reorg.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitReopenFromVoidingBlockHeight = long.MaxValue;
        public const long ExitReopenFromVoidingBlockTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a reported transaction must pass Bitcoin's own transaction rules (BtcTxRules: each output and the outputs
        /// together at most 21 million BTC, no coin spent twice), and a report may not take a vault's held total past 21 million BTC. A
        /// report proves a transaction is in a buried block, not that the block is valid: an invalid one could credit any amount.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BtcTxMoneyRangeHeight = long.MaxValue;
        public const long BtcTxMoneyRangeTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a report's or a rewind's headers must also meet the two Bitcoin header rules that are not about earlier
        /// headers (BtcChainRules.LimitsRefusal): version 4 or more, and timed at most two hours after the report transaction's own
        /// time. Without them, signers with some hashpower could time headers ahead before a retarget and make a branch cheaper.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BtcHeaderLimitsHeight = long.MaxValue;
        public const long BtcHeaderLimitsTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a coin a report makes again after a rewind orphaned it is taken as of the report's block when a spend
        /// too large to carry spends it there (BtcReportVerifier.DeriveFreezes). Its stored row kept the height of the dropped branch,
        /// so the freeze was skipped and Bitcoin the vault no longer had kept counting as backing until a backfill.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long FreezeRecreatedCoinHeight = long.MaxValue;
        public const long FreezeRecreatedCoinTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a withdrawal or exit part settled by an earlier transaction of its own that did not hold its coin
        /// (BtcWithdrawals.ShownWithoutAHolder) is first pinned to that transaction's coins, as a settlement through them is
        /// (HoldItsPaymentsCoins). A rewind dropping that transaction too then opens it again; before, it stayed settled and paid.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ShownPaymentHoldsItsCoinsHeight = long.MaxValue;
        public const long ShownPaymentHoldsItsCoinsTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a re-key's participants are judged as the block before left the bonds (ValidatorBond.CeremonyEligibleBefore),
        /// so a participant's exit earlier in the same block no longer makes apply skip a re-key block validation accepted, and a producer
        /// with one colluding participant can no longer keep a failing key from being replaced.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RekeyEligibleBeforeBlockHeight = long.MaxValue;
        public const long RekeyEligibleBeforeBlockTestnetHeight = 307_500L;

        /// <summary>
        /// From this height an epoch's Bitcoin report signer set holds at most BtcAttestRules.MaxSignerSet validators; when more are
        /// eligible the seats are drawn by the chain's VRF mix (BtcAttestApply.DrawSeats). Above about 1,200 signers a full report part
        /// and the signatures it needs no longer fit one transaction, and Bitcoin attestation stopped for good.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SignerSetCapHeight = long.MaxValue;
        public const long SignerSetCapTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a Bitcoin report signer endorses, in its heartbeat, the report it signed last, and members that neither
        /// signed a mined report nor endorsed a mined or majority-endorsed one sit out later epochs until they do, at most a third of the
        /// eligible (BtcSignerAttendance). Seats kept by heartbeats alone could withhold, unseen, and a third of them stalled attestation.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SignerEndorsementHeight = long.MaxValue;
        public const long SignerEndorsementTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a credited Bitcoin coin counts toward what its vault's owner can spend only once buried as deep as its
        /// block's credits ask (BtcDepositMaturity): the usual depth up to 10 BTC a block, then 12, 36 and 144 blocks, a coinbase 100.
        /// A deposit of any size was spendable after the usual depth, so a large one made a Bitcoin double spend worth more than it cost.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long DepositMaturityHeight = long.MaxValue;
        public const long DepositMaturityTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a vault records, besides its current key, a key made for one of its replaced keys on another branch
        /// (a re-key mined only on a branch the network left): coins paid to it are the vault's again and are swept to the current key.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SiblingKeyHeight = long.MaxValue;
        public const long SiblingKeyTestnetHeight = 307_500L;

        /// <summary>
        /// From this height the time of the block in which a vault key falls due is kept on its row, and a re-key's
        /// ceremony time is held to it on every node; a key that fell due before it has no time kept and is not held to one.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RekeyDueTimeHeight = long.MaxValue;
        public const long RekeyDueTimeTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a vault key that fell due before Globals.RekeyDueTimeHeight, and so has no due time kept, gets the time
        /// of the block at this height as its due time, in a health check run on that block: its re-key's ceremony was held to no
        /// lower bound on any node. Set at or after RekeyDueTimeHeight.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RekeyDueTimeBackfillHeight = long.MaxValue;
        public const long RekeyDueTimeBackfillTestnetHeight = 307_500L;

        /// <summary>
        /// From this height, with the vault key pair live (Globals.VaultKeyPairHeight), a public vault's key that signs with more
        /// than the pair's count of its holders (a key re-keyed at 67%, or a creator's higher threshold) is due for a new key:
        /// fewer than a third of its holders could hold its coins, and the pair reached only keys made after it.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long KeyAbovePairHeight = long.MaxValue;
        public const long KeyAbovePairTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a withdrawal request's UniqueId has no whitespace at either end. The store trims a row's text when it
        /// keeps it, and the reuse check looked the UniqueId up as given: a padded one passed it and was filed under the unpadded key,
        /// so one requester could gather many rows under one key and make every later request under it read them all.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long WithdrawalUniqueIdUnpaddedHeight = long.MaxValue;
        public const long WithdrawalUniqueIdUnpaddedTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a bridge exit to Bitcoin names the Base address that burned (BaseBurner). A part that can never be paid
        /// (its destination is its own vault's) or that its vault cannot pay is refunded to that address; an exit without it
        /// completed on its other parts and that part's share went to nobody.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitBurnerRequiredHeight = long.MaxValue;
        public const long ExitBurnerRequiredTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a sale completion's payments are picked from its Data as the apply reads it
        /// (ConsensusData.ParseObjectNoDates): read with date parsing on, a payment whose Data looked like a date was rewritten
        /// in the node's time zone and could gain or lose the 1/2 or 2/2 tag, so nodes in different zones judged the sale differently.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SalePaymentsReadAsAppliedHeight = long.MaxValue;
        public const long SalePaymentsReadAsAppliedTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a bridge transaction whose Allocations is an array that cannot be read as allocations is refused in a block,
        /// as builds before Globals.BridgeAllocationsArrayHeight refused it, and an exit failed by rule, voided or given its share back
        /// gives back only what it drew from its locks (DrawnAllocationsJson), not what it asked for.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeAllocationsDrawnHeight = long.MaxValue;
        public const long BridgeAllocationsDrawnTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a bridge exit part's share given back to its burner and its locks (BtcWithdrawals.PayBackShares) is
        /// recorded on the part, lock by lock, and every later step that pays, refunds or gives back the part (fixed again,
        /// refunded by rule, voided, failed) takes it off: after a Bitcoin reorganisation deeper than the share's wait the part
        /// owes what is left, not its whole amount. Set at or after BridgeAllocationsDrawnHeight.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitShareGivenBackHeight = long.MaxValue;
        public const long ExitShareGivenBackTestnetHeight = 307_500L;

        /// <summary>
        /// From this height a reserve's Recover() reads each pending NFT_TX row's call as the dispatchers read it. Below it
        /// a row whose Data was not an array of objects made the recovery throw part-way, so every later row, the balance
        /// sweep, the contract re-own and the vBTC sweep never ran, and the reserve stayed under its vault key. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long ReserveRecoverReadsEveryRowHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a vBTC V2 transfer sent as a contract call (Function "TransferVBTCV2()" or
        /// "TransferVBTCMultiV2()" under another transaction type) is held to the rules the typed VBTC_V2_TRANSFER
        /// already meets: its Data names each key once, in one spelling. The apply reads the last of a repeated key while
        /// other readers may take the first. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long VbtcEnvelopeRulesHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a reserve's transaction other than a TX (or its Register()) carries no Amount: the apply burned
        /// it at once and CallBack()/Recover() return only TX amounts (LedgerIntegrityRules.ReserveMovesVfxOnlyByTransfer).
        /// Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long ReserveNonTransferAmountHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a transaction's fee is below 1 VFX, so amount digits cannot move into it under the same hash
        /// (LedgerIntegrityRules.FeeBelowOneVfx). Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long FeeBelowOneVfxHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a block moves (Transfer() or Burn()) a contract at most once: each move was judged against the
        /// owner before the block, so a second one undid a confirmed transfer (LedgerIntegrityRules.RegisterNftStepInBlock).
        /// Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long OneMovePerContractHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a block producer's VRF is seeded from its epoch's anchor block, not the parent's hash, which the
        /// previous producer could grind (VrfSeed). Height h is in epoch (h - VrfSeedHeight) / VrfEpochBlocks; the epoch's
        /// anchor is VrfAnchorLagBlocks below its first height, deeper than any reorg by the time the epoch starts, and only a
        /// validator registered before its epoch's anchor produces in it. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long VrfSeedHeight = LedgerRulesBatchHeight;

        /// <summary>The length of a VRF seed epoch, in blocks (about a day at 10 s blocks).</summary>
        public const long VrfEpochBlocks = 8_640;

        /// <summary>How far below an epoch's first height its anchor block lies: above ForkChoiceUtility.MAX_REORG_DEPTH.</summary>
        public const long VrfAnchorLagBlocks = 100;

        /// <summary>
        /// From this height every block carries its producer's VRF proof (BlockVrf) over its height's seed, and a running mix
        /// of those outputs, both in the block's hash. An epoch whose anchor is at or above it is seeded from the anchor's
        /// mix, not the anchor's hash: the hash's producer could try block after block until the next epoch's draw, the
        /// emergency committee election and the Base signer order favoured it, where a VRF output is the one its key gives
        /// for the seed, so a producer can only publish its block or withhold it. Unset (long.MaxValue) on mainnet
        /// until the release that activates it; testnet from ReleaseRulesTestnetHeight. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VrfMixHeight = long.MaxValue;
        public const long VrfMixTestnetHeight = ReleaseRulesTestnetHeight;

        /// <summary>
        /// From this height the recent-transaction-hash replay guard holds every block within the transaction time window
        /// of the newest block, by block timestamp, and never fewer than 400 blocks (TxHashGuard). Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long TxHashGuardByTimeHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height owner fields carried in a transaction's Data are bound to the signed transaction: a
        /// DecShopCreate()'s owner is its sender, and a TokenContractOwnerChange()'s new owner is its recipient
        /// (TransactionValidatorService.DecShopOwnerRefusal, TokenOwnerChangeRefusal). Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long DataOwnerBoundHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a token transfer writes the recipient's record first and debits the sender only once that write
        /// succeeded (StateData.TokenTransferRecipientFirst). Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long TokenTransferRecipientFirstHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height an AdnrCreate() name is lowercase letters, digits and '-', 1 to ADNRLimit characters, with no
        /// suffix (LedgerIntegrityRules.AdnrNameError): consensus checked only that the name was free. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long AdnrNameGrammarHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a TokenMint() is refused on a paused contract, with more decimals than the token's
        /// DecimalPlaces, or when it would overflow the supply or the holder's balance (LedgerIntegrityRules.TokenMintRefusal).
        /// Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long TokenMintRulesHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a block carries at most MaxTransactionsPerBlock transactions, its coinbase included: the 10 MB
        /// size bound alone let one block multiply every per-transaction cost (verification, state writes, proofs).
        /// Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long BlockTransactionCapHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// The most transactions a block carries from BlockTransactionCapHeight. A producer fills its block from at most
        /// 1 MB of pool, which holds fewer than this, so no block an honest producer builds reaches it.
        /// </summary>
        public const int MaxTransactionsPerBlock = 3_000;

        /// <summary>
        /// From this height a transaction carrying a non-whole Amount must hash with that Amount: VerifyTX's re-hash
        /// fallback read it as 0 and accepted a signature over "0" (TransactionValidatorService.StandardHashMatches).
        /// Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long FractionalAmountRehashHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a transaction's ToAddress carries this network's version byte (LedgerIntegrityRules.
        /// RecipientIsThisNetworks; admission refuses another network's address at every height). Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long RecipientNetworkByteHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a VOTE_TOPIC's Function is TopicAdd() (admission refuses another at every height), and a new
        /// topic's owner, tally, creation time and validator count are set by the apply (StateData.NormalizeNewTopic), not
        /// taken from its creator. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long VoteTopicRulesHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a TopicAdd() is judged only on what every node holds alike (TransactionValidatorService.
        /// TopicAddRefusal): the signature, the validator balance, one open topic per owner at the block's time, and an
        /// AdjVoteIn topic's specs, in live apply and in a rebuild or replay alike. The sender need not have crafted a
        /// recent block, and the topic's height need not be in the node's recent-block window: both read node-local state.
        /// Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long TopicAddDeterministicHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height AdnrCreate() of a label is refused while the label's legacy "label.rbx" (registered before
        /// V4Height) exists: the duplicate check matched only the bare label and "label.vfx". Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long LegacyNameReservedHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height Evolve(), Devolve() and ChangeEvolveStateSpecific() need a contract with the Evolving feature
        /// and carry a body that keeps it (LedgerIntegrityRules.EvolutionNeedsAnEvolvingContract). Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long EvolveRulesHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a shield carries no nullifier, fee-leg nullifier or spent position (PrivateTxProofRules.
        /// ShieldSpendsNothing; admission refuses one at every height). Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long ShieldSpendsNothingHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height the Bitcoin-report signer set taken before the validator bonds' first look holds only the
        /// grandfathered bonds (ValidatorBond.SignerEligible): a validator registered after the grandfather height
        /// entered the epoch-zero set without waiting its age. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long SignerAgeFromEpochZeroHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// The addresses whose signature over a release asset's SHA-256 lets self-update install it (Utilities.ReleaseSignature).
        /// A dedicated release key, never a validator key. Empty: self-update refuses and says to download manually.
        /// </summary>
        public static string[] ReleaseSignerAddresses = Array.Empty<string>();

        /// <summary>
        /// From this height a smart contract's Update(), Transfer(), Burn(), Evolve(), Devolve() or
        /// ChangeEvolveStateSpecific() must carry its Data in the array form those applies read. Validation also accepted
        /// a single object, which every apply then skips, so the transaction was mined with no effect. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long ContractPayloadArrayHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a BTC name transfer to a Bitcoin address that already holds a name is skipped at apply.
        /// Validation reads the names as they were before the block, so two transfers to one address in one block both
        /// passed and left two records on it, and deleting either then removed both. From the same height a BTC name
        /// delete or transfer acts only on the sender's own record at the address. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long BtcNameOneRecordPerAddressHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a BTC name create is signed by the key of the Bitcoin address it names, and a transfer by the key
        /// of the address it moves to. Each signed message names the VFX owner and the name (BtcNameSignatures), so a
        /// signature can't be reused for another owner or name. Validation checked the create signature only against the
        /// key the signature itself carries, and a transfer's destination not at all. Active from LedgerRulesBatchHeight.
        /// </summary>
        public static long BtcNameSignerOwnsAddressHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// The validator stake is bonded from this height (Services.ValidatorBond; owner decision 2026-10-13): a
        /// registered validator cannot send its 5,000 VFX until 1,200 blocks after its exit is mined, and counts for a
        /// vault's key ceremony only once that stake has been locked for two days. Validators active at this height
        /// are bonded at it. A new refusal and a change to who may take part in a key ceremony, so it must be above
        /// the tip when every validator runs this build. One block before the fork point of the rest
        /// (BitcoinAttestationRecordHeight): the first Bitcoin report signer set is taken at that block, and the
        /// stakes it counts are then already locked.
        /// </summary>
        public static long ValidatorBondHeight = FundLossAuditHeight - 1;

        /// <summary>
        /// A validator already active at this height counts as aged when the bonds start (if it holds its stake then).
        /// A height fixed in the release and below the tip when the release is cut, so nobody can register for it once
        /// the bond is known. Mainnet value here; testnet in Program.cs. Unlike the other heights it is NOT moved
        /// forward at the mainnet release: the bond has been public since this branch was first published (October
        /// 2026), and a later height would count everyone who registered after that as aged.
        /// </summary>
        public static long ValidatorBondGrandfatherHeight = 7_496_000L;

        /// <summary>
        /// From this height the seats are kept (Services.ValidatorSeats): the validator addresses whose bond has been funded
        /// for the seat age, that are public, and that have not left. The set of seats is taken at fixed change points and
        /// stored; nothing reads it for a decision until <see cref="SeatRolesHeight"/>. Unset on every network until a
        /// release sets it.
        /// </summary>
        public static long SeatPopulationHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long SeatPopulationTestnetHeight = 420_700L;

        /// <summary>
        /// The first seats use bonds whose recorded funding height is at or before this block (Services.ValidatorSeats).
        /// On a new chain put the anchor at or before the grandfather height, before an ordinary bond can be funded.
        /// Elections, report signers and public key ceremonies read seats directly and rely on their two-day bond age.
        /// </summary>
        public static long SeatAnchorHeight = 7_841_361L;
        /// <summary>The same block on testnet (GlobalsNetworkHeights): set on the release day, from a block already mined.</summary>
        public const long SeatAnchorTestnetHeight = 357_115L;

        /// <summary>
        /// From this height a bond funded by <see cref="SeatAnchorHeight"/> is aged for a seat at once, where that anchor is before
        /// <see cref="SeatPopulationHeight"/>; every bond funded later waits <see cref="SeatAgeBlocks"/>. Without it a chain that starts
        /// with the seats has none before it is that long. 0 on mainnet: it acts only once a release starts the seats there.
        /// </summary>
        public static long SeatAnchorAgeHeight = 0;
        /// <summary>The same height on testnet (GlobalsNetworkHeights): unset, as the seats started there without it.</summary>
        public const long SeatAnchorAgeTestnetHeight = long.MaxValue;

        /// <summary>Blocks a bond's stake must have been funded before it can be a seat: 30 days at the measured 12.7 seconds a block.</summary>
        public static long SeatAgeBlocks = 204_000L;
        /// <summary>Blocks between the seats' change points (Services.ValidatorSeats): about a day.</summary>
        public static long SeatChangePointBlocks = 7_200L;
        /// <summary>The window the join pace is counted over: at most a tenth of the seats join in it.</summary>
        public static long SeatJoinWindowBlocks = 204_000L;
        /// <summary>A registration or heartbeat in this many blocks is a sign of life: the first seats and the join queue ask for one.</summary>
        public static long SeatSignOfLifeBlocks = 21_600L;
        /// <summary>A seat with no sign of life for this many blocks is suspended at the next change point (three days).</summary>
        public static long SeatSuspendBlocks = 21_600L;
        /// <summary>A suspended seat silent this many blocks after its suspension is treated as an exit (about 30 days).</summary>
        public static long SeatSuspendedExitBlocks = 204_000L;
        /// <summary>The window the leave pace is counted over: at most a hundredth of the seats leave by request in it (about a day).</summary>
        public static long SeatLeaveWindowBlocks = 7_200L;
        /// <summary>A seat holding a key share with no sign of life for this many blocks counts as gone from that key (BtcVaultKeys.SeatRooms).</summary>
        public static long SeatWatchBlocks = 7_200L;
        /// <summary>The time a key's re-key and sweep are given once it is due: the spare a key keeps is sized from it.</summary>
        public static long RekeyBudgetBlocks = 14_400L;
        /// <summary>Keys still off the 90/55 pair this many blocks after SeatRolesHeight are due regardless (about 30 days).</summary>
        public static long PairMoveLastBlocks = 204_000L;
        /// <summary>
        /// Heights the record of what this node signed covers (Services.SigningRecord), and how long it signs nothing
        /// slashable after the record is cleared or found missing: about two days. Also the evidence window
        /// (SlashingEvidence.WindowBlocks), so it is a consensus value: one per network, set in ApplyNetworkHeights, never
        /// read from node configuration.
        /// </summary>
        public static long SigningRecordBlocks = SigningRecordStandardBlocks;
        /// <summary><see cref="SigningRecordBlocks"/> on mainnet and the live testnet.</summary>
        public const long SigningRecordStandardBlocks = 14_400L;

        /// <summary>
        /// From this height the signing roles read the seats: Bitcoin report signers, cancellation voters, emergency
        /// electors, caster candidates, key ceremonies, bridge exit attestation and the vBTC.b lock ceiling. Never before
        /// <see cref="SeatPopulationHeight"/>, so the seats are stored before anything depends on them.
        /// </summary>
        public static long SeatRolesHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long SeatRolesTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a key ceremony's start is accepted only when it is signed over its whole content, and its round
        /// messages only with the leader's signature over theirs. Set on a network once every client that starts a
        /// ceremony there signs the whole start.
        /// </summary>
        public static long CeremonyStartSignedHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long CeremonyStartSignedTestnetHeight = long.MaxValue;

        /// <summary>
        /// From this height a block's certificate and an election record are signed over messages that name the chain and
        /// its network. Below it the earlier formats verify as before.
        /// </summary>
        public static long SlashableMessageV2Height = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long SlashableMessageV2TestnetHeight = 420_700L;

        /// <summary>
        /// From this height two conflicting signatures by one validator can be recorded in a block. Recording only: no
        /// stake is taken and no validator is removed. Never before <see cref="SlashableMessageV2Height"/>.
        /// </summary>
        public static long EvidenceRecordHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long EvidenceRecordTestnetHeight = 420_700L;

        /// <summary>
        /// The addresses a new genesis carries as slashed (slashing design v1 §8): they enter the slashing digest's D_0
        /// (Services.SlashDigest.Initial). Empty on every network; only the new genesis's release fills it, and it is a
        /// consensus value, never read from node configuration.
        /// </summary>
        public static IReadOnlyList<string> SlashDigestCarriedSlashed = Array.Empty<string>();

        /// <summary>
        /// The corrections in force (slashing design v1 §7.3, Services.SlashCorrections): each credits back the burn one
        /// evidence row made, at its pinned block, like <see cref="ForgedVfxBurns"/>, with no seat or age back. Set from
        /// <see cref="SlashCorrectionsMainnet"/>, <see cref="SlashCorrectionsTestnet"/> or the custom testnet's list
        /// (GlobalsNetworkHeights) when the heights are applied, and checked there: a list a node cannot apply stops it.
        /// </summary>
        public static IReadOnlyList<Services.SlashCorrection> SlashCorrections = Array.Empty<Services.SlashCorrection>();
        /// <summary>Mainnet's corrections, pinned in the release: only for a burn shown to come from a software bug. Empty.</summary>
        public static readonly IReadOnlyList<Services.SlashCorrection> SlashCorrectionsMainnet = Array.Empty<Services.SlashCorrection>();
        /// <summary>The live testnet's corrections, pinned in the release. Empty.</summary>
        public static readonly IReadOnlyList<Services.SlashCorrection> SlashCorrectionsTestnet = Array.Empty<Services.SlashCorrection>();

        /// <summary>
        /// From this height a certificate counts an attestation that names blocks its signer gave up on only with proof that
        /// the signer was released from them. Equal to <see cref="SlashableMessageV2Height"/> by default; left unset only
        /// to ship the V2 text without that proof. Never before <see cref="SlashableMessageV2Height"/>.
        /// </summary>
        public static long ReleaseProofHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long ReleaseProofTestnetHeight = 420_700L;

        /// <summary>
        /// From this height recorded evidence of a conflicting block attestation burns the signer's bond and ejects the
        /// address, and a bond still locked here waits out the evidence window before it is freed. Never before
        /// <see cref="EvidenceRecordHeight"/>.
        /// </summary>
        public static long SlashBurnHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long SlashBurnTestnetHeight = 427_900L;

        /// <summary>
        /// From this height evidence ejects at most max(2, floor(N / 10)) addresses in any window of
        /// <see cref="SigningRecordBlocks"/> blocks, N the seats in force at the block (Services.SlashingEvidence.EjectionCap).
        /// The offence past the cap is recorded, burns nothing and is held (its signer's bond frozen, its stake locked past any
        /// exit), and from it burning pauses on the whole chain: every later offence is recorded and held, until a release
        /// resumes it with a block of <see cref="SlashResumes"/>; from the block after it the window's count starts again.
        /// No burn height is ever below it (<see cref="SlashBurnHeight"/>, <see cref="ElectionSlashBurnHeight"/>,
        /// <see cref="FinalitySlashBurnHeight"/>), so nothing burns without the cap.
        /// </summary>
        public static long SlashEjectionCapHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long SlashEjectionCapTestnetHeight = 427_900L;

        /// <summary>
        /// The resumes in force (Services.SlashResumes): each one's block writes only its digest entry; from the next block,
        /// whose texts sign a digest covering it, burning resumes and the held offences it lists burn there, once. Set from <see cref="SlashResumesMainnet"/>, <see cref="SlashResumesTestnet"/> or the custom
        /// testnet's list (GlobalsNetworkHeights) when the heights are applied, and checked there: a list a node cannot apply
        /// stops it. A consensus value, never read from node configuration.
        /// </summary>
        public static IReadOnlyList<Services.SlashResume> SlashResumes = Array.Empty<Services.SlashResume>();
        /// <summary>Mainnet's resumes, pinned in the release after review of a pause. Empty.</summary>
        public static readonly IReadOnlyList<Services.SlashResume> SlashResumesMainnet = Array.Empty<Services.SlashResume>();
        /// <summary>The live testnet's resumes, pinned in the release. Empty.</summary>
        public static readonly IReadOnlyList<Services.SlashResume> SlashResumesTestnet = Array.Empty<Services.SlashResume>();

        /// <summary>
        /// From this height recorded evidence of a conflicting emergency election record burns and ejects as well. Never
        /// before <see cref="SlashBurnHeight"/>.
        /// </summary>
        public static long ElectionSlashBurnHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long ElectionSlashBurnTestnetHeight = 427_900L;

        /// <summary>
        /// From this height every caster committee serves a term that ends at the next seat change point, and the committee
        /// after it is drawn from the seats with a seed taken from a Bitcoin block fixed before it was mined
        /// (Services.CommitteeSeed); a seat that falls vacant is filled in the draw's order, not by the committee's choice.
        /// Never before <see cref="SeatRolesHeight"/>, <see cref="MembershipChainHeight"/> or <see cref="VreeActivationHeight"/>.
        /// </summary>
        public static long DrawnCommitteeHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long DrawnCommitteeTestnetHeight = 420_700L;

        /// <summary>
        /// Bitcoin blocks between the newest attested Bitcoin block at a change point and the block whose hash seeds the next
        /// term's draw, when the attested tip is current: the block is mined after the height is fixed, so nobody on VFX can
        /// know its hash when the height is chosen.
        /// </summary>
        public static long CommitteeSeedLagBitcoinBlocks = CommitteeSeedLagStandardBitcoinBlocks;
        public const long CommitteeSeedLagStandardBitcoinBlocks = 36L;
        /// <summary>Blocks before a term ends by which its successor's seed must be ready; without it the term lapses and the emergency election runs.</summary>
        public static long CommitteeSeedDeadlineBlocks = CommitteeSeedDeadlineStandardBlocks;
        public const long CommitteeSeedDeadlineStandardBlocks = 300L;

        /// <summary>
        /// From this height the seats vote on checkpoints (every <see cref="FinalityEpochBlocks"/> blocks) and the votes,
        /// justification and finality are recorded in chain state with a commitment to the state at each checkpoint. Recorded
        /// only: nothing acts on finality yet. Never before <see cref="SeatRolesHeight"/>, <see cref="SlashableMessageV2Height"/>
        /// or <see cref="EvidenceRecordHeight"/>.
        /// </summary>
        public static long FinalityVoteHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long FinalityVoteTestnetHeight = 420_700L;

        /// <summary>
        /// From this height nothing rolls back below the last final checkpoint, fork choice and sync read finality, vBTC acts
        /// only on records in final blocks, a committee censoring votes can be replaced by election, and seats silent through
        /// a finality stall are suspended. Never before <see cref="FinalityVoteHeight"/>.
        /// </summary>
        public static long FinalityEnforceHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long FinalityEnforceTestnetHeight = 420_700L;

        /// <summary>
        /// From this height recorded evidence of a double or surround finality vote burns and ejects as a conflicting
        /// attestation does. Never before <see cref="FinalityVoteHeight"/> or <see cref="SlashBurnHeight"/>.
        /// </summary>
        public static long FinalitySlashBurnHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long FinalitySlashBurnTestnetHeight = 427_900L;

        /// <summary>
        /// From this height a key not yet swept that a holder who left still has a share of gets the set response once
        /// <see cref="VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptResponseBlocks"/> have passed since that holder's
        /// exit (trust model of 3 December 2026, section 7): its re-key goes first, the node's feed and the published figures
        /// name it, the deposit-address route stops giving its vault's address, and from
        /// <see cref="VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.UnsweptPublishBlocks"/> it is published with the Bitcoin it
        /// holds. Node-local: nothing here changes what a block means.
        /// </summary>
        public static long UnsweptResponseHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long UnsweptResponseTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a key off the pair that has been due for a full <see cref="RekeyBudgetBlocks"/> without being
        /// replaced no longer holds the stagger back: the pick moves on to the next key, and the first stays due
        /// (BtcVaultKeys.SeatRooms.StaggerPick).
        /// </summary>
        public static long StaggerMoveOnHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long StaggerMoveOnTestnetHeight = 420_700L;
        /// From this height a seat that asked to leave migrates first (trust model of 3 December 2026, section 7): every
        /// current vault key it holds falls due with it counted as gone, it takes part in no new key, and its paced exit
        /// point is served only once it holds no share of a key not yet swept, or <see cref="ValidatorSeats.MigrateFirstMaxBlocks"/>
        /// after its request.
        /// </summary>
        public static long MigrateFirstHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long MigrateFirstTestnetHeight = 420_700L;

        /// <summary>
        /// From this height an exited bond stays locked, and burnable, while any vault's current key lists its address among
        /// its holders, and for at least <see cref="Services.ValidatorBond.KeyShareMinHoldBlocks"/> after its exit point; it is
        /// released <see cref="Services.ValidatorBond.KeyShareMaxHoldBlocks"/> after its exit point whatever is unswept (trust
        /// model of 3 December 2026, section 7, step 5). The evidence-window hold of <see cref="SlashBurnHeight"/> stays the
        /// floor. It applies to every bond still locked here. Never before <see cref="SlashBurnHeight"/> or <see cref="MigrateFirstHeight"/>.
        /// </summary>
        public static long KeyShareHoldHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long KeyShareHoldTestnetHeight = 427_900L;

        /// <summary>
        /// From this height the trust model's repairs after its first activation (Marigold, 11 December 2026) apply: a drawn
        /// term with no Bitcoin seed still rotates (VreeElection.RotationSeed). 0 on mainnet and testnet: every rule it gates
        /// acts only once the seats and the drawn committees are on, so there it starts with the trust model itself. Marigold,
        /// where the trust model already ran without them, sets a height above the blocks it produced before them.
        /// </summary>
        public static long TrustModelRepairHeight = 0;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long TrustModelRepairTestnetHeight = 0;

        // ── ChainSecurity v2 report rules (December 2026) ──
        /// <summary>
        /// From this height a vault's figures are kept as running totals in state, built once at this block's start:
        /// what each Bitcoin block credited to vaults (BtcDepositMaturity.BlockCreditSats), a watched vault's completed
        /// withdrawals (the owner's add-back), and each holder's open claims on a vault's ledger (the holder limit's count).
        /// Below it they are read from rows as before. The answers are the same; only how much is read changes.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultFiguresHeight = long.MaxValue;
        public const long VaultFiguresTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a release or fee raise of a withdrawal whose coins another withdrawal also holds (a takeover)
        /// must replace that one's transactions on Bitcoin too: a higher fee rate than each by real signed sizes, and a fee
        /// in all of at least theirs plus its own relay cost (BtcWithdrawals.OtherHoldersRefusal). Below it only the
        /// withdrawal's own transactions were compared. And a Bitcoin transaction that settled another withdrawal, or paid
        /// an address of its own vault, is not recorded on a closed withdrawal as an unowed payment. The first is a
        /// tightening rule: a node without it accepts every block a node with it does. The second changes only that record
        /// (VaultWithdrawalRow.UnowedPaymentTxids), which no balance or validation reads: a node without it keeps the
        /// record where a node with it does not. Unset (long.MaxValue) on mainnet and testnet until the release that
        /// activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SharedCoinReplacementHeight = long.MaxValue;
        public const long SharedCoinReplacementTestnetHeight = 420_700L;
        /// <summary>
        /// From this height what one sender's vBTC transfers in a block draw on one vault together is the exact sum of
        /// their amounts, and a sum above the largest decimal refuses the block (SameSenderSiblings.OnVault). Below it the
        /// amounts are added one by one in the block's order, which rounds, or overflows part way, once the running total
        /// no longer fits the decimal places of its terms. The two differ only for totals no decimal holds exactly (an
        /// amount with more decimal places or more digits than any transfer the validator accepts), and only in the last
        /// digit; the exact sum is read from sums kept per sender and vault, so validating a block takes work in
        /// proportion to its size whatever its amounts. Not a tightening rule: every node needs it before the height.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultBlockTotalExactHeight = long.MaxValue;
        public const long VaultBlockTotalExactTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a watched vault whose state keeps MaxCancelledSaleBuyers buyers of cancelled keyless sales takes no new
        /// sale start (it can still change hands by Transfer()): each such cancel adds its buyer to the vault's document for good.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SaleBuyerCapHeight = long.MaxValue;
        public const long SaleBuyerCapTestnetHeight = 420_700L;
        /// <summary>
        /// From this height every NFT sale's fields are bounded (BtcVaultLedger.SaleRefusal): a sale start names its buyer
        /// (NextOwner) as a valid address and carries a purchase key of 1 to MaxSaleKeyLength characters, not blank, and a
        /// completion or cancellation carries a key of at most MaxSaleKeyLength characters. A sale start with a blank key
        /// recorded no key, so its cancel kept the buyer string for good, and a long key was kept for good by a completion or
        /// a cancel: either grew the contract's state document toward LiteDB's limit. A tightening rule: a node without it
        /// accepts every block a node with it does. Unset (long.MaxValue) on mainnet and testnet until the release that
        /// activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long NftSaleFieldBoundHeight = long.MaxValue;
        public const long NftSaleFieldBoundTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a sale start of any contract, not only a watched vault, is refused once the contract keeps
        /// BtcVaultLedger.MaxPurchaseKeys purchase keys (BtcVaultLedger.SaleRefusal). Each completed or cancelled sale adds
        /// its key to the contract's state document for good, so without a count its sales could grow the document toward
        /// LiteDB's limit; the contract can still change hands by Transfer(). A tightening rule: a node without it accepts
        /// every block a node with it does. Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long NftPurchaseKeyCapHeight = long.MaxValue;
        public const long NftPurchaseKeyCapTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a vBTC V2 vault's UID is made from its owner's address: the part before its time is the hash of the owner,
        /// the time and a counter (FrostDkgAttestation.UidBoundTo), so nobody but the owner can create a vault under the UID its key
        /// ceremony ran under, and a node with no record of the vault cannot hand out another's deposit address under it.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultUidBoundHeight = long.MaxValue;
        public const long VaultUidBoundTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a Bitcoin transaction the chain did not fix for a withdrawal or exit part settles it only if it pays the
        /// destination at least what the row's own fixed transactions pay (the least of them) and, for an exit part, at least its
        /// share of the holder's minimum payout: a takeover's transaction at a far higher fee rate settled a stuck withdrawal
        /// with a payout almost all spent on miner fees.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long TakeoverPayoutBoundHeight = long.MaxValue;
        public const long TakeoverPayoutBoundTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a Bitcoin payment settles the withdrawal its key holders signed it for, whatever the chain the node is on
        /// has of that withdrawal: a payment booking (version 2) also names a request that is on the chain and not paid, and
        /// carries its requester's own signed raise where the payment's fee is above the request's rate. A withdrawal whose coins such a
        /// payment took is held for <see cref="BtcAttestRules.HeldForBookingBlocks"/> blocks for that booking before it is refunded
        /// (BtcWithdrawals.HoldForBooking). No earlier than OrphanedPaymentBookingHeight and VreeActivationHeight; on mainnet
        /// TakeoverPayoutBoundHeight, from which such a payment is not the withdrawal's own by itself, starts no earlier than this.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long SignedPaymentSettlesHeight = long.MaxValue;
        public const long SignedPaymentSettlesTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a Bitcoin payment settles the bridge exit its key holders signed it for as well: a payment booking
        /// (version 3) names the burn, whose exit is on the chain and not paid by it. Its fee is held to what the chain's own
        /// raises could have reached from the exit's rate, or from the highest rate the burn's holder signed
        /// (BtcWithdrawals.MostExitFeeRate). And an exit's part and a withdrawal of one vault that pay the same address the
        /// same amount are settled by each other's payments, as two such withdrawals are (BtcWithdrawals.OwedInstead); where the other one is not
        /// open, a booking writes down whose the payment is, and the other is then charged for it (BtcWithdrawals.NoteSignedFor). Where a payment
        /// signed on a chain that was left paid one part of an exit, a part the chain never fixed waits 7,200 blocks for its own
        /// instead of 360 before it is refunded (BtcWithdrawals.NeverFixedPartWaits). No
        /// earlier than SignedPaymentSettlesHeight, ExitPartTakeoverHeight (a part whose coins a payment took waits, and its exit is
        /// not failed at once) and BridgeExitFullReferenceHeight (an exit is signed under its whole burn id); on mainnet
        /// TakeoverPayoutBoundHeight starts no earlier than this.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long SignedExitPaymentSettlesHeight = long.MaxValue;
        public const long SignedExitPaymentSettlesTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height the transactions of a withdrawal or exit part are not taken to spend the same coins: one settled by an equal one's
        /// payment has its own on others, and both can confirm. An equal one's payment that confirms again after the row's own, once
        /// Bitcoin dropped both, is kept for whom it is owed to (BtcWithdrawals.ShownWithoutAHolder), not recorded as paid for nothing; one
        /// claimed before is free again when another settled its claimant meanwhile (BtcWithdrawals.AttributeSpend), and none settles two. And a
        /// withdrawal that waits for a coin whose transaction Bitcoin dropped is held, and refunded about a day later, when another
        /// has spent a coin that one needs, whenever that is (BtcWithdrawals.CloseWhatWaitsForLostCoins), not when its withdrawal is settled by another.
        /// Should Bitcoin drop that spend too meanwhile, it is fixed on its own transaction again, and so is an exit's part (BtcWithdrawals.ReviveLostExitParts).
        /// The first holds from SignedPaymentSettlesHeight on, if that is later. A node without the rule keeps other rows and refunds from the
        /// first such payment on: every node needs it before the height.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long PaymentsOnOtherCoinsHeight = long.MaxValue;
        public const long PaymentsOnOtherCoinsTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a bridge exit whose Base burn is consumed (Bitcoin showed a part of it paid, though a reorganisation
        /// later dropped that payment) is never failed when its window ends: its burn can be neither exited again nor refunded as a
        /// whole, so its open parts are refunded to the burner by rule instead (BtcWithdrawals.RefundUnpaidExitParts), each once and
        /// only once its voiding spend is buried, as for a part of an exit with another part paid. An exit recorded without a burner
        /// keeps waiting. No earlier than ExitPartRefundHeight, ExitPartUnpaidRefundHeight and ExitPartTakeoverHeight, the rules that
        /// refund such parts and hold a reopened one until its voiding spend is buried.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long ConsumedBurnExitRefundHeight = long.MaxValue;
        public const long ConsumedBurnExitRefundTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a vault coin is credited as backing only when its vault can spend it: not a payment to a key already
        /// replaced, and not one worth no more than its input at the sweep rate unless the vault made it (BtcVaultKeys.Backs);
        /// and a dust coin under a stranded key no longer stops the vault's bridge locks.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CoinBacksHeight = long.MaxValue;
        public const long CoinBacksTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a credited coin's required depth is fixed when it is credited (VaultCoinRow.RequiredDepthAtCredit),
        /// from its block's credits and the large credits of the blocks before it (BtcDepositMaturity.DepthAtCredit), and a coin
        /// not yet that deep is left out of every withdrawal, exit and sweep (BtcCanonicalWithdrawal.FreeCoins).
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long DepthAtCreditHeight = long.MaxValue;
        public const long DepthAtCreditTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a re-key made on another branch for a key this vault has replaced is recorded on the conditions true when
        /// that key fell due: its UID's first part no longer depends on the block it fell due (BtcVaultKeys.NextKeyHex), its participants
        /// are judged as the validators stood then, the due time is not asked of it, and the cap counts only such keys holding coins;
        /// and a sweep may take the coin of an exit part that can be raised no further.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ReplacedKeyCoinsHeight = long.MaxValue;
        public const long ReplacedKeyCoinsTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the owner's spendable figure keeps back the Bitcoin fees of the vault's sweeps, fixed or still to be fixed
        /// (BtcWithdrawals.SweepFeesAhead), so they fall on the owner and not on its holders; and an exit part paid to its own vault
        /// has its fee booked, taken off the locks it gives back and off its burner's refund (VaultWithdrawalRow.OwnVaultFeeSats).
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultFeesBookedHeight = long.MaxValue;
        public const long VaultFeesBookedTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a reserve account's delayed vBTC send is called back at settlement when its vault, still its sender's,
        /// is marked for a new owner or locked; and a watched vault is not transferred or put on sale while it holds more than
        /// 10 BTC of deposits not yet buried as deep as their value asks (LedgerIntegrityRules.VaultChangesHandsWithMatureCoins).
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultChangingHandsHeight = long.MaxValue;
        public const long VaultChangingHandsTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a new sweep's fee rate is read from the last 64 paid withdrawals kept in state (VaultFigures.SweepRates),
        /// as their median weighted by amount, between 10 and 100 sat/vB: no longer by reading every withdrawal of the last 1,000 blocks,
        /// nor as the lower quartile of one sample per requester, which fresh addresses could move.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SweepRateRingHeight = long.MaxValue;
        public const long SweepRateRingTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a block more than MembershipChain.StartWindowBlocks past MembershipChainHeight is refused unless the
        /// membership chain has started below it or starts with it (its run begins with the anchor record): a chain that never
        /// carries the anchor no longer goes on with its blocks exempt from the caster certificate.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long MembershipChainStartRequiredHeight = long.MaxValue;
        public const long MembershipChainStartRequiredTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a public vault's re-key needs 80% of the eligible validators, not the creation's 90%, once its key
        /// has been due for FrostDkgAttestation.RekeyStepAfterBlocks (three days): a tenth that stay out of every ceremony
        /// no longer stop every re-key. Never lower than 80%; the new key still signs with 55% of its holders.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RekeyFloorStepHeight = long.MaxValue;
        public const long RekeyFloorStepTestnetHeight = 420_700L;
        /// <summary>
        /// From this height, in a block whose start counts each vault key's holders (BtcVaultKeys.IsHealthCheckBlock), whether
        /// a vault's key can sign (BtcVaultKeys.CannotSignRefusal) is judged on the count that block's own check stores, not on
        /// the count of the check before: a pool unlock, a bridge exit, a bridge lock or a withdrawal request on a key that falls
        /// below the holders it needs in that block is refused there, by block validation and the casters' plans alike. A
        /// tightening rule: a node without it accepts, in such a block, a transaction nodes with it refuse, so every block
        /// producer on a network is upgraded before it is set there.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CheckBlockHealthHeight = long.MaxValue;
        public const long CheckBlockHealthTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the key a re-key makes is recorded with the hash of the public key package its holders attested
        /// (the re-key's proof names it, and every holder signed over it): VaultDepositScriptRow.PublicKeyPackageHash. A node
        /// leading a signing run for the key that asks another holder for the package then uses only the one that hashes to
        /// it. A key recorded below the height keeps no hash and its row is written as before.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long RekeyPackageHashRecordedHeight = long.MaxValue;
        public const long RekeyPackageHashRecordedTestnetHeight = 420_700L;
        /// <summary>
        /// From this height every contract body read while a transaction is judged (admission, a block being built, a block
        /// being verified) that no other budget already counts runs within a ContractReadBudget of its own: a stored body
        /// read for its royalty, its Evolving feature or a sale, and every other read on that path. A read the budget or a
        /// run limit stops refuses the transaction (ContractReadScope). Below it those reads run with each run's own limits
        /// only. Not a tightening rule by itself: the runs of a judged read share one limit while each run of the apply's read has
        /// its own, so for code that catches a limit the two can differ, and a node with this rule can accept what one without it
        /// refuses. <see cref="ContractTextReadCountHeight"/> keeps the two alike: a network that has reached neither gives both the
        /// same height.
        /// Unset (long.MaxValue) on mainnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long StoredReadBudgetHeight = long.MaxValue;
        public const long StoredReadBudgetTestnetHeight = 420_700L;
        /// <summary>
        /// From this height, where the membership chain judges it, a record this node holds and no block has carried governs
        /// nothing: a block carrying an election or reset is not refused because this node holds a promotion, demotion,
        /// departure or hold from that sequence up that took effect earlier but was never carried
        /// (CasterMembershipStore.AdoptCarried); a seed's mark on such a record is released, while the chain is stalled, for a
        /// reset that extends the chain's record (TryMarkSigned); and a rung or reset of a stall replaces an earlier rung that
        /// never started although holds were signed over it, the holds going with it (TryAppend). Below it a held record
        /// refused the election's block wherever it took effect first, and a hold over an unstarted rung kept every later rung out.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long MembershipUncarriedReplaceHeight = long.MaxValue;
        public const long MembershipUncarriedReplaceTestnetHeight = 420_700L;
        /// From this height a valid Bitcoin report short of its quorum may be mined as a stalled report (BtcReportOutage), and at
        /// a seats change point in an attestation outage (a stalled report on the attested state as it still stands, at least
        /// <see cref="AttestationOutageBlocks"/> old) a seat with no signature on any stalled report of the outage is suspended,
        /// and comes back only once a report signature of its own is on chain again. Below it a seat was suspended for missing
        /// heartbeats only, and more than a third of P that heartbeat but never signed stopped Bitcoin attestation for good.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long AttestationOutageSuspendHeight = long.MaxValue;
        public const long AttestationOutageSuspendTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a validator registration or heartbeat whose IsS3C is present must carry a JSON boolean (or null),
        /// and the seats and the validator registry read IsS3C as a JSON boolean only (ConsensusData.StrictBool). Below it a
        /// number or text there was read through a typed conversion, which throws for an integer past its range.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CsReportV3RulesHeight = long.MaxValue;
        public const long CsReportV3RulesTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a Bitcoin report's Merkle proof siblings are lowercase hex only, and the stalled-report outage rule
        /// (BtcReportOutage) records every distinct stalled report that brings a signer with no credit yet, marks a record
        /// incomplete by evidence the verifier read from whole transactions in the same block or in its done range (judged
        /// against the vaults watched when the record was made), and credits endorsements under the record's own epoch only.
        /// Below it one record per covering was kept and the first one recorded refused every later one.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long StalledReportEvidenceHeight = long.MaxValue;
        public const long StalledReportEvidenceTestnetHeight = 420_700L;
        /// <summary>
        /// From this checkpoint the finality commitment hashes chain state only: an account row's StateRoot (the root of the
        /// copy of the last block that wrote it on this node, which a relayer can edit outside the block hash and repair
        /// paths stamp differently) is left out, and the first checkpoint from the height chains from nothing.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CommitmentFormatV3Height = long.MaxValue;
        public const long CommitmentFormatV3TestnetHeight = 420_700L;
        /// <summary>
        /// From this height the holder of a Base burn to Bitcoin controls its exit by a control signed with the burning key
        /// (VBTC_V2_BRIDGE_EXIT_CONTROL, Bitcoin.Attestation.BtcWithdrawals.ExitControlRefusal): a higher fee rate (the start rate
        /// before the exit is recorded, a replacement at once after), or a cancellation before any of its transactions can be
        /// signed, refunded as VBTCBridgeRefundState.HolderCancelledReason.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitHolderControlHeight = long.MaxValue;
        public const long ExitHolderControlTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a burn whose exit to Bitcoin expired by rule (no part could be fixed on coins within the window, so
        /// nothing of it is on Bitcoin) is refunded as VBTCBridgeRefundState.MinPayoutExitFailedReason though the exit carried
        /// no least payout, once the seats' attestation of the burn is NoPlanRefundWaitBlocks old. A plan the committed locks
        /// allow but the vault's coins cannot pay was exited, expired and exited again, and the burn was never paid or
        /// refunded. Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExpiredExitRefundHeight = long.MaxValue;
        public const long ExpiredExitRefundTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a token entry written into a holder's account row carries the token's name and ticker cut to the
        /// lengths a deploy may declare (Models.TokenAccount.CreateTokenAccount), and an address whose token entries already
        /// carry LedgerIntegrityRules.MaxTokenAccountTextChars characters takes no new token (TokenAccountRoom; a recovery leaves
        /// it on the reserve). Tokens deployed before the name limits have names of any length: a few sent to one address made
        /// its row too large to write, on every node, which stops the chain once an incomplete apply holds the slashing digest
        /// (EvidenceRecordHeight). On mainnet never after EvidenceRecordHeight (GlobalsNetworkHeights). Unset (long.MaxValue) on
        /// mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long TokenEntryBoundHeight = long.MaxValue;
        public const long TokenEntryBoundTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the texts a contract's code gives are held to a length where nodes keep them.
        /// A contract's state row carries a token name and ticker no longer than a token deploy may declare: a body with the
        /// TokenizationV2 feature is not deployed with TokenDeploy(), whatever its code calls (a vault is made with Mint()),
        /// and what a transaction changes in a contract's row is written with a longer name or ticker cut
        /// (Models.SmartContracts.TokenDetails.BoundText), in a row from before the height too. The move of ledgers out of
        /// contract rows (VaultLedgerStore.MoveAll) writes a row's name and ticker as they are.
        /// A vault is created with the DKG proof and the validator list its key ceremony writes
        /// (FrostDkgAttestation.CreationTextRefusal), and its linked contract is no longer than an id.
        /// On mainnet never after EvidenceRecordHeight (GlobalsNetworkHeights). Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long ContractTextBoundHeight = long.MaxValue;
        public const long ContractTextBoundTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a holder's cancellation of a bridge exit is taken only while no part of the exit has been fixed on
        /// Bitcoin coins (pinned). Before it a cancellation was taken until one block before a pinned transaction could be
        /// signed, so at signing time the absence of a cancellation was two blocks deep while the pin was SettleBlocks
        /// (MAX_REORG_DEPTH) deep: a reorganisation that brought the cancellation back could refund a burn whose Bitcoin was
        /// paid. Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ExitCancelBeforePinHeight = long.MaxValue;
        public const long ExitCancelBeforePinTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a withdrawal request takes at least Bitcoin.Attestation.BtcWithdrawals.MinRequestSats from each
        /// watched vault it draws on. Each request waits as a row that every block's retry passes read. At a few hundred sats
        /// of escrow each, hundreds of thousands of them held for their window made those passes take tens of seconds,
        /// for under a bitcoin that came back on expiry.
        /// Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long WithdrawalMinimumHeight = long.MaxValue;
        public const long WithdrawalMinimumTestnetHeight = 420_700L;
        /// <summary>
        /// From this height an S3C vault that changes hands has its open move closed as it changes hands, also when a reserve's
        /// delayed transfer settles (Bitcoin.Attestation.BtcVaultKeys.CloseMoveOnChangeOfHands): the set it named stays authorised only for a key it
        /// made on another branch, and the vault's current owner opens its own move. Left open, a move came back to life
        /// when its opener owned the vault again, and the set it named before could finish it.
        /// Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long MoveClosedOnChangeOfHandsHeight = long.MaxValue;
        public const long MoveClosedOnChangeOfHandsTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a block's start tries a vault's held-back withdrawals (BtcWithdrawals.HeldInTurn) in an order the
        /// height turns, as it already turns the vaults, not highest fee rate first. A requester filing an unbuildable request at
        /// the highest rate every block put it first in its vault every block, and its failed read spent the block's budget,
        /// so the vault's other held withdrawals were never tried until they expired.
        /// Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long HeldRowsTurnHeight = long.MaxValue;
        public const long HeldRowsTurnTestnetHeight = 420_700L;
        /// <summary>
        /// From this height an S3C vault's move request and re-key share no block only with a change of its owner that block
        /// apply makes: a Transfer() or TokenContractOwnerChange() call is one only in a transaction whose functions apply runs
        /// (LedgerIntegrityRules.ContractFunctionTypes). The same text in a plain payment's Data, which changes nothing, held
        /// the owner's move out of every block it was in. Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long OwnerChangeTypesHeight = long.MaxValue;
        public const long OwnerChangeTypesTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a stored contract body's read counts toward a block's read work (StoredBodyReadCountHeight) once in
        /// the block. A later read of the same body in that block counts nothing; the producer counts the same way, and a
        /// transaction it leaves out gives its bodies back. Counted at every read, every transaction naming a vault cost a whole
        /// vault read, so a block took about ninety of them, and a few heavy mints queued first held every later one out.
        /// Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long StoredReadOncePerBlockHeight = long.MaxValue;
        public const long StoredReadOncePerBlockTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the read work a block counts (ContractBlockReadBudgetHeight, StoredBodyReadCountHeight) includes
        /// the length of the code read: its characters, its line breaks, its syntax errors and the text its runs work through
        /// (Trillium.ContractReadUnits); what parsing it takes, for stored code as for carried code
        /// (LedgerIntegrityRules.ParseUnits); and something for each carried string tried as code, whatever is in it. So does the
        /// text the code's functions return, which the node works through once for each feature, the slow built-ins its calls reach,
        /// a run that fails, and every node, name and function of the code each time it is parsed or compiled. A read that counts more in
        /// all than a transaction can carry stops there (ContractReadBudget.MaxUnits). Before it
        /// only the compile work, calls and steps of code that parses were counted, so a body padded with line breaks counted
        /// as a short one, and one with a syntax error or that is no code counted nothing. A carried body that is no vault's counts
        /// for the two reads it gets, not four (LedgerIntegrityRules.CarriedOtherBodyReads). A vault the
        /// chain watches is no longer read to tell whether it is a V1 contract (LedgerIntegrityRules.VbtcV1Frozen) or a vault
        /// (VBTCService.IsKnownVault), so a transfer or withdrawal of it takes none of the block's read work; a contract it does not
        /// watch is refused unread for those (BtcLegacyFreeze), which is so only from <see cref="BitcoinAttestationHeight"/>. One made
        /// from <see cref="StoredReadBudgetHeight"/> on and before this height is frozen from it unless its code reads as the vault on
        /// record (BtcLegacyFreeze.IsFrozenForItsCode). This height must not come before the attestation's, nor before those whose
        /// limits and budgets it counts with
        /// (<see cref="ContractReadLimitsHeight"/>, <see cref="ContractRunLimitsHeight"/>, <see cref="StoredReadBudgetHeight"/>) or that make a
        /// vault's code plain (<see cref="PathAuditRulesHeight"/>). A network that has reached none of this height,
        /// <see cref="ContractRunLimitsHeight"/> and <see cref="StoredReadBudgetHeight"/> gives all three the same one. Not a tightening
        /// rule: what counts for fewer reads from it can fill a block a node without it refuses, so every node of a network has it
        /// before the height, not its block producers alone. Unset (long.MaxValue) on mainnet until the release that activates it.
        /// Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ContractTextReadCountHeight = long.MaxValue;
        public const long ContractTextReadCountTestnetHeight = 462_800L;
        /// <summary>
        /// From this height fixing a withdrawal, an exit part or a sweep on coins reads a vault's free coins in value order, and
        /// only those it can choose (BtcCanonicalWithdrawal.FreeCoinsFor): it chooses the coins it would from all of them. A
        /// block's budget for fixing withdrawals (VaultPinBudgetHeight) counts each try, the coins it looks at and the coins a fix
        /// holds, bridge exits are held back by it too, and a vault's held-back withdrawals are tried by fee rate and as the height
        /// draws them in turn (BtcWithdrawals.HeldInTurn). Before it each try read and sorted every free coin of its vault, so a vault of many
        /// small coins spent the block's budget with one try and its other withdrawals waited, some until they expired.
        /// What the coins of each fixed withdrawal are worth is written on its row (VaultWithdrawalRow.CoinSats), and one that may take
        /// coins of stopped withdrawals chooses them from all of theirs by that. One held back is not closed at the end of its
        /// window before it has been tried (BtcWithdrawals.HeldBackUntried). An exit counts for the budget and is held back by it in
        /// the block that records it too, and a fixed withdrawal looked through for coins counts once for each transaction it holds.
        /// And a block carries at most Services.BlockWithdrawalCap.MaxWithdrawalsPerBlock withdrawals, counted by the vaults they
        /// draw on (one transaction alone is never too many), and closes at most as many requests past their window.
        /// Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long CoinsInValueOrderHeight = long.MaxValue;
        public const long CoinsInValueOrderTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a block makes the nodes write no more than Services.BlockWriteLimit.MaxUnits, counted by what each of its
        /// transactions writes and how large those rows are; one over it is not valid. And a reserve's Recover() moves its balances
        /// in its own block and the rest in the blocks after it, the same everywhere, while the reserve is frozen: nothing is
        /// sent from it and none of its waiting payments goes out until all of it has moved (StateData.StepRecoveries). Before it a
        /// block was limited by what arrives, and one transaction could make every node write for longer than a block lasts.
        /// Every node of a network has it before the height: one without it moves a recovery in one block. No earlier than the
        /// contracts' ledgers are kept beside them (<see cref="VaultLedgerHeight"/>), nor than the rules a recovery is moved by
        /// (GlobalsNetworkHeights). Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long BlockWriteLimitHeight = long.MaxValue;
        public const long BlockWriteLimitTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height the records of a block's membership run hold nothing beside what they need
        /// (Services.MembershipRecordForm.RunRefusal): each signature entry is a valid one by somebody who may sign that record, once
        /// each, no signed text is longer than MembershipRecordForm.MaxTextChars, and the record a chain starts from, whose hash is
        /// pinned, has no signatures. The block's hash covers a run's signatures, so whatever a producer adds to them stays with every
        /// node. Every node of a network has it before the height. Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long MembershipRunFormHeight = long.MaxValue;
        public const long MembershipRunFormTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height the row of each vault key recorded (a creation, a re-key, a key made on another branch) keeps whether its
        /// vault is an S3C vault (Bitcoin.Attestation.VaultDepositScriptRow.S3C), as the apply that records it reads the vault, and the
        /// keys' health count takes the class from there instead of reading each vault's contract (and, after a start, running its
        /// code). The class is the vault's as recorded: its code cannot change once made, and a read that fails on one node no longer
        /// changes what that node counts. A row recorded before
        /// the height has none, and its vault is read as before. And from it the count goes through at most
        /// Bitcoin.Attestation.BtcVaultKeys.HealthRowsPerBlock key rows a block (BtcVaultKeys.CountHealthSlice): begun in a block that
        /// counted every key before, it goes on in the blocks after until it has counted every row, its place kept in the state; a
        /// key is written, due or stranded, in the block that counts it. Below it a block counted every key ever recorded. Every node
        /// of a network has it before the height: the rows it records and the place are committed. Unset (long.MaxValue) on mainnet
        /// and testnet until the release that activates it.
        /// </summary>
        public static long KeyClassRecordedHeight = long.MaxValue;
        public const long KeyClassRecordedTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a stalled Bitcoin report that a later one shows leaving out a vault event still counts for its signers
        /// for BtcReportOutage.MarkedCountsOnBlocks from the block that shows it, so that they can file the corrected one before the
        /// next change point of the seats judges them. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long MarkedReportCountsOnHeight = long.MaxValue;
        public const long MarkedReportCountsOnTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a seat that comes back from a suspension, of whatever kind, is a seat again at the next change
        /// point, outside the pace new seats enter at (ValidatorSeats): the reference counts it all along, so its return lets no
        /// new stake into P. Before it a returning seat took a new seat's place in the pace, so four seats that fell silent and
        /// came back in turn kept every new seat out. New seats enter in the order they queued, not in the order their bonds
        /// aged, and a seat whose exit time has run out queues behind those already waiting (from ExitClockTimeAwayHeight one past
        /// its exit clock). The places in P count the seats that may come back. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long SeatReturnsUnpacedHeight = long.MaxValue;
        public const long SeatReturnsUnpacedTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height what the block committee carried no longer decides on its own who is online (SeatRollCall). A seat is
        /// suspended, for silence or for a finality outage, only when seats making up more than half of the reference signed that
        /// they did not hear from it either, each in its own heartbeat before the change point; in a finality outage a seat is
        /// judged by how regularly it voted lately, not by one vote since the last final checkpoint. A seat stays a candidate
        /// for the committee at its last address on chain, and is among an epoch's producers, however long before it a block last
        /// carried its heartbeat. A change point's roll calls are read from this height on, so at the first change points from it nobody is
        /// suspended whom the seats did not have time to name. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long SeatRollCallHeight = long.MaxValue;
        public const long SeatRollCallTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height few voters never decide for all the seats (Finality.Count). A finality vote from before the last final
        /// checkpoint counts for nothing: the voters of an old checkpoint are those of its seats that are still seats. And a
        /// checkpoint is justified, or a node found to have diverged, only by votes of at least a third of the seats, rounded up
        /// (Finality.QuorumFor): suspended seats do not vote, so the voters left can be few. While fewer than that can vote finality
        /// waits. From the first change point at this height a node also counts a seat that has no vote yet as heard, by its
        /// heartbeats, before it names those it did not hear from (SeatRollCallService). And a block carries no vote for a checkpoint
        /// above its own epoch (Finality.Refusal); a node takes none into its pool or a block it makes at any height. No earlier than
        /// FinalityEnforceHeight, from which suspended seats are no voters; on mainnet together with it. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long FinalityLeastVotesHeight = long.MaxValue;
        public const long FinalityLeastVotesTestnetHeight = long.MaxValue;
        /// <summary>
        /// For checkpoints from this height the seats that vote no longer stay those of the last final checkpoint however long finality
        /// stands still: once a checkpoint is a whole exit time (<see cref="SeatSuspendedExitBlocks"/>) above the last final one, the seats in force
        /// at it vote (Services.Finality.VotersAsOf). Before, a seat that joined since, or was suspended then and came back, got its vote with the
        /// next final checkpoint only, and none came when too few of the others were left. How many votes are needed does not
        /// change, and for the first change point interval they decide nothing yet (Finality.MayDecide). No earlier than
        /// FinalityLeastVotesHeight and SeatRollCallHeight; on mainnet from the later of the two. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long FinalityVotersRenewedHeight = long.MaxValue;
        public const long FinalityVotersRenewedTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height the electors can end the term of a committee that keeps finality votes out of blocks and goes on though
        /// the validators no longer acknowledge it, that keeps a reserve account's CallBack() or Recover() out of them (ReserveCallsLeftOut, from <see cref="DrawByKeyHeight"/>),
        /// or that makes blocks far too slowly or dates them far back (TermEnd). Two thirds of the seats outside the committee sign, for a checkpoint
        /// of the chain, that its term ends two checkpoints on; from there a node takes only a block that carries an election, goes
        /// back to there when it is past it, and the ordinary emergency election follows, or before where the chain stalls before.
        /// What a block means does not change: a node without the rule follows the elected branch as it follows any election,
        /// and one that went on with the old committee is on another branch until it is upgraded. Read at the first block the
        /// committee no longer makes. No earlier than SeatRollCallHeight, whose proof the electors sign on,
        /// DrawnCommitteeHeight, which gives every committee a term, and MembershipUncarriedReplaceHeight, from which a node that
        /// goes over to the elected branch lets go of the committee records of the one it leaves. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long EarlyTermEndHeight = long.MaxValue;
        public const long EarlyTermEndTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a public vault key's holder that is a seat in force counts by the seats' own word, not only by what
        /// blocks carried (ValidatorSeats.HeardFrom): blocks without its heartbeats take it off the key only once more than half
        /// of the reference said, at a change point, that they did not hear from it either, or more than a third while blocks show
        /// no more than half of it alive (ValidatorSeats.SilentForTheirKeys). Without that a seat is off its keys that was found silent
        /// at the change point before and has shown no life in a block since, or that comes into the set after 1,000 blocks without
        /// any; one that asked to leave counts as before the height. It holds for the holders a key is counted by
        /// (BtcVaultKeys.CheckHealth, and with it whether the vault can sign) and for the rooms rule (BtcVaultKeys.SeatRooms). It
        /// starts with the first set of seats taken from this height, and suspends nobody. With that set a node also asks such a seat to take part
        /// in a public key ceremony, and takes part with it, though no recent block carries its heartbeat (UnlistedSeats). A seat that goes away is off its keys
        /// at the first change point 1,000 blocks after its last sign of life, once the others heard nothing from it for 1,100
        /// (SeatRollCallService.SilentForKeysBlocks), so up to a term later than before the height. A
        /// holder that is no seat, and an S3C key's, counts as before. A new voting topic is counted against the seats in force
        /// from this height too (StateData.NormalizeNewTopic). No earlier than EarlyTermEndHeight (and with it SeatRollCallHeight), MigrateFirstHeight,
        /// CeremonyLivenessHeight and SweepAndStepAgreeHeight. Unset (long.MaxValue) on every network.
        /// </summary>
        public static long KeyHoldersBySeatHeight = long.MaxValue;
        public const long KeyHoldersBySeatTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a reserve's Recover() may name the tokens to bring first and the entries of a full recovery address
        /// that go onto the reserve's row to make room for them, signed by the recovery key (Services.RecoveryTokens). No debit
        /// or credit of an entry it names shares its block (SameBlockDebitGuard). Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long RecoveryTokensNamedHeight = long.MaxValue;
        public const long RecoveryTokensNamedTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a recovery leaves on the reserve a token whose balance the recovery address could not take without
        /// passing the largest amount, and moves the rest, the NFTs, token contracts and vBTC behind it as ever. Before it the
        /// sum threw and the recovery moved nothing at all. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long RecoveryOverflowStaysHeight = long.MaxValue;
        public const long RecoveryOverflowStaysTestnetHeight = long.MaxValue;
        /// <summary>From this height a recovery to the reserve's own account leaves its balances in place under any spelling.</summary>
        public static long RecoverySameAccountHeight = long.MaxValue;
        public const long RecoverySameAccountTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a reserve's CallBack() in a block costs at most, and leaves its reserve at least (what it brings back included),
        /// TransactionValidatorService.CallBackRest: enough for the Recover() that brings everything back. A mempool and a proposal hold
        /// it to that at every height. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long CallBackCostHeight = long.MaxValue;
        public const long CallBackCostTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height the draw of block makers goes by a validator's key and not by how it is written (ProofUtility.ComputeVrf): before, a key registered in
        /// capitals was drawn otherwise than the same key in small letters. No block means anything else: its draw answer has always been judged by the key that signed it, in small letters. But casters on different
        /// builds would name different makers for a height where such a key comes first, and could agree on none until they are: every caster needs the build before the height.
        /// The electors hold a reserve's call that blocks leave out against a committee from here on too (ReserveCallsLeftOut), as each goes by that draw.
        /// Unset (long.MaxValue) on every network.
        /// </summary>
        public static long DrawByKeyHeight = long.MaxValue;
        public const long DrawByKeyTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a reserve's delayed payment settles once its wait has passed between two checkpoints the validators signed
        /// (ReserveService.SettlesBefore), and no longer by the date of a block alone, which is its maker's word. It can be called back and recovered
        /// until it qualifies. The payment then waits for its settlement turn. No earlier than EarlyTermEndHeight and FinalityLeastVotesHeight. Only checkpoints from this height on count, as from here on a
        /// validator signs none dated long before it came (FinalityVoteService), so for the first 21 hours nothing settles.
        /// (A vault that a recovery hands over later is no payment, and waits for its coins alone.) Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long SignedReserveWaitHeight = long.MaxValue;
        public const long SignedReserveWaitTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height the sender of a VOTE holds the validator balance after paying in every block, a downloaded one included, whatever the node
        /// that judges it is doing (TransactionValidatorService.AsksForTheVotersBalance). A mempool and a proposal are judged for the next block.
        /// Below it a vote is judged as the previous releases did. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long VoterBalanceAlwaysHeight = long.MaxValue;
        public const long VoterBalanceAlwaysTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a VOTE's Function is TopicVote() (a mempool asks for it at every height; Vote.Counts), and the voter's address is compared
        /// exactly (Vote.CheckSpecificAddressVoteOnTopic).
        /// No earlier than PathAuditRulesHeight, from which a topic's id is plain ASCII. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long VoteIsTopicVoteHeight = long.MaxValue;
        public const long VoteIsTopicVoteTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height an event of a Bitcoin report is proven at its transaction's own position in the block only
        /// (Bitcoin.Attestation.BtcMerkle.RootFromBranch). Bitcoin pairs the last node of an odd tree level with itself, so a
        /// transaction under one also proved at a later position the block does not have. And no seat is suspended for a Bitcoin
        /// attestation outage any more (Bitcoin.Attestation.BtcReportOutage.Active): stalled reports are not recorded, and a seat
        /// suspended for one comes back on a heartbeat. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long BtcEventProofHeight = long.MaxValue;
        public const long BtcEventProofTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height (the block being applied) the keys each block writes are folded into the checkpoint set hash as the
        /// next block starts (Services.CheckpointAccumulator.FoldTo), so a checkpoint reads only the rest of its epoch. Below it
        /// each checkpoint reads all its epoch's keys. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long CheckpointFoldHeight = long.MaxValue;
        public const long CheckpointFoldTestnetHeight = long.MaxValue;

        /// <summary>
        /// From this height (with CoinsInValueOrderHeight and VaultPinBudgetHeight) matching a waiting withdrawal or exit part to the
        /// vault's kept payments counts for the block's budget (BtcWithdrawals.PinMatchCharge for the request, and one for each kept
        /// payment to its address), and once the budget is spent no more are matched in the block: they wait as held back, and are
        /// tried first at the next block's start. A cancel of a withdrawal held back so is taken at once and closes it at its vault's
        /// turn among the held ones, matched to the vault's kept payments first: settled if one pays it, else refunded. Before it,
        /// every waiting request was matched to every kept payment to its address at every retry and block start, whatever the
        /// block had spent.
        /// Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long WithdrawalMatchBudgetHeight = long.MaxValue;
        public const long WithdrawalMatchBudgetTestnetHeight = long.MaxValue;

        /// <summary>
        /// From this height the block start gives each vault a turn to move coins from replaced keys.
        /// Reports and key changes leave that work to the next turn. Unset on mainnet and testnet.
        /// </summary>
        public static long SweepsInTurnHeight = long.MaxValue;
        public const long SweepsInTurnTestnetHeight = long.MaxValue;

        /// <summary>Count a holder's rate request by exit parts and spread automatic fee raises across blocks.</summary>
        public static long ExitFeeWorkHeight = long.MaxValue;
        public const long ExitFeeWorkTestnetHeight = long.MaxValue;

        /// <summary>From this height, delayed reserve sends settle in turns after each block. Unset on both public networks.</summary>
        public static long ReserveSettlementHeight = long.MaxValue;
        public const long ReserveSettlementTestnetHeight = long.MaxValue;

        /// <summary>
        /// From this height (with WithdrawalMatchBudgetHeight) two more kinds of work on withdrawals have a share of each block, and what
        /// does not fit goes on in the next blocks from where it stopped, the same on every node: paying back the shares vaults owe
        /// (BtcWithdrawals.ShareTurns), and closing the withdrawals whose coins another Bitcoin transaction spent
        /// (BtcWithdrawals.CloseTurns). A report still settles every withdrawal it shows as paid in its own block. A
        /// Bitcoin transaction that spends coins of several vaults is no withdrawal's payment from it. Before it, one block did all there
        /// was of either, and such a transaction was taken for a payment in each of the vaults. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long WithdrawalWorkInTurnsHeight = long.MaxValue;
        public const long WithdrawalWorkInTurnsTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height (with WithdrawalMatchBudgetHeight) what a block's withdrawals read to tell how long their vaults' coins wait is
        /// counted: once a block for each vault, one for the vault and one for each coin it spent in the Bitcoin blocks that can still hold
        /// one back. For a vault that spent few it counts for the block's budget; the others share an allowance of their own, and those it has no
        /// room for take turns in the next blocks, requests and exits in a round each (BtcWithdrawals.CoinReadsAllowance). The held row a block's start
        /// draws is tried whatever the start has counted before it, and the retry of all waiting rows holds those it has no room to try
        /// for their turn, so it always comes to its end (BtcWithdrawals.HoldForItsTurn). Before it only the coins looked at counted, whatever their vault had
        /// spent. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long CoinWaitsCountedHeight = long.MaxValue;
        public const long CoinWaitsCountedTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height what contract code sends with the language's send() is kept for that one read of the code and
        /// dropped with it (VerifiedXCore.Trillium.TrilliumRepl): in a block from its own height, and outside one (admission,
        /// the API, a key ceremony) from the next block's. Below it the texts went into one table for the whole process that
        /// was never emptied, and a second send of a key it held threw, so the same code read differently on a node that had
        /// read it before and on one just started. Unset (long.MaxValue) on mainnet and testnet.
        /// </summary>
        public static long ContractSendsPerReadHeight = long.MaxValue;
        public const long ContractSendsPerReadTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a seat's attestation-outage record (Bitcoin.Attestation.BtcReportOutage) speaks only for the
        /// suspension it was written at. It goes when its seat leaves that suspension (out, or a request to leave served), as
        /// it already did on a return. A seat counts as suspended for the outage only while it is still suspended at that
        /// height. A record kept past an exit made every report block walk the epochs since its suspension for good. A later
        /// suspension of the same address for its own silence was kept on the Base list and held every new seat.
        /// Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long OutageRowsBoundHeight = long.MaxValue;
        public const long OutageRowsBoundTestnetHeight = 420_700L;
        /// <summary>
        /// From this checkpoint the finality commitment takes the committed collections by a set hash kept up to date by the rows
        /// written since the checkpoint before (Services.CheckpointAccumulator), not by reading every row at every checkpoint, whose
        /// work grew with every account ever made. The first checkpoint from the height chains from nothing.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CommitmentAccumulatorHeight = long.MaxValue;
        public const long CommitmentAccumulatorTestnetHeight = 420_700L;
        /// <summary>
        /// From this change point the V6 Base list's target is P (and the seats an outage suspended, while they have their seat),
        /// never a seat that has left: the hold covers the time its removal takes, not a place on the target. A change never
        /// leaves fewer than two thirds of the reference on the contract, and a change that leaves newcomers out is signed only
        /// after asking them. Below it the target also kept every departed seat whose bond held and every S3C leaver, so a
        /// coalition under a third of P could hold the contract's veto. A signing rule every Base signer must apply alike, not
        /// a rule of the VFX chain. Unset (long.MaxValue) on mainnet and testnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BaseListReferenceRuleHeight = long.MaxValue;
        public const long BaseListReferenceRuleTestnetHeight = 420_700L;
        /// <summary>
        /// From this height public key ceremonies keep going when a minority stays out: a web wallet's delegated coordinator
        /// times each attempt itself (the owner's time carried beside it); a suspended seat's exit clock is not restarted by a
        /// heartbeat; a re-key's 80% step needs only a strictly better key; and an S3C key's exited holder counts while its
        /// bond holds. Unset (long.MaxValue) on mainnet and testnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CeremonyLivenessHeight = long.MaxValue;
        public const long CeremonyLivenessTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a block's transactions may carry contract bodies whose reads count, together, at most
        /// <see cref="MaxBlockContractReadWork"/> units (VerifiedXCore.Trillium.ContractReadWork): each body's read was bounded,
        /// but nothing bounded a block of them. The producer leaves what does not fit for a later block. Unset (long.MaxValue)
        /// on mainnet and testnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ContractBlockReadBudgetHeight = long.MaxValue;
        public const long ContractBlockReadBudgetTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a coin backs its vault's vBTC only when it is worth its input four times over at the most an exit
        /// part bears (BtcVaultKeys.BackingFeeRate: 640 sat/vB, a coin of more than 36,800 sats). A vault holding only coins
        /// just above the 160 sat/vB floor could pay no exit part from them: the part's fee at the rate it must bear came to
        /// more than the part, so exits routed to it waited and failed, and its own withdrawals paid out a fraction of their
        /// face value. A smaller coin is still held and swept, and backs once a sweep brings it into a coin that does. Unset
        /// (long.MaxValue) on mainnet and testnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BackingFourInputsHeight = long.MaxValue;
        public const long BackingFourInputsTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a new seat waits in the queue while the Base list keeps a seat from outside P (one an outage
        /// suspended, or one on its way back: ValidatorSeats.KeptOnBaseListOutsideP; from ExitClockTimeAwayHeight not for one
        /// past its exit clock). Taking that seat's place in P put one more address on the list than the reference counts, so a
        /// coalition just under a third of P reached the contract's veto and could hold mints for good. Unset (long.MaxValue) on
        /// mainnet and testnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long KeptSeatsHoldJoinsHeight = long.MaxValue;
        public const long KeptSeatsHoldJoinsTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the stop on public key ceremonies counts the seats that asked to leave as gone, for a new vault's
        /// key (ValidatorSeats.CeremoniesStoppedAt): they take part in no new key, and participation is counted against the
        /// seats that stay, so with many seats waiting to leave a small part of P could make a key. Re-keys are judged as
        /// before. Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long CeremonyStopCountsLeavingHeight = long.MaxValue;
        public const long CeremonyStopCountsLeavingTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the withdrawals a block tries to fix on coins read a vault's free coins within a budget for the
        /// block (BtcWithdrawals.PinCoinReadBudget): each try read every free coin of its vault again, so a vault of many
        /// coins and many requests made a block's apply grow with coins times requests. A withdrawal not tried once the
        /// budget is spent keeps waiting and is tried again by the retry of every waiting withdrawal (TakeRetryBlocks).
        /// Bridge exits are not held back. Unset (long.MaxValue) on mainnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultPinBudgetHeight = long.MaxValue;
        public const long VaultPinBudgetTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the stored contract bodies a transaction's judgment reads count toward the block's read work
        /// with the bodies it carries (<see cref="MaxBlockContractReadWork"/>): a sale completion's, and those the rewrite
        /// rules read for a stored body's Royalty and Evolving features. Each read was bounded, but nothing bounded a block of
        /// them. Each counts what its read spent, also where this node answered from what it kept of an earlier read of the
        /// same body, so every node sums the same. Unset (long.MaxValue) on mainnet and testnet. Testnet value in
        /// GlobalsNetworkHeights.
        /// </summary>
        public static long StoredBodyReadCountHeight = long.MaxValue;
        public const long StoredBodyReadCountTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a seat that comes back into P with its exit clock still running (one that went out and queued
        /// again on the same clock) is counted in the seats' reference as it sits in P, and does not raise it as a new seat
        /// does: raised, a coalition taking turns through the queue held the reference above P, and ceremonies stopped for
        /// good. Unset (long.MaxValue) on mainnet and testnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ClockedReturnReferenceHeight = long.MaxValue;
        public const long ClockedReturnReferenceTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a suspended seat is out only once it has been away for a whole exit time, in one absence or several
        /// (ValidatorSeatRow.AwayClockFromHeight). Before it the exit clock ran through a return too, so a seat suspended once
        /// and silent again four weeks later was out a change point after its suspension. Not counted as away: a wait in the queue,
        /// and the time in which the stake was aged anew. The exit clock still decides what the reference counts: a seat past it
        /// is off it while it is outside P, and comes back at the pace of the joins, as when it was out. Being a seat still, its
        /// place in a full P is kept, and below BtcEventProofHeight, after an attestation outage, it comes back on a report
        /// signature of its own. No earlier than SeatReturnsUnpacedHeight, before which every return takes its turn. Unset
        /// (long.MaxValue) on every network.
        /// </summary>
        public static long ExitClockTimeAwayHeight = long.MaxValue;
        public const long ExitClockTimeAwayTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a transaction's Data reads the same to every rule: Data that is JSON as written, but that a reader
        /// turning date-shaped text into dates cannot read, is refused (ConsensusData.DateTextRefusal), and the rules that judge
        /// a block's transactions together (SameBlockDebitGuard, BridgeIntraBlockGuard) read Data as the transaction's own rules
        /// do and refuse what they cannot read. The pool refuses such Data, and a producer leaves it out, at every height. No later than
        /// DataDatesAsTextHeight on a network where that is still to come. Unset (long.MaxValue) on every network.
        /// </summary>
        public static long SameBlockReadsHeight = long.MaxValue;
        public const long SameBlockReadsTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height a vault's books follow what can happen to them: a coin credited by a backfill in a Bitcoin block
        /// whose credits ask more than the usual depth waits the most depth (later blocks were fixed without its credit); a
        /// payment settled by a transaction the chain did not fix adds nothing to the sweep-rate ring; and the fees a sweep
        /// will pay are booked at the most a sweep can be fixed or raised to, and never paid back as surplus. Unset
        /// (long.MaxValue) on mainnet and testnet. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultAccountingV3Height = long.MaxValue;
        public const long VaultAccountingV3TestnetHeight = 420_700L;
        /// <summary>
        /// From this height every bridge burn the casters hold reaches an outcome, judged on what the seats attested: burn ids
        /// at any position Base gives; an exit's least payout and a refund's kind and destination taken from the seats' row of
        /// the burn's exit; exit plans found under the lock minimum; a refund for a burn no plan can pay once its row is
        /// <see cref="NoPlanRefundWaitBlocks"/> old; and a split exit whose part pays its own vault refunding that part
        /// rather than failing while another part may still pay. Unset (long.MaxValue) on mainnet and testnet. Testnet
        /// value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeBurnOutcomeHeight = long.MaxValue;
        public const long BridgeBurnOutcomeTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the seats attest a Base burn together with the Base block it is in, and no burn in a block below
        /// <see cref="BaseBurnFloorBlock"/> is attested, so none is paid: a chain restarted with no record of the burns paid
        /// before it would otherwise pay each of them again. Never before the seats' roles height (every payout needs the
        /// attestation from there). Unset (long.MaxValue) on mainnet and testnet; on a restarted mainnet its genesis, with the
        /// floor from the restart. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BaseBurnFloorHeight = long.MaxValue;
        public const long BaseBurnFloorTestnetHeight = long.MaxValue;
        /// <summary>The lowest Base block a burn may be in to be attested (and paid) from <see cref="BaseBurnFloorHeight"/>.</summary>
        public static long BaseBurnFloorBlock = 0;
        public const long BaseBurnFloorTestnetBlock = 0;

        // Set each hash only when that network has chosen its block zero. An empty value leaves genesis selection open.
        public const string MainnetGenesisHash = "";
        public const string TestnetGenesisHash = "";
        public const string CustomTestNetGenesisHash = "";
        public static string ExpectedGenesisHash = MainnetGenesisHash;

        /// <summary>
        /// From this height, on a chain that ships its membership anchor record in the release
        /// (<see cref="MembershipAnchorRecordJson"/>), a block at or past <see cref="MembershipChainHeight"/> follows the anchor
        /// or carries it: no window of blocks taken by download without a certificate before the chain starts
        /// (MembershipChain.NotStartedRefusal). A chain that started below the height is not changed. Unset (long.MaxValue)
        /// on mainnet and testnet; on a restarted mainnet its genesis. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long ReportV3RemainderRulesHeight = long.MaxValue;
        public const long ReportV3RemainderRulesTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a block's hash is taken over each of its fields with its length (Block.GetBlockHash): joined as
        /// they were, two blocks whose fields differ (one field's end moved into the next) had the same hash. Blocks below it
        /// keep their hash. Unset (long.MaxValue) on mainnet and testnet; on a restarted mainnet its genesis. Testnet value
        /// in GlobalsNetworkHeights.
        /// </summary>
        public static long BlockHashV2Height = long.MaxValue;
        public const long BlockHashV2TestnetHeight = 420_700L;
        /// <summary>
        /// From this height a block commits to its transactions as they are written: a leaf of its merkle tree is the hash of the
        /// whole transaction, its signature with it and each field with its length (Block.MerkleRootOf), instead of the
        /// transaction's own hash. The block's hash covers the root in both its forms, so nothing else of the header changes.
        /// Blocks below it keep their root. Never below CanonicalInputHeight on any network (GlobalsNetworkHeights): the root has one
        /// spelling for each amount, and from there a transaction's own hash takes no other.
        /// Unset (long.MaxValue) on mainnet and testnet; on a restarted mainnet its genesis.
        /// </summary>
        public static long TransactionsAsWrittenHeight = long.MaxValue;
        public const long TransactionsAsWrittenTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height the owner of an S3C vault may move its key to S3C validators of its choosing: a signed move
        /// request (VBTC_V2_S3C_VAULT_MOVE, refused while a withdrawal of the vault is pinned) makes the key due, the owner
        /// leads the key ceremony, the chain records the new key as it records any re-key, and the old key's holders sweep
        /// its coins to it (BtcVaultKeys.MoveRequestRefusal, Refusal). Below it an S3C vault's key is never replaced, so a
        /// retiring pool left its vault with no way out once the pool's bonds released. Unset (long.MaxValue) on mainnet;
        /// on a restarted mainnet its genesis. On testnet with the report-v3 rules. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long S3CVaultMoveHeight = long.MaxValue;
        public const long S3CVaultMoveTestnetHeight = 420_700L;
        /// <summary>
        /// The membership anchor record itself, as JSON, shipped in the release beside its hash
        /// (<see cref="MembershipAnchorRecordHash"/>): every producer can carry it (MembershipChain.AttachPending), so the
        /// chain's start can be required at its height (<see cref="ReportV3RemainderRulesHeight"/>). Empty when not shipped:
        /// the start window then stays.
        /// </summary>
        public static string MembershipAnchorRecordJson = "";
        /// <summary>
        /// VFX blocks a burn's exit attestation must be old before a refund for "no plan can pay it" is valid: about two days.
        /// A shorter wait on the custom testnet (GlobalsNetworkHeights).
        /// </summary>
        public static long NoPlanRefundWaitBlocks = 14_400;
        /// <summary>
        /// The most carried-body read units a block may hold from <see cref="ContractBlockReadBudgetHeight"/>: about four
        /// seconds on the reference node at the worst. Each body counts once for each of the reads it gets in validation and
        /// apply (LedgerIntegrityRules.CarriedBodyReads, four; from <see cref="ContractTextReadCountHeight"/> two for one that
        /// is no vault's, CarriedOtherBodyReads), so the bound is on the reading the block costs, not one read of
        /// it. The largest block in the census of the chains (testnet to 108,753, mainnet to 923) held 228,532 units read
        /// once (914,128 counted); a typical NFT mint is 20,000 to 120,000 read once, the node's largest template about
        /// 1,600,000 (6,400,000 counted).
        /// </summary>
        public static long MaxBlockContractReadWork = 12_000_000;
        /// <summary>
        /// From this height a bridge lock on a watched vault is not reopened below the vault's smallest position
        /// (BtcVaultLedger.MinPositionBtc) one per give-back when an exit gives back what it drew (VBTCBridgeLockState.RestoreUnlocks):
        /// an exit's give-backs on a vault that would each leave their lock with at least a satoshi and less than that are added
        /// up and given to locks of the vault in turn, each up to what it has drawn, so at most one lock per exit and vault is
        /// left below the minimum; and a give-back that finds less drawn on its lock than it returns passes the rest to the
        /// vault's other locks instead of being clamped at zero. Below it each lock is reopened with its own remainder, as before.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long BridgeGiveBackMinimumHeight = long.MaxValue;
        public const long BridgeGiveBackMinimumTestnetHeight = 420_700L;
        /// <summary>
        /// From this block a Bitcoin report signer without a working own Bitcoin node (BtcNodeRpc) asks nobody which blocks are
        /// valid and signs no report (Bitcoin.Attestation.Net.BtcOwnNode); before it, it is warned and asks the public explorers.
        /// Signer behaviour, not a rule of the chain: no block or transaction means anything else from it. A height so that every
        /// validator switches at once, set per release. long.MaxValue on every network: not yet required.
        /// </summary>
        public static long BtcOwnNodeRequiredHeight = long.MaxValue;
        public const long BtcOwnNodeRequiredTestnetHeight = long.MaxValue;
        /// <summary>
        /// From this height two vault rules agree with the rules that judge what they produce. A stranded retired key's coins
        /// stop the vault's bridge locks, and are counted for the sweep fees kept back from its owner, only when a sweep could
        /// move them (BtcCanonicalWithdrawal.MovableSweeps): below it a coin of 576 to 2,085 sats left alone under a key, which
        /// no sweep can take, stopped the vault's locks for good. And a re-key after the 80% step must give the vault a key with
        /// more room than its current one (BtcVaultKeys.SteppedKeyImproves): below it a stepped key could be due again
        /// at once, and the vault re-keyed and swept every three days.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SweepAndStepAgreeHeight = long.MaxValue;
        public const long SweepAndStepAgreeTestnetHeight = 420_700L;
        /// <summary>
        /// How long a stalled report must have stood on an unmoved attested state before a change point counts an attestation
        /// outage (two signer epochs): time for every honest seat's heartbeat to carry its endorsement.
        /// </summary>
        public static long AttestationOutageBlocks = 1_200L;
        /// <summary>
        /// From this height every entry a sale completion (Sale_Complete() or M_Sale_Complete()) carries is a sale payment:
        /// an NFT_SALE transaction whose Data names a sale completion, as every wallet writes them
        /// (LedgerIntegrityRules.SaleEntriesArePayments). Below it the entries' type and Data are not judged.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long SaleEntriesPaymentsOnlyHeight = long.MaxValue;
        public const long SaleEntriesPaymentsOnlyTestnetHeight = 420_700L;
        /// <summary>
        /// From this height the royalty and evolving rules on a rewrite (LedgerIntegrityRules.RoyaltyUnchangedByRewrite,
        /// EvolutionNeedsAnEvolvingContract) and the vault rules on a rewrite (VaultCodeUnchanged,
        /// VaultNotCreatedByRewrite) judge only the transaction types whose contract call VerifyTX's function dispatch
        /// checks. Another type naming a rewrite is either applied as nothing (a plain payment's Data) or refused by its
        /// own rules (a vault creation that is not a Mint()). Below it the royalty and vault rules judge every type. A
        /// loosening rule for those other types: a node without it refuses a block carrying one that those rules would
        /// refuse. Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in
        /// GlobalsNetworkHeights.
        /// </summary>
        public static long RewriteRuleTypesHeight = long.MaxValue;
        public const long RewriteRuleTypesTestnetHeight = 420_700L;
        /// From this height the outputs one Bitcoin transaction pays to a vault count as made by the vault only up to the value
        /// of that vault's coins it spent, outputs in their order (BtcAttestApply.VaultMadeOutputs). An output past that is
        /// Bitcoin from outside, judged as a deposit: its block's depth, and backing only under the vault's current key. Below
        /// it every output of a transaction that spent one of the vault's coins was made by the vault, and backed in full when
        /// those coins did: holders of a retired key could add their own Bitcoin to a vault output and have it all credited.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long VaultMadeWithinInputsHeight = long.MaxValue;
        public const long VaultMadeWithinInputsTestnetHeight = 420_700L;
        /// <summary>
        /// From this height an exit to VFX of at least the smallest position is refunded when no pool unlock can pay it
        /// because of the vaults' minimums: the locks hold enough for a plan that ignores them, but the planner, run on the
        /// committed locks for the burn's destination, finds no plan that keeps each vault's share and each lock's
        /// remainder at its minimum (BridgePoolUnlockService.UnlockBlockedByMinimums). The refund names the destination,
        /// and validators make the same check. Below it only an exit below the smallest position was refunded so, and a
        /// larger one no plan could pay was left burned. A node without it refuses a block carrying such a refund.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long UnplannableBurnRefundHeight = long.MaxValue;
        public const long UnplannableBurnRefundTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a private transaction authorized by its proof (an unshield or a private transfer) names at most
        /// PrivateTransactionValidatorService.MaxContractsNamed contracts in its Data, counted before any of them is looked up
        /// (TransactionValidatorService.JudgeTX). Its proof is checked last, after the lookups, so nothing else bounds them but
        /// its Data cap. An honest one names one at most: the pool it spends from. Below it the count is not judged.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long PrivateTxContractsNamedHeight = long.MaxValue;
        public const long PrivateTxContractsNamedTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a single-contract vBTC withdrawal request is judged by the contract's active-request gate and the
        /// requester's repeat cooldown at the height of the block that carries it (tip + 1 at admission and in the wallet's
        /// checks), as a multi-contract request already is in a block; a multi-contract request's admission and the wallet's
        /// checks move from the tip to tip + 1 with it. Below it a single request is judged at the height before
        /// its block's, which is the tip a node had when it judged that block live, so a replay or a resync gives the verdict
        /// the block got live whatever this node's tip is then. Both gates run only below VbtcWithdrawalConcurrencyHeight.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long WithdrawalGateBlockHeightHeight = long.MaxValue;
        public const long WithdrawalGateBlockHeightTestnetHeight = 420_700L;
        /// <summary>
        /// From this checkpoint height a checkpoint's state commitment (Services.CheckpointCommitment) leaves out a row's field
        /// when it holds the value its class gives it, which is also the value a row without the field is read back as. Below it
        /// rows are hashed as stored, so a row written before a field existed (lacking it) and the same row written by a node
        /// that replayed the chain (holding the field at that value) commit to different values on the same chain. A node
        /// without this rule computes different commitments from the height, so every finality voter must run it before the
        /// height is set. Unset (long.MaxValue) on mainnet until the release that activates it. On testnet it starts with
        /// finality votes, so no checkpoint there is ever committed under the old rule.
        /// </summary>
        public static long CommitmentDefaultFieldsHeight = long.MaxValue;
        public const long CommitmentDefaultFieldsTestnetHeight = FinalityVoteTestnetHeight;
        // END ChainSecurity v2 report rules

        /// <summary>
        /// From this height the bridge locks of one block name distinct lock ids, compared as the lock store compares them
        /// (BridgeIntraBlockGuard): a lock is stored under its id, and VerifyTX refuses an id only once a block has stored it,
        /// so two locks of one id in one block both passed, and the second was applied as a success that stored and debited
        /// nothing. Below it a block's locks are judged one by one as before. A node without the rule accepts a block with two
        /// such locks that a node with it refuses, so every producer upgrades before the height is set.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long BridgeLockIdClaimHeight = long.MaxValue;
        public const long BridgeLockIdClaimTestnetHeight = 420_700L;
        /// <summary>
        /// From this height a VBTC_V2_TRANSFER carries at most VBTCService.MaxMultiTransferInputs entries in its "Inputs",
        /// whatever its function (TransactionValidatorService.EntryLimitRefusal): the holder limit reads the inputs of a
        /// single-contract transfer too and looks up the vault of each, and only the multi-contract function was capped.
        /// A single-contract transfer the wallet builds carries none. A node without the rule accepts a block with such a
        /// transfer that a node with it refuses, so every producer upgrades before the height is set.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long TransferInputsCapHeight = long.MaxValue;
        public const long TransferInputsCapTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a shield names at most PrivateTransactionValidatorService.MaxContractsNamed contracts in its
        /// Data, counted before any is looked up (TransactionValidatorService.VerifyTX), as an unshield or private transfer
        /// does from PrivateTxContractsNamedHeight: the rules before the shield's own validator look up each contract its
        /// data names. An honest shield names one at most. A node without the rule accepts a block with such a shield that a
        /// node with it refuses, so every producer upgrades before the height is set.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long ShieldContractsNamedHeight = long.MaxValue;
        public const long ShieldContractsNamedTestnetHeight = 420_700L;

        /// <summary>
        /// From this height an unshield or private transfer carries no more transfer inputs than MaxMultiTransferInputs, and
        /// the contracts it names are counted whatever the value of each contract field (a number too) against
        /// PrivateTransactionValidatorService.MaxContractsNamed, both before any is looked up (TransactionValidatorService.
        /// VerifyTX): the holder limit reads a transfer's inputs from such a transaction's data and looks up the vault of
        /// each, and the count from PrivateTxContractsNamedHeight passed over a field whose value is not a string. An honest
        /// one carries no inputs and names one contract at most. A node without the rule accepts a block with such a
        /// transaction that a node with it refuses, so every producer upgrades before the height is set.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long PrivateTxEntryLimitsHeight = long.MaxValue;
        public const long PrivateTxEntryLimitsTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a block's transaction that is neither private nor an attestation names no more contracts in its
        /// Data than its kind does when a wallet or caster makes it (TransactionValidatorService.ContractsNamedRefusal),
        /// counted whatever the value of each contract field, before any is looked up (TransactionValidatorService.VerifyTX):
        /// the exactness rule (LedgerIntegrityRules.ContractUids) looks up each one before the sender's nonce and balance are
        /// checked. Admission, raw submission and the block builder judge the count at every height (choices of this node). A
        /// node without the rule accepts a block with such a transaction that a node with it refuses, so every producer
        /// upgrades before the height is set.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long TransparentContractsNamedHeight = long.MaxValue;
        public const long TransparentContractsNamedTestnetHeight = 420_700L;

        /// <summary>
        /// From this height a block's transaction is read only for the fields its type gives meaning to: a contract creation
        /// (Mint(), TokenDeploy()) is read only from the types whose Data state application runs as a contract call
        /// (LedgerIntegrityRules.CreatedContractUid), and a bridge refund, unlock, pool unlock or exit that names a lock it
        /// does not draw on is refused in a block (BridgeIntraBlockGuard.TryRegister). A node without the rule refuses a
        /// block with two transactions of other types carrying the same creation fields, and accepts a block with a bridge
        /// transaction naming a lock it does not draw on, so every node upgrades before the height is set. Set at or above
        /// Globals.CanonicalReadsHeight: the bridge rule reads Data as TryRegister read it, and below that height it reads a
        /// date-shaped value in the node's time zone.
        /// Unset (long.MaxValue) on mainnet and testnet until the release that activates it.
        /// </summary>
        public static long TypeDefinedFieldsHeight = long.MaxValue;
        public const long TypeDefinedFieldsTestnetHeight = long.MaxValue;

        /// <summary>Blocks between checkpoints: about ten minutes, so a withdrawal waits 13 to 23 minutes for its request to be final.</summary>
        public static long FinalityEpochBlocks = FinalityEpochStandardBlocks;
        public const long FinalityEpochStandardBlocks = 50L;
        /// <summary>A seat votes for a checkpoint once this many blocks are on it: past the automatic reorg bound and the sync slack.</summary>
        public const int FinalityVoteDelayBlocks = VerifiedXCore.Utilities.ForkChoiceUtility.MAX_REORG_DEPTH + 2;
        /// <summary>Votes one finality transaction carries, and its data's size cap.</summary>
        public const int FinalityVotesPerTx = 64;
        public const int FinalityTxMaxChars = 32_768;
        /// <summary>Epochs a node keeps the votes it receives: the proof a censoring committee is replaced on.</summary>
        public const int FinalityVoteKeepEpochs = 6;
        /// <summary>Epochs with no new justified checkpoint, votes for one held, or with no new final one, votes held back meanwhile, before electors may replace the committee.</summary>
        public const int FinalityCensorshipEpochs = 6;
        /// <summary>Epochs finality must have stalled before seats with no vote counted are suspended at the next change point.</summary>
        public const int FinalityOutageEpochs = 24;

        /// <summary>
        /// Checkpoints a release pins (Services.Finality.RollbackRefusal): the one path that can supersede a final checkpoint,
        /// used only to correct a finalized mistake, published with the release. Empty on every network; the network's list
        /// is set when its heights are applied.
        /// </summary>
        public static List<Services.PinnedCheckpoint> PinnedCheckpoints = new();
        public static readonly List<Services.PinnedCheckpoint> PinnedCheckpointsMainnet = new();
        public static readonly List<Services.PinnedCheckpoint> PinnedCheckpointsTestnet = new();

        /// <summary>
        /// Recent final checkpoints each release carries (Services.Finality.CheckpointPinRefusal): from
        /// <see cref="FinalityEnforceHeight"/> a chain without these blocks is not this network's. Empty until a release
        /// sets one; the network's list is set when its heights are applied.
        /// </summary>
        public static List<Services.CheckpointPin> CheckpointPins = new();
        public static readonly List<Services.CheckpointPin> CheckpointPinsMainnet = new();
        public static readonly List<Services.CheckpointPin> CheckpointPinsTestnet = new();

        /// <summary>
        /// From this height the Base contract's validator list is the seats and a mint is signed in the V6 form. Set on a
        /// network once the V6 contract is deployed there. Never before <see cref="SeatRolesHeight"/>.
        /// </summary>
        public static long BaseBridgeV6Height = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long BaseBridgeV6TestnetHeight = 420_700L;
        /// <summary>
        /// This node has sent its validator's exit and must not announce itself again: the heartbeat loop re-announces a
        /// validator the registry shows as inactive, which would undo the exit and, under the bond, resume the lock.
        /// Cleared when validating is started again: at once, or once that exit no longer waits to be mined when it still does
        /// (ValidatorService.KeepsQuietAfterExit).
        /// </summary>
        public static bool ValidatorExitSent = false;
        /// <summary>Validating was started again after the exit <see cref="ValidatorExitSent"/> tells of.</summary>
        public static bool ValidatorStartedAfterExit = false;

        /// <summary>
        /// Item 5: the "manual" bid-signature bypass is honoured only for M_Sale_Start() (the validator set it for that
        /// function but tested the string, so a plain Sale_Start() carrying "manual" skipped the bid signature and named
        /// any address as the buyer; that address's own wallet then auto-signed the completion from its balance). The
        /// wallet-side guard - auto-complete only against a bid this wallet placed - is ungated. No Sale_Start on
        /// mainnet carries "manual" (history scan 2026-10-08).
        /// </summary>
        public static long SaleStartBidRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// From this height each payment of an NFT sale completion covers its own share of the listed price: the seller
        /// is paid at least the price less the contract's royalty, the royalty payee at least the royalty, and the
        /// completion carries no entry beyond those payments. The royalty is the contract's RoyaltyAmount read as a
        /// rate of the price, as validation has always read it, whatever its RoyaltyType.
        /// A tightening rule: a node without it accepts every block a node with it does.
        /// Unset (long.MaxValue) on both networks until the release that activates it.
        /// </summary>
        public static long SalePaymentSharesHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long SalePaymentSharesTestnetHeight = 205_615L;
        /// <summary>
        /// How far below its share a sale payment may fall under SalePaymentSharesHeight. Wallets that compute the
        /// royalty split in binary floating point are off by far less than this.
        /// </summary>
        public const decimal SalePaymentShareTolerance = 0.000001M;

        /// <summary>
        /// From this height a bridge transaction's vote list (unlock, pool unlock, exit to Bitcoin) is refused in a block
        /// when a committee caster has more than one vote to check in it, as it already is at admission. A list then
        /// costs at most one signature check a committee member. The lists casters build hold one vote a caster.
        /// A tightening rule: a node without it accepts every block a node with it does.
        /// Unset (long.MaxValue) on both networks until the release that activates it.
        /// </summary>
        public static long BridgeVoteOncePerCasterHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long BridgeVoteOncePerCasterTestnetHeight = 205_615L;

        /// <summary>
        /// From this height a bridge exit to Bitcoin (VBTC_V2_BRIDGE_EXIT_TO_BTC) that carries allocations is refused in
        /// a block unless it also carries TotalAmount and TotalAmountSats, as it already is at admission: the exit's record
        /// and its locks' draws are written from those two alone, so an exit that is accepted is one that is recorded. The
        /// exits casters build carry both. A tightening rule: a node without it accepts every block a node with it does.
        /// Unset (long.MaxValue) on both networks until the release that activates it.
        /// </summary>
        public static long BridgeExitCarriesTotalsHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long BridgeExitCarriesTotalsTestnetHeight = 205_615L;

        /// <summary>
        /// From this height the committee votes a pool unlock or a bridge exit to Bitcoin carries count only for the caster
        /// they elected and only for the attempt they were given for. Each counted vote carries the handler its caster
        /// agreed to, signed by that caster (the confirmation's handler signature), and that handler is the transaction's
        /// sender. Each counted vote is timestamped no earlier than BridgeCasterConsensus.VoteMaxAgeSeconds before the
        /// block and no later than the block's allowance for clock skew, and, when the burn has an earlier exit that
        /// failed, after the latest time the block that holds that exit allowed a vote to be stamped. At admission the
        /// same rules are judged against this node's clock with a margin (BridgeCasterConsensus.AttemptFor). The vote
        /// message itself is unchanged.
        /// Unset (long.MaxValue) on both networks until the release that activates it.
        /// </summary>
        public static long BridgeVotesBoundToAttemptHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long BridgeVotesBoundToAttemptTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a transaction's Amount and Fee each have one accepted spelling, the shortest decimal with at
        /// least one digit after the point ("1.0", "1.5", "0.00002", "0.0"), on admission and in blocks
        /// (LedgerIntegrityRules.CanonicalAmountAndFee), and its carried hash is the hash of the values it carries, with no
        /// re-spelling of a whole or zero Amount (TransactionValidatorService.StandardHashMatches). The hash covers how
        /// the two are written, so one transaction then has one spelling and one hash. Wallets send the canonical
        /// spelling before the height: it is accepted at every height.
        /// Unset (long.MaxValue) on mainnet until the release that activates it; testnet from ReleaseRulesTestnetHeight.
        /// </summary>
        public static long CanonicalInputHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long CanonicalInputTestnetHeight = ReleaseRulesTestnetHeight;

        /// <summary>
        /// Item 6: a vBTC withdrawal REQUEST may not reuse a (requester, UniqueId, contract) key under which a request was
        /// already mined. The holder chooses UniqueId, nothing in consensus read it, and the row store's save matched on
        /// that key and kept the old row's Amount and destination: a dust request with an old UniqueId reopened a
        /// completed withdrawal at its old amount (cancel refunded it; FROST would pay it again) and erased the old
        /// Completed row's owner add-back. From this height the request is refused and a mined row is never overwritten
        /// by a later request. No reuse exists on mainnet (history scan 2026-10-08: 17 requests).
        /// </summary>
        public static long WithdrawalUniqueIdRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// Item 9: a contract's Royalty feature (present or not, amount, pay-to) cannot be changed by Update(),
        /// Transfer(), Evolve(), Devolve() or ChangeEvolveStateSpecific(). Evolve()/Devolve() check only not-locked,
        /// sender == minter and recipient == owner and then overwrite the body, and the next sale reads the royalty
        /// from the current body, so the original minter could rewrite a sold NFT to a 99.99% royalty to itself whenever
        /// it was unlocked. No such rewrite exists on mainnet (history scan 2026-10-08).
        /// </summary>
        public static long RoyaltyRewriteRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// Item 10 (owner decision 2026-10-08: refuse rather than build the deferral): a reserve (xRBX) account cannot
        /// send or burn fungible tokens. FTKN_TX was whitelisted for reserves and got a Pending row and unlock time, but
        /// the token apply moved the balance at once and neither CallBack() nor Recover() touches token accounts, so a
        /// stolen vault key could empty a reserve's tokens with no 24h window and no recovery. No FTKN_TX from a reserve
        /// exists on mainnet (history scan 2026-10-08).
        /// </summary>
        public static long ReserveTokenRulesHeight = FundLossAuditHeight;

        /// <summary>
        /// Item 1 (burn, owner decision 2026-10-08): at exactly this block, before its transactions apply, each address in
        /// ForgedVfxBurns loses the VFX it received from nothing - the four forged unshields of 2026-09-08 paid
        /// 100,033 VFX plus fees to one address, which still holds about 100,028 (5 went to a reserve registration).
        /// The burn takes min(balance, listed amount), so the balance never goes below zero and a re-apply of the block
        /// after a state restore burns the same amount once. Nothing is credited anywhere: the supply shrinks.
        /// Same height as the freeze (shared FundLossAuditHeight); mainnet only (Program.cs clears it on testnet).
        /// </summary>
        public static long ForgedVfxBurnHeight = FundLossAuditHeight;

        /// <summary>
        /// Item 1 (stage 2): the proof-rules epoch of the shielded pool (PrivacyEpoch). At exactly this block every
        /// shielded pool is reset and the circuit-compatible tree starts (leaf 0 = the public dummy note); no private
        /// transaction is valid in that block. From the next block a ZK-authorized private transaction must carry a PLONK
        /// proof that verifies against VFXPI1 version-2 public inputs rebuilt from its own fields, and a node whose native
        /// library cannot verify (no VXPLNK06 params, or a library without the v2 owner-bound circuits) refuses it (fail closed).
        /// Notes shielded before the height can never be proven and are abandoned (owner decision: test funds, ~4.1 VFX).
        /// Mainnet: LedgerRulesBatchHeight (set 2026-10-24 with that batch); above the tip when every validator runs it.
        /// Release rule: a later params file or native library that changes what a proof verifies against ships with its own
        /// activation height, and nodes keep the prior params to judge blocks below it.
        /// </summary>
        public static long PrivateTxProofRulesHeight = LedgerRulesBatchHeight;

        /// <summary>
        /// From this height a private transaction's proofs are judged under the PLONK library's current rules
        /// (<c>plonk_verify2</c>), the ones its provers follow; below it under the original rules (<c>plonk_verify</c>), as
        /// they were judged when mined. The current rules also use the circuits whose hashes fix their capacity element
        /// (keys compiled from the pinned params at load). Until the height this node admits no private transaction carrying a proof: its
        /// wallet's proofs pass only the current rules, which blocks below the height do not apply. Set to the tip at
        /// release. Testnet value in GlobalsNetworkHeights.
        /// </summary>
        public static long PlonkCurrentRulesHeight = long.MaxValue;
        public const long PlonkCurrentRulesTestnetHeight = 205_615L;

        /// <summary>
        /// From this height a private transaction's proofs are judged under the PLONK library's key-bound rules
        /// (<c>plonk_verify3</c>): every Fiat-Shamir challenge depends on the whole verifier key the proof is checked
        /// against, lookup selector and tables included. Below it under the rules of <see cref="PlonkCurrentRulesHeight"/>.
        /// The wallet proves under the rules of the block it would mine into. Set to the tip at release. Testnet value in
        /// GlobalsNetworkHeights.
        /// </summary>
        public static long PlonkKeyBoundRulesHeight = long.MaxValue;
        public const long PlonkKeyBoundRulesTestnetHeight = 261_100L;

        /// <summary>
        /// From this height a transaction's Data is read by one strict reader, Utilities.ConsensusData: a name used twice
        /// or in two spellings, a comment, trailing content, a number a decimal cannot hold exactly and any syntax outside
        /// RFC 8259 are refused, decimals are never read through double and strings are never read as dates. A
        /// non-private transaction whose Data is a JSON object or array the reader refuses is refused on admission and in
        /// a block, and the dispatchers and the rules that read a contract call, a token call or a vBTC transfer read it
        /// with that reader, in validation and in state application alike. Below the height Data is read as before.
        /// Unset (long.MaxValue) on mainnet until the release that activates it; testnet from ReleaseRulesTestnetHeight.
        /// </summary>
        public static long StrictDataReaderHeight = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long StrictDataReaderTestnetHeight = ReleaseRulesTestnetHeight;

        public static Dictionary<string, decimal> ForgedVfxBurns = new(StringComparer.Ordinal)
        {
            ["RB3eeBH258arkuePCJf5NMVMSaUyhyy9g6"] = 100_033.000012M,
        };

        /// <summary>
        /// Item 1 (freeze, owner decision 2026-10-08): from this height no transaction may be sent from an address in
        /// FrozenAddresses. The one entry received 100,033 VFX through the forged unshields of 2026-09-08 (blocks up to
        /// 7,257,080) and still holds about 100,028; whether to burn that balance is a separate decision. Receiving stays
        /// open. Checked at admission (tip + 1) and in block validation (the block's height), so replay below the height
        /// is unchanged.
        /// </summary>
        public static long AddressFreezeHeight = FundLossAuditHeight;

        // ── Bitcoin facts in consensus (docs/PLAN-vBTC-Bitcoin-Attestation.md). Heights and checkpoints set 2026-10-13
        //    (the mainnet values are set again when the release goes to mainnet). ──────────────────────────────────────

        /// <summary>
        /// H0, observation: validators watch Bitcoin blocks and build reports locally; nothing is sent. Needs no
        /// coordination, so it is set at the tip of 2026-10-13: a validator starts watching as soon as it runs this
        /// build, which leaves the days before H1 to compare Bitcoin tips between validators. Mainnet value; testnet in
        /// Program.cs (<see cref="BitcoinAttestationObserveTestnetHeight"/>).
        /// </summary>
        public static long BitcoinAttestationObserveHeight = 7_496_000L;
        /// <summary>
        /// The three attestation heights on testnet (applied in GlobalsNetworkHeights), set 2026-10-22 for the reset to
        /// genesis. Observation at 300, which is also the bond grandfather height: validators active there are aged at
        /// the first look. Recording at 400 (with the fund-loss rules). Enforcement one block later, at 401: a vault made
        /// before recording is unwatched and frozen from there, and no older vaults exist on the new chain.
        /// </summary>
        public const long BitcoinAttestationObserveTestnetHeight = 300L;
        public const long BitcoinAttestationRecordTestnetHeight = FundLossAuditTestnetHeight;
        public const long BitcoinAttestationTestnetHeight = 401L;
        /// <summary>
        /// H1, recording: the Bitcoin report and rewind transactions are accepted and applied, and a vault created from
        /// this height on is watched: its deposit script is in state, its owner's balance is its attested coins, and its
        /// withdrawals and bridge exits follow pin / settle / void (with the requester's fee bump). Vaults created before
        /// this height keep the earlier rules until H2. The new types are a hard fork for a node that does not know
        /// them, so this must be above the height at which every validator and caster runs this release. It is also the
        /// height from which a peer must be on this major version (<see cref="MinimumPeerMajorVersion"/>). Set 2026-10-13
        /// to the fund-loss audit height (tip plus three days): one release, one fork point.
        /// </summary>
        public static long BitcoinAttestationRecordHeight = FundLossAuditHeight;
        /// <summary>
        /// H2, enforcement: vaults created before H1 are frozen (nothing debits a balance on them, and no bridge exit or
        /// unlock draws on their locks), and the transactions only the earlier way of working needs (withdrawal
        /// completion, cancellation vote, bridge exit completion) are refused for every vault. The time between H1 and
        /// H2 is for moving to a new vault: two weeks on mainnet, three days on testnet (plan 8.4). H1 plus two weeks at
        /// ~6,400 blocks/day; it follows H1, which is not set on mainnet yet.
        /// </summary>
        public static long BitcoinAttestationHeight = FundLossAuditHeight + 90_000L;

        /// <summary>The major version peers were required to run before this release.</summary>
        public const int PriorMajorVer = 8;

        /// <summary>
        /// On a network without <see cref="SlashableMessageV2Height"/> (mainnet until its V2 release), the height from which
        /// peers must run <see cref="MajorVer"/>; below it a peer on <see cref="PriorMajorVer"/> is still accepted, so the
        /// network can take this release one node at a time. Mainnet's is set on release day, from its tip; the networks
        /// with the V2 height are gated by it instead (<see cref="MinimumPeerMajorVersion"/>).
        /// </summary>
        public static long MajorVerHeight = long.MaxValue;

        /// <summary>
        /// The lowest major version a peer may run at <paramref name="height"/>. A node on <see cref="MajorVer"/> used to
        /// refuse every peer on a lower major version at once, which cut a newly upgraded node off from a network still
        /// on the previous release and made a one-node-at-a-time upgrade impossible. The two releases agree on every
        /// rule until H1 (<see cref="BitcoinAttestationRecordHeight"/>), so until then a peer on the previous major
        /// version is accepted; from H1 a node that has not upgraded cannot follow the chain and is refused.
        /// </summary>
        public static int MinimumPeerMajorVersion(long height)
        {
            var required = height >= Math.Min(BitcoinAttestationRecordHeight, ValidatorBondHeight) ? MajorVer : Math.Min(MajorVer, PriorMajorVer); // the bonds start one block before H1: the two releases part there
            // Per network: a release that sets the V2 height on one network leaves another's gate as it was. A network
            // without it takes this release's peers from MajorVerHeight, and the previous release's until then.
            if (SlashableMessageV2MajorVer <= 0 || SlashableMessageV2Height == long.MaxValue)
                return height >= MajorVerHeight ? required : Math.Min(required, PriorMajorVer);
            // Two builds of one major version would disagree on the V2 messages, so the release that sets
            // SlashableMessageV2Height raises the major version: its peers are on it from that height, and on the one
            // before it below that height, so the network can upgrade one node at a time.
            return height >= SlashableMessageV2Height
                ? Math.Max(required, SlashableMessageV2MajorVer)
                : Math.Min(required, SlashableMessageV2MajorVer - 1);
        }

        /// <summary>
        /// The major version of the release that sets <see cref="SlashableMessageV2Height"/> on a network: peers must run
        /// it from that height (<see cref="MinimumPeerMajorVersion"/>). 0 until that release; set with the height.
        /// </summary>
        public static int SlashableMessageV2MajorVer = 0;
        /// <summary>The major version of the release that sets the V2 height on the live testnet (GlobalsNetworkHeights).</summary>
        public const int SlashableMessageV2MajorVerTestnet = 11;

        /// <summary>
        /// Where this chain's view of Bitcoin starts on mainnet (plan section 8.1). Height of the LAST of the twelve
        /// checkpoint headers; it must be the first block of a difficulty interval (divisible by 2016). 0 = not set.
        /// </summary>
        public static long BitcoinCheckpointHeightMainnet = 969_696;
        /// <summary>
        /// The twelve consecutive Bitcoin mainnet headers ending at <see cref="BitcoinCheckpointHeightMainnet"/>, 80 bytes
        /// each in hex, oldest first, joined (whitespace and commas between them are ignored). Paste from any block
        /// explorer at release time; the node checks that they link and that each meets its own proof-of-work.
        /// </summary>
        /// Set 2026-10-13: blocks 969,685 to 969,696 (the last is 000000000000000000001e39df127cbab82a824ac43cfcdbf62e59f6a08b9f0b),
        /// read from mempool.space and checked against blockstream.info.
        public static string BitcoinCheckpointHeadersMainnet =
            "0080072018ca59a6dd2b6c0e46eb8acc7c6611b57321e5e0a86e010000000000000000004bea33bb33d1fdad8654b03f4004197eb6719c9f2cf7b7bb77bd3b529c96932a5a9cc06ac51e0217a560ec5e" +
            "004066219a8c00261cf0e47cb6e04c184202657330567bcdaed10100000000000000000020ff2db82f76d9fcea70a32806a47904803eb88ea51794caddc65feea6264383b8a0c06ac51e02178b4b1801" +
            "00e03325e3fe2966c165fe7c388c6f34f513b98afacc166a82cb01000000000000000000fe87c792df2d94d9ef3e97f747ed44197deb702189f0501700619a69e06e2ccbf8a1c06ac51e021779fa4b53" +
            "002000209999b8e41f68031ed9a3c5ed83b925676ee79b4c70c700000000000000000000c166b96edf8fee93cf1c642d4207df4dfd20b0cffac06d4cfd271e31e058009d20a5c06ac51e021701aa44ba" +
            "00c04724221f4345dd6fd6789765c108bd5eb6c6e5529be030ea01000000000000000000fb92a2327e4b1ade75cd2710fad18b27282631c21d5960bba3c79db9322865ebaca5c06ac51e02170718cec4" +
            "00200220e4677da8d41b97e25289487916a88d24f7047b1524ec0100000000000000000044a722d5cbd3bce2ec04e4c5c0c22a14d7e59a87b6fba21ff2a4836420f649518da6c06ac51e02176821e4df" +
            "00409d25c4e4f05f88b995ad34e15448671843c6dfbcc579745d000000000000000000005fa8eefb29ee6c0c0d42b9122c2d676d94e955300c4fe7da20d57e47c451489992a7c06ac51e0217769c8c23" +
            "00600a202fc787a2cd24f77224d9ece2e08f43156ff7e84201ac000000000000000000004fe5696d61bb207b0093a4f207a7be5af81fafcfdcf0769f67792ed132ff999cd9a8c06ac51e0217045b3479" +
            "00200520a3bdb538cf1c2d9a9cabc1d929fc6eedc87cd71e4ea6000000000000000000003c26a0f61d2c4070c41f4fd5813748ee836bb7c265e76f605092c5b5b6d478ee14abc06ac51e02178c205ba2" +
            "0020082039fa7abdc6f212da89c3a260148f33c60644b71b61710000000000000000000042359bc9481c2d090a7ec11d036b19df3eb0c852313bbc855c2305bd53cdff2a50abc06ac51e021700f0e9ae" +
            "00000038c8423e19b206b534b9ddfb365c407b6b05cc85f6301b000000000000000000003234e2a63c1c7d747fb8076515d0f46a8f1403b6f292291fa30d9e66380ad07e88abc06ac51e0217183e320e" +
            "00e00020ea7409145abed3693b6aa5e269dea055406e0962804301000000000000000000a8f40cc468f3aa4518fdc368e37fc7aff01eb12b293885f847517602a96e3a93d4abc06af01e021779d3a409";
        /// <summary>As <see cref="BitcoinCheckpointHeightMainnet"/>, for the VFX signet (the VFX testnet's Bitcoin).</summary>
        public static long BitcoinCheckpointHeightTestnet = 2_016;
        /// <summary>As <see cref="BitcoinCheckpointHeadersMainnet"/>, for the VFX signet.</summary>
        /// Set 2026-10-22: VFX signet blocks 2,005 to 2,016 (the last is 0000027cac5b1c96e3459b40b572662d7e9d2014336ef73362befaca43a9ba9a),
        /// read from the signer's bitcoind (manage.py signet_status in vfx-node-farm). Height 2,016 is the signet's first
        /// retarget, where the farm's catch-up mining ended; blocks are ten minutes apart from there on.
        public static string BitcoinCheckpointHeadersTestnet =
            "0000002099f97d53425a68a48cfa3e730cb54d0c649c40991145db6542de0bac1601000093bfead530fed3c8986d6af585f750695cecb21e3584919c59438ac077c7ee7c723dda6aae77031e364f1000" +
            "00000020d428476aba2bc2fa4b3b05557afc3f4ed9a43c524586271f3b1d6bf36a03000088624549173c2676841a9bfdf9107d555075fb866607cc13063c3871d0e27d6aca3fda6aae77031e199d5b00" +
            "0000002057152bf0f67c7f5b2a625783bc8a7d457644a2bdaf61762ca6be8d19eb00000057ce32cda9fa6d10f488bad2ae15dc5c37d22a254c42491c37bd76afa7fddab62242da6aae77031e3d790100" +
            "00000020cd700d6ee5af0368984e378734892603a307ba095421cc74838a751111030000f8c2520c61b82662fed075d2b43b6103691977797655bf937479779138f3b6597a44da6aae77031ef5964800" +
            "000000207c3aa9dfc63e28d750f305a682c4585b8030e06805d350e7b74d87964d01000046e0f5fef886b02bfaf6d01169545bcdf75145e32562c58766e6130d0db70407d246da6aae77031eec00d700" +
            "00000020d9d5723c063dc7b49c0e8a04c8d68af207df3abe3625df94b9b28c58630000000d437da8615a70dfa824e2d40a7e40bbe94276fdabf6008ecd1583c7d7aed5492a49da6aae77031ef63b1600" +
            "00000020bc39ad65f211c1b696e48c723c7e5e0b2fb1f7aa4cc4d572e9dd1dbc1e010000918227fa0b8608e1b51183800480516c7401f7fbbf4e345aba541435e1ac6745824bda6aae77031ef3ae6000" +
            "000000203224dccc8d2d4a7b5ff21d8895a0d1cbdb7ebbde5cf3f31aaea1209b76010000cc39ea73aef3b0b717ea8f5e591f97e2714d9f241f4e12ecd564b90873548b7ada4dda6aae77031e4c1fa300" +
            "00000020a7cd2537a5038d97cf9ec5d235e7a5222061256a58207a6bd506198adf010000a0b991beb23ccb55fa6d251f6c04d95bdce6588251d06d1e61496952b0711bb43250da6aae77031ec34da500" +
            "000000200462b4f4add7ca5ee13ce0825ae690abd78a23240368e9ec42be91e76e0200005309c5ba35428e159e44b7c987d92fc3f0c7821149c49e1a0ee6f85a101c903c8a52da6aae77031ecf043300" +
            "000000201f3dd59ff1b48d7bafc354e0edf5b6744bfb1b5712ea71da4c7ad2b72e020000ea2522ca833fa2a0f488ecce772157cfad3e5d0d5590d6de504d634a24837a1ee254da6aae77031ec24a5a00" +
            "000000201fdbedb23b6f5ae64a0f0c947d8c54c6d6748959e167b98cc0ed1e33c50000003ec29d5530eafe3f13e05d1edc07473247efd923920809fcbdb6603526a622363a57da6aae77031eeab41f00";
        public static readonly HashSet<string> FrozenAddresses = new(StringComparer.Ordinal)
        {
            "RB3eeBH258arkuePCJf5NMVMSaUyhyy9g6",
        };

        /// <summary>
        /// Base (vBTC.b) minting validator set = registered vBTC validators that are ALSO members of
        /// the caster committee. vBTC validator registration is a free self-transaction gated only
        /// by a wallet balance, so mirroring the raw registry onto the Base contract would let a
        /// Sybil reach the 2/3 mint threshold. The caster committee is the accountable set.
        /// </summary>
        public static bool BaseValidatorSetCastersOnly = true;

        /// <summary>
        /// The first epoch boundary (BaseSignerSetPolicy) at which validators keep the vBTCb contract's validator set in
        /// step with the registered vBTC validators: they sign an AddValidators / RemoveValidators that each computes for
        /// itself, and one of them submits it. Also needs the contract to read version 4 messages. Not a block rule: an
        /// older node just does not take part. Dark on mainnet until the release that follows the V3 to V4 upgrade.
        /// </summary>
        public static long BaseBridgeV4Height = long.MaxValue;
        /// <summary>The same height on testnet (GlobalsNetworkHeights): live as soon as the testnet contract is V4.</summary>
        public const long BaseBridgeV4TestnetHeight = 0;

        /// <summary>
        /// The first epoch boundary at which the vBTCb contract's casters follow the caster committee by
        /// BaseSignerSetPolicy.ComputeCastersContinuous (in after a day without a break, the whole change in one updateCasters)
        /// instead of one in and one out an epoch after two days. Not a block rule: a node on an older build computes the
        /// old change and does not co-sign the new one. Compared with the boundary, not the tip. Mainnet: set to
        /// BaseBridgeV4Height at release, so its contract starts on this rule.
        /// </summary>
        public static long BaseCasterCatchUpHeight = long.MaxValue;
        public static int BlockTime = 12000; //12 seconds
        public static int BlockTimeMin = 10000; //10 seconds
        public static int BlockTimeMax = 15000; //15 seconds

        // HAL-068 Fix: Transaction timestamp validation thresholds
        public const int MaxTxAgeSeconds = 3600; // 60 minutes - transactions older than this are rejected
        public const int MaxFutureSkewSeconds = 120; // 2 minutes - allows for clock skew tolerance

        // HAL-071 Fix: Mempool resource limits to prevent unbounded growth
        public const int MaxMempoolEntries = 10000; // Maximum number of transactions in mempool
        public const long MaxMempoolSizeBytes = 52428800; // 50 MB maximum mempool size
        public const decimal MinFeePerKB = 0.000003M; // Minimum fee per kilobyte to prevent spam
        public const int MempoolCleanupIntervalMinutes = 5; // How often to run mempool cleanup

        //public static long Validating
        public static long LastAdjudicateTime = 0;
        public static SemaphoreSlim BlocksDownloadSlim = new SemaphoreSlim(1, 1);
        public static SemaphoreSlim BlocksDownloadV2Slim = new SemaphoreSlim(1, 1);
        public static int WalletUnlockTime = 0;
        /// <summary>VX-18: highest Bitcoin fee rate (sat/vB) any local signing path will use. Config "MaxBtcFeeRateSatPerVb".</summary>
        public static long MaxBtcFeeRateSatPerVb = 2_000;
        public static int ChainCheckPointInterval = 0;
        public static int ChainCheckPointRetain = 0;
        public static int PasswordClearTime = 10;
        public static int NFTTimeout = 0;
        /// <summary>
        /// Whether request bodies on the FROST, validator API and Arbiter servers are judged by their shape before any
        /// route reads them (<see cref="VerifiedXCore.Utilities.BoundedJsonBodies"/>). On unless config.txt says
        /// <c>BoundRequestBodies=false</c>, which is there to turn the check off without a new build.
        /// </summary>
        public static bool BoundRequestBodies = true;
        public static int Port = 3338;
        public static int BeaconPort = 23338;
        public static int BeaconWebPort = 23339;
        //deprecate in v5.0.1 or greater
        public static int ADJPort = 3339;
        public static int ValPort = 3339;
        public static int SelfSTUNPort = 3340;
        public static int DSTClientPort = 3341;
        public static int ArbiterPort = 3342;
        public static int FrostValidatorPort = 7295;

        // S3C (Self-Custodial Smart Contracts)
        public static List<Bitcoin.Models.S3CEntry>? S3CPool = null;   // minting-node side (parsed from S3C= config)
        public static bool UseS3C => S3CPool != null && S3CPool.Count >= 3;
        public static bool IsS3CValidator = false;                     // validator side (S3CValidator=true)
        /// <summary>The operator this validator declares in its heartbeats and registration (ValidatorOperator=), shown in the security figures.</summary>
        public static string ValidatorOperator = "";
        /// <summary>
        /// The operator's own Bitcoin Core node (BtcNodeRpc=http://user:password@host:port), asked over JSON-RPC which blocks are
        /// on Bitcoin's valid main chain before this validator signs a report of them. Empty: the public explorers are asked.
        /// </summary>
        public static string BtcNodeRpc = "";
        public static bool S3CConfigInvalid = false;                   // S3C= present but failed validation → refuse mints (§2.1)
        public static int APIPort = 7292;
        public static int ValAPIPort = 7294;
        public static int APIPortSSL = 7777;
        public static int MajorVer = 11;
        public static int MinorVer = 0;
        public static int RevisionVer = 0;
        public static int BuildVer = 0;
        public static int SCVersion = 1;
        public static int ValidatorIssueCount = 0;
        public static bool ValidatorSending = true;
        public static bool ValidatorReceiving = true;
        public static bool ValidatorBalanceGood = true;
        public static List<string> ValidatorErrorMessages = new List<string>();
        public static long ValidatorLastBlockHeight = 0;
        public static string GitHubVersion = $"beta{MajorVer}.{MinorVer}.{RevisionVer}";
        public static string GitHubApiURL = "https://api.github.com/";
        public static string GitHubRBXRepoURL = "repos/VerifiedXBlockchain/VerifiedX-Core/releases/latest";
        public static string GitHubLatestReleaseVersion = "";
        public static ConcurrentDictionary<string, string> GitHubLatestReleaseAssetsDict = new ConcurrentDictionary<string, string>();
        public static bool UpToDate = true;
        public static string StartArguments = "";
        public static DateTime NewUpdateLastChecked = DateTime.UtcNow.AddHours(-2);
        public static SecureString? APIToken = null;
        public static int TimeSyncDiff = 0;
        public static DateTime TimeSyncLastDate = DateTime.Now;
        public static decimal StartMemory = 0;
        public static decimal CurrentMemory = 0;
        public static decimal ProjectedMemory = 0;
        public static long SystemMemory = 1;
        public static int TotalArbiterParties = 2; //change back to 5 after val fix
        public static int TotalArbiterThreshold = 2; //change back to 3 after val fix


        public static string Platform = "";
        public static string ValidatorAddress = "";
        public static string ValidatorPublicKey = "";
        public static string? WalletPassword = null;
        public static string? APIPassword = null;
        public static string? APICallURL = null;
        public static string ChainCheckpointLocation = "";
        public static string ConfigValidator = "";
        public static string ConfigValidatorName = "";
        public static string GenesisAddress = "RBdwbhyqwJCTnoNe1n7vTXPJqi5HKc6NTH";
        public static string CLIVersion = "";
        public static string? MotherAddress = null;
        public static string? CustomPath = null;
        public static string GenesisValidator = "";
        public static string ArbiterURI = "";
        public static List<Models.Arbiter> Arbiters = new List<Models.Arbiter>();
        public static string? ExplorerValDataLastSendResponseCode = null;

        public static bool Lock = true;
        public static bool AlwaysRequireWalletPassword = false;
        public static bool AlwaysRequireAPIPassword = false;
        public static bool StopConsoleOutput = false;
        public static bool StopValConsoleOutput = false;
        /// <summary>When true, caster diagnostic file log (casterlog.txt) and caster-scoped validator console lines are emitted. Default off; set CasterLog=true in config.txt or pass the casterlog CLI flag.</summary>
        public static bool CasterLogEnabled = false;
        public static int AdjudicateLock = 0;        
        public static Account AdjudicateAccount;
        public static PrivateKey AdjudicatePrivateKey;
        public static bool APICallURLLogging = false;
        public static bool ChainCheckPoint = false;
        public static bool PrintConsoleErrors = false;
        public static bool HDWallet = false;
        public static bool IsWalletEncrypted = false;
        public static bool AutoDownloadNFTAsset = false;
        public static bool IgnoreIncomingNFTs = false;
        public static bool ShowTrilliumOutput = false;
        public static bool ShowTrilliumDiagnosticBag = false;
        public static bool ConnectToMother = false;        
        public static bool InactiveNodeSendLock = false;
        public static bool IsCrafting = false;
        public static bool IsResyncing = false;
        public static bool TestURL = false;
        /// <summary>Set for the length of a rollback, restore or resync, and for good once the node is on its way out.</summary>
        public static bool StopAllTimers
        {
            get => _stopAllTimers || Services.NodeShutdown.Begun;
            set => _stopAllTimers = value;
        }
        private static volatile bool _stopAllTimers;
        public static bool DatabaseCorruptionDetected = false;
        public static bool RemoteCraftLock = false;
        public static bool IsChainSynced = false;
        /// <summary>Height at which the post-sync validator liveness sweep was run. PromoteBlockProducer ignores blocks below this height for new validator additions.</summary>
        public static long ValidatorListSyncedHeight = 0;
        /// <summary>Set to true after the post-sync liveness sweep completes. Gates PromoteBlockProducer and P2P gossip additions.</summary>
        public static bool ValidatorLivenessSweepComplete = false;
        public static bool OptionalLogging = false;
        public static bool AdjPoolCheckLock = false;
        public static bool GUI = false;
        public static bool RunUnsafeCode = false;
        public static bool GUIPasswordNeeded = false;
        public static bool TreisUpdating = false;
        public static bool DuplicateAdjIP = false;
        public static bool DuplicateAdjAddr = false;
        public static bool ExplorerValDataLastSendSuccess = false;
        public static bool LogAPI = false;
        public static bool RefuseToCallSeed = false;
        public static bool OpenAPI = false;
        public static bool NFTFilesReadyEPN = false; // nft files ready, encryption password needed
        public static bool NFTsDownloading = false;
        public static bool TimeInSync = true;
        public static bool TimeSyncError = false;
        public static bool BasicCLI = false;
        public static bool ShowSTUNMessagesInConsole = false;
        public static bool STUNServerRunning = false;
        public static bool MemoryOverload = false;
        public static bool SelfSTUNServer = false;
        public static bool LogMemory = false;
        public static bool BlockSeedCalls = false;
        public static bool UseV2BlockDownload = false;
        public static bool IsArbiter = false;
        public static bool IsBlockCaster = false;
        /// <summary>Environment.TickCount64 when a block was last committed (see BlockchainData.AddBlock). Used for caster stall detection.</summary>
        public static long LastBlockProducedTick { get; set; } = 0;
        public static bool IsWardenMonitoring = false;
        public static bool IsFrostValidator = false;
        public static bool IsValidatorPortOpen = false;
        public static bool IsValidatorAPIPortOpen = false;
        public static bool IsFROSTAPIPortOpen = false;
        public static bool FrostFFIAvailable = false;
        public static string FrostFFIVersion = "Unknown";
        public static string FrostFFICheckSummary = "";
        public static bool PortsOpened = false;

        /// <summary>Ethereum/Base address derived from this node's validator private key (empty if not a validator).</summary>
        public static string ValidatorBaseAddress { get; set; } = string.Empty;

        /// <summary>VBTCb proxy contract on Base (set from config). When set, bridge paths apply.</summary>
        public static string VBTCbContractAddress { get; set; } = string.Empty;

        /// <summary>When true, vBTC V2 tokens use only the built-in default logo; custom images
        /// and beacon upload/download are stepped over (code retained). Set false to restore.</summary>
        public static bool VBTCDefaultAssetOnly = true;

        /// <summary>Base (Ethereum) chain id: 84532 Sepolia when testnet, 8453 mainnet.</summary>
        public static long BaseEvmChainId => IsTestNet ? 84532L : 8453L;

        /// <summary>Active block casters (3–5). Used for adaptive majority on bridge exit consensus.</summary>
        public static int ActiveCasterCount { get; set; } = 3;

        // HAL-17 Fix: Configurable timeout values
        public static int SignalRShortTimeoutMs = 2000;
        public static int SignalRLongTimeoutMs = 6000;
        public static int BlockProcessingDelayMs = 2000;
        public static int NetworkOperationTimeoutMs = 1000;
        
        // HAL-19 Fix: DoS protection settings for block validation
        public static int MaxBlockSizeBytes = 10485760; // 10MB default
        
        public static CancellationToken CancelledToken;

        public static ConcurrentDictionary<string, long> MemBlocks = new ConcurrentDictionary<string, long>();
        public static ConcurrentDictionary<string, long> MemMutliTransfers = new ConcurrentDictionary<string, long>();
        public static ConcurrentDictionary<long, string> BlockHashes = new ConcurrentDictionary<long, string>();
        public static ConcurrentDictionary<string, NodeInfo> Nodes = new ConcurrentDictionary<string, NodeInfo>(); // IP Address
        public static ConcurrentDictionary<string, AdjBench> AdjBench = new ConcurrentDictionary<string, AdjBench>(); // IP Address:Key
        public static ConcurrentDictionary<string, Validators> InactiveValidators = new ConcurrentDictionary<string, Validators>(); // VFX address        
        //public static ConcurrentDictionary<string, string> Locators = new ConcurrentDictionary<string, string>(); // BeaconUID
        public static ConcurrentDictionary<string, Mother.Kids> MothersKids = new ConcurrentDictionary<string, Mother.Kids>(); //Mothers Children
        public static ConcurrentDictionary<string, HubCallerContext> MothersKidsContext = new ConcurrentDictionary<string, HubCallerContext>(); //Mothers Children
        public static ConcurrentDictionary<string, Beacons> Beacons = new ConcurrentDictionary<string, Beacons>();
        public static ConcurrentBag<string> RejectAssetExtensionTypes = new ConcurrentBag<string>();
        public static ConcurrentDictionary<string, BeaconNodeInfo> Beacon = new ConcurrentDictionary<string, BeaconNodeInfo>();
        public static ConcurrentQueue<int> BlockDiffQueue = new ConcurrentQueue<int>();
        public static ConcurrentDictionary<string, long> ActiveValidatorDict = new ConcurrentDictionary<string, long>();
        public static ConcurrentBag<StunServer> STUNServers = new ConcurrentBag<StunServer>();
        public static ConcurrentDictionary<string, BitcoinValShares> ArbiterValidatorShares = new ConcurrentDictionary<string, BitcoinValShares>();
        public static ConcurrentDictionary<string, (int failCount, long lastFailTime)> FailedBlockProducers = new ConcurrentDictionary<string, (int failCount, long lastFailTime)>();



        public static SecureString EncryptPassword = new SecureString();
        public static SecureString DecryptPassword = new SecureString();
        public static SecureString? MotherPassword = null;
        public static SecureString ArbiterEncryptPassword = new SecureString();

        public static IHttpClientFactory HttpClientFactory;

        public static List<string> ABL = new List<string>();

        public static DateTime ValidatorStartDate = DateTime.UtcNow;

        public static ConcurrentDictionary<string, long> FailedValidators = new ConcurrentDictionary<string, long>();
        public static int ElmahFileStore = 10000;
        public static string ReportedIP = "";
        public static bool ReportedIPManuallySet = false;

        #endregion

        #region P2P Client Variables

        public const int MaxPeers = 10;
        public const int MaxValPeers = 20;
        public const int MaxBlockCasterPeers = 4;
        public static int MaxBlockCasters = 5;

        /// <summary>How old the tip must be (seconds) before seed casters treat the chain as stopped and use bootstrap-only paths.</summary>
        public const int BootstrapChainStallThresholdSeconds = 120;

        /// <summary>
        /// Hardcoded seed caster addresses of this network. Only these nodes may enter <see cref="IsBootstrapMode"/> when the
        /// tip is stale; they also sign the genesis membership record and are the bridge's fallback committee. A custom
        /// testnet (Marigold) has its own list: it shares the 'x' prefix with the live testnet, and the fallback committee
        /// (BridgeCasterConsensus.SeedCommitteeForNetwork) tells the networks apart by prefix only, so one list holding both
        /// would raise each network's vote threshold above what its own three seeds can reach.
        /// </summary>
        public static HashSet<string> BootstrapCasterAddresses => IsCustomTestNet ? CustomTestNetBootstrapCasterAddresses : MainAndTestNetBootstrapCasterAddresses;

        /// <summary>Mainnet ('R') and live testnet ('x') seed casters.</summary>
        private static readonly HashSet<string> MainAndTestNetBootstrapCasterAddresses = new HashSet<string>(StringComparer.Ordinal)
        {
            "RK28ywrBfEXV5EuARn3etyVXMtcmywNxnM",
            "RFoKrASMr19mg8S71Lf1F2suzxahG5Yj4N",
            "RH9XAP3omXvk7P6Xe9fQ1C6nZQ1adJw2ZG",
            "xBRzJUZiXjE3hkrpzGYMSpYCHU1yPpu8cj",
            "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC",
            "xCkUC4rrh2AnfNf78D5Ps83pMywk5vrwpi",
        };

        /// <summary>Marigold (custom testnet) seed casters: the seeds in SeedNodeService.GetBootstrapSeedPeers for that network.</summary>
        private static readonly HashSet<string> CustomTestNetBootstrapCasterAddresses = new HashSet<string>(StringComparer.Ordinal)
        {
            "xBUKu45vK84qGGQymgpoeZ1n9dm461GDut",
            "xMpWeinpFRVLm6ChNEzYBReEcK1fHoonhc",
            "xTKHwN9T5fj8iKiVkuqTxhTiNZPYNBuJzV",
        };

        /// <summary>True if this node’s validating address is one of the seed casters.</summary>
        public static bool IsLocalBootstrapCaster =>
            !string.IsNullOrEmpty(ValidatorAddress) && BootstrapCasterAddresses.Contains(ValidatorAddress);

        /// <summary>No tip yet → treat as stopped (cold start). After <see cref="IsChainSynced"/>, tip older than <see cref="BootstrapChainStallThresholdSeconds"/> vs wall clock → network likely stopped (~10+ missed slots at 12s target).</summary>
        public static bool IsChainStalledForBootstrap
        {
            get
            {
                if (LastBlock == null || LastBlock.Height < 0)
                    return true;
                if (!IsChainSynced)
                    return false;
                var now = TimeUtil.GetTime();
                return now - LastBlock.Timestamp > BootstrapChainStallThresholdSeconds;
            }
        }

        /// <summary>Phase E: operator disaster-recovery override — lets a LONE seed bootstrap without
        /// 2-of-3 agreement. Default false; set ForceSoloBootstrap=true in config.txt only when the
        /// other seeds are unrecoverable. Bypassing agreement risks a fork if other seeds are alive.</summary>
        public static bool ForceSoloBootstrap = false;

        /// <summary>Wave 2 (/depart): set when a graceful departure is in progress — the casting
        /// loop stops entering rounds immediately and the node winds down toward shutdown.</summary>
        public static bool IsDeparting = false;

        /// <summary>Wave 5: state-driven producer readiness. False while this node is recovering
        /// (resync, fork recovery/reorg, snapshot restore, state probation, or unsynced) so
        /// casters exclude it from winner selection — no timers, clears itself when recovery
        /// completes. Round-retry + shared exclusion remain the backstop for mid-round failures.</summary>
        public static bool ProducerReady => ReadyButForProbation && !Services.BlockValidatorService.GetProbationStatus().Active;

        /// <summary>
        /// <see cref="ProducerReady"/> leaving the state probation aside. A node held back by that alone can serve a block, so
        /// casters take it when too many are on probation at once to pass them all over (ProofUtility.PassedOverOnProbation).
        /// One that judges no block until its state is repaired cannot.
        /// </summary>
        public static bool ReadyButForProbation =>
            !IsResyncing
            && IsChainSynced
            && !IsDeparting
            && !Utilities.ForkRecoveryUtility.IsRecoveryInProgress
            && !Utilities.SnapshotRestoreUtility.IsRestoreRunning
            && !Utilities.SnapshotRestoreUtility.StateDestroyedByFailedRestore
            // It judges no block while its withdrawal store is rebuilt or left unfinished.
            && !Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsRunning
            // STALL-RESOLVE: a node whose tip has not moved while the network is ahead is
            // stranded on a dead branch — casters must not select it as a winner.
            && !Services.ForkDetectionService.IsStalled
            && Services.StateTreiStatusService.SlashDigestOutvoted() == null
            && !Services.StateTreiStatusService.HeldForBurnRepair()
            && ProofVerifierReady;

        /// <summary>
        /// From the proof-rules height a node refuses every block with a private transaction until its PLONK verifier is
        /// loaded, so until then it is not ready to produce or cast. Always true below the height.
        /// </summary>
        public static bool ProofVerifierReady =>
            !Privacy.PrivacyEpoch.ProofRulesActive((LastBlock?.Height ?? 0) + 1)
            || Privacy.PlonkProofVerifier.VerifierAvailable()
                && Privacy.PlonkProofVerifier.RulesAvailable(Privacy.PlonkProofVerifier.RulesAt((LastBlock?.Height ?? 0) + 1));

        /// <summary>Legacy proofs, GET block fallback, optional cert skip, and seed peer injection apply only for seed casters when the tip looks stopped. Other nodes always use normal snapshot/signed paths and discovery.
        /// Phase E: additionally requires a signed ≥2-of-3 seed agreement (<see cref="Services.BootstrapCoordinationService.AgreementActive"/>) — bootstrap is never entered unilaterally.</summary>
        public static bool IsBootstrapMode => IsLocalBootstrapCaster && IsChainStalledForBootstrap && Services.BootstrapCoordinationService.AgreementActive;

        /// <summary>
        /// The height the validator-ratified emergency election goes live on mainnet (election signing and acceptance, the
        /// casters' stand-down, the fork-choice criteria and the record carried in a block: one height, so they are never
        /// live without each other). Until it casters probe and validators acknowledge, and no rule fires. It is set from
        /// the acknowledgement count casters report on Health, in a release that changes nothing else: a validator on an
        /// older build never acknowledges and still counts, so a caster standing down before enough validators upgraded
        /// would halt a healthy chain.
        /// </summary>
        public static long VreeActivationHeight = 7_681_800;
        /// <summary>The same height on testnet (GlobalsNetworkHeights).</summary>
        public const long VreeActivationTestnetHeight = 107_700;

        /// <summary>
        /// From this height a block may carry the membership records that take effect after it (Block.MembershipRun),
        /// covered by its hash, and the caster committee for a height is read from the chain instead of from the records
        /// this node happens to hold (MembershipChain). The chain's rules start at the first block at or after it that
        /// carries <see cref="MembershipAnchorRecordHash"/>. long.MaxValue: not active. This is the mainnet value; the
        /// testnets' are in GlobalsNetworkHeights.
        /// </summary>
        public static long MembershipChainHeight = long.MaxValue;

        /// <summary>
        /// The membership record the chain starts from (its RecordHash), the mainnet value; empty: the chain's rules never
        /// start. Pinned in the release that sets <see cref="MembershipChainHeight"/>, to a record that:
        /// <list type="bullet">
        /// <item>every node reports (valapi GetMembershipRecord: the same sequence and hash on every seed and on a sample of
        /// validators), so every producer can carry it;</item>
        /// <item>has been the head for days, so no sibling can still replace it;</item>
        /// <item>is not inside an elected committee's term: the chain reads no record below its anchor.</item>
        /// </list>
        /// Normally the head when the release is cut. Records signed after it are carried with it on the first block, so a
        /// rotation between the release and the height is not lost.
        /// </summary>
        public static string MembershipAnchorRecordHash = "";

        /// <summary>Blocks with Height &gt;= this require a valid <see cref="Models.Block.ConsensusCertificate"/>.
        /// Wave 6: armed automatically from the genesis membership record's EffectiveFromHeight
        /// (CasterMembershipStore.TryArmFromGenesis) — NOT hand-edited. long.MaxValue until a
        /// genesis record is minted at the coordinated restart, so historical blocks stay valid.</summary>
        public static long CertEnforceHeight = long.MaxValue;

        /// <summary>Strict consensus-compatibility version exchanged in the validator/blockcaster handshakes.
        /// Bump on ANY consensus-behavior change; peers with a different (or missing) value are refused
        /// consensus connections. Changes only with a coordinated network release.</summary>
        public static int ConsensusVersion = 1;

        // Wave 6: the restart boundary is no longer a compile-time constant. It is the genesis
        // membership record's EffectiveFromHeight — minted by the seeds at the coordinated
        // restart's bootstrap agreement and adopted by every node via the signed record chain.
        // CertEnforceHeight (above) is armed from it by CasterMembershipStore.TryArmFromGenesis.
        public static long LastProofBlockheight = 0;
        public static ConcurrentDictionary<string, int> ReportedIPs = new ConcurrentDictionary<string, int>();
        public static ConcurrentDictionary<string, Peers> BannedIPs;
        public static ConcurrentDictionary<string, int> SkipPeers = new ConcurrentDictionary<string, int>();
        public static ConcurrentDictionary<string, int> SkipValPeers = new ConcurrentDictionary<string, int>();
        public static ConcurrentDictionary<string, NetworkValidator> NetworkValidators = new ConcurrentDictionary<string, NetworkValidator>(); //key = vfx address
        /// <summary>FIX E: Unix timestamp until which P2P gossip should NOT re-add new validators.
        /// Set after fresh-startup clears stale NetworkValidators to prevent peers from immediately repopulating them.</summary>
        public static long GossipCooldownUntil = 0;
        public static ConcurrentDictionary<string, Peers> ValidatorPool = new ConcurrentDictionary<string, Peers>();
        public static ConcurrentDictionary<string, NodeInfo> ValidatorNodes = new ConcurrentDictionary<string, NodeInfo>(); //key = ipaddress
        public static ConcurrentDictionary<string, NodeInfo> BlockCasterNodes = new ConcurrentDictionary<string, NodeInfo>(); //key = ipaddress
        public static ConcurrentDictionary<long, Proof> WinningProofs = new ConcurrentDictionary<long, Proof>();
        public static ConcurrentDictionary<long, string> FinalizedWinner = new ConcurrentDictionary<long, string>();
        public static ConcurrentBag<Proof> Proofs = new ConcurrentBag<Proof>();
        public static ConcurrentDictionary<long, Block> NetworkBlockQueue = new ConcurrentDictionary<long, Block>();
        public static ConcurrentDictionary<long, List<Proof>> BackupProofs = new ConcurrentDictionary<long, List<Proof>>();
        public static ConcurrentDictionary<string, DateTime?> ProofsBroadcasted = new ConcurrentDictionary<string, DateTime?>();
        public static ConcurrentDictionary<long, DateTime?> BlockQueueBroadcasted = new ConcurrentDictionary<long, DateTime?>();
        public static ConcurrentDictionary<string, (long, int)> FailedProducerDict = new ConcurrentDictionary<string, (long, int)>();
        public static ConcurrentDictionary<string, int> ProducerDict = new ConcurrentDictionary<string, int>();
        public static ConcurrentQueue<ConsensusHeader> ConsensusHeaderQueue = new ConcurrentQueue<ConsensusHeader>();
        public static ConcurrentBag<string> FailedProducers = new ConcurrentBag<string>();
        public static ConcurrentBag<Peers> BlockCasters = new ConcurrentBag<Peers>();
        public static ConcurrentDictionary<long, string> CasterApprovedBlockHashDict = new ConcurrentDictionary<long, string>();
        public static ConcurrentDictionary<long, CasterRound> CasterRoundDict = new ConcurrentDictionary<long, CasterRound>();
        public static ConcurrentDictionary<long, CasterRoundAudit> CasterRoundAuditDict = new ConcurrentDictionary<long, CasterRoundAudit>();
        public static ConcurrentDictionary<string, Proof> CasterProofDict = new ConcurrentDictionary<string, Proof>();
        /// <summary>Winner vote exchange: key = height, value = dict of (casterIP -> chosen winner address). Used for mandatory winner agreement phase.</summary>
        public static ConcurrentDictionary<long, ConcurrentDictionary<string, string>> CasterWinnerVoteDict = new ConcurrentDictionary<long, ConcurrentDictionary<string, string>>();
        /// <summary>DETERMINISTIC-CONSENSUS: Tracks excluded addresses per voter per height for shared exclusion during winner agreement.</summary>
        public static ConcurrentDictionary<long, ConcurrentDictionary<string, List<string>>> CasterExcludedAddressDict = new ConcurrentDictionary<long, ConcurrentDictionary<string, List<string>>>();
        /// <summary>
        /// CONSENSUS-V2 (Fix #5): Per-height proof-set commitments exchanged between casters.
        /// Outer key = block height; inner key = caster ValidatorAddress; value = the commitment
        /// that caster broadcast for that height. Used by ReachProofSetAgreementAsync to converge
        /// every caster on the same sorted proof-address set before winner sorting.
        /// Cleaned up to height-10 each round.
        /// </summary>
        public static ConcurrentDictionary<long, ConcurrentDictionary<string, ProofSetCommitment>> CasterProofSetCommitDict = new ConcurrentDictionary<long, ConcurrentDictionary<string, ProofSetCommitment>>();

        /// <summary>Discovered / agreed caster set (synced from <see cref="BlockCasters"/> and discovery). Used with <see cref="BlockCasters"/> for certificate verification (plan §Appendix C).</summary>
        public static object KnownCastersLock = new object();
        public static List<CasterInfo> KnownCasters { get; } = new List<CasterInfo>();

        public static void SyncKnownCastersFromBlockCasters()
        {
            lock (KnownCastersLock)
            {
                // 6/5-OVERFLOW FIX: self-heal duplicate entries (same validator address added
                // twice, e.g. under two IP spellings) by rebuilding the bag with one entry per
                // address. Keep is deterministic (lowest normalized IP) so every node that holds
                // the same duplicated list heals to the same result. Distinct casters beyond
                // MaxBlockCasters are NOT trimmed here — only logged — since trimming a live
                // caster on some nodes but not others would diverge quorum views.
                var casterSnapshot = BlockCasters.Where(p => !string.IsNullOrEmpty(p.ValidatorAddress)).ToList();
                if (casterSnapshot.GroupBy(p => p.ValidatorAddress).Any(g => g.Count() > 1))
                {
                    var deduped = casterSnapshot
                        .GroupBy(p => p.ValidatorAddress)
                        .Select(g => g.OrderBy(p => (p.PeerIP ?? "").Replace("::ffff:", ""), StringComparer.Ordinal).First())
                        .ToList();
                    var addressless = BlockCasters.Where(p => string.IsNullOrEmpty(p.ValidatorAddress)).ToList();
                    BlockCasters = new ConcurrentBag<Peers>(deduped.Concat(addressless));
                    Utilities.CasterLogUtility.Log(
                        $"SyncKnownCastersFromBlockCasters: removed {casterSnapshot.Count - deduped.Count} duplicate caster entr(ies). Count now {deduped.Count}",
                        "CasterFlow");
                    casterSnapshot = deduped;
                }
                if (casterSnapshot.Count > MaxBlockCasters)
                {
                    Utilities.CasterLogUtility.Log(
                        $"SyncKnownCastersFromBlockCasters WARNING — caster count {casterSnapshot.Count} exceeds MaxBlockCasters {MaxBlockCasters}. addrs=[{string.Join(",", casterSnapshot.Select(p => p.ValidatorAddress))}]",
                        "CasterFlow");
                }

                KnownCasters.Clear();
                foreach (var p in casterSnapshot)
                {
                    KnownCasters.Add(new CasterInfo
                    {
                        Address = p.ValidatorAddress,
                        PeerIP = (p.PeerIP ?? "").Replace("::ffff:", ""),
                        PublicKey = p.ValidatorPublicKey ?? ""
                    });
                }

                ActiveCasterCount = Math.Max(3, Math.Min(5, KnownCasters.Count > 0 ? KnownCasters.Count : 3));
            }
        }

        #endregion

        #region P2P Server Variables

        public static ConcurrentDictionary<string, HubCallerContext> P2PPeerDict = new ConcurrentDictionary<string, HubCallerContext>();
        public static ConcurrentDictionary<string, HubCallerContext> P2PValDict = new ConcurrentDictionary<string, HubCallerContext>();
        /// <summary>HUB-SPLIT (Sep 2026): the /blockcaster hub's own connection registry. It used to share
        /// <see cref="P2PValDict"/> with the /validator hub, keyed by IP only — every caster is also a
        /// validator, so whichever hub connected second aborted the first, and the loser's disconnect
        /// handler then erased the winner's entry. A mutual-eviction loop: ~12,500 consecutive caster
        /// handshake failures over a week on testnet, invisible because rejections logged nothing.</summary>
        public static ConcurrentDictionary<string, HubCallerContext> P2PCasterDict = new ConcurrentDictionary<string, HubCallerContext>();
        public static ConcurrentDictionary<string, HubCallerContext> BeaconPeerDict = new ConcurrentDictionary<string, HubCallerContext>();        
        /// <summary>
        /// What each source of calls has at the hubs (<see cref="Utilities.RemoteIp.Source(string)"/>): an IPv4 address or an IPv6 /64. An unban takes away
        /// an IPv4 address's; that of a /64 stays, as its other addresses go on with it, and its pace is back to none after four quiet seconds.
        /// </summary>
        public static ConcurrentDictionary<string, MessageLock> MessageLocks = new ConcurrentDictionary<string, MessageLock>();
        public static ConcurrentDictionary<string, int> TxRebroadcastDict = new ConcurrentDictionary<string, int>();

        // HAL-054 Fix: Global resource tracking for distributed DoS protection
        public static int GlobalConnectionCount = 0;
        public static long GlobalBufferCost = 0;
        public const int MaxGlobalConnections = 500; // Maximum concurrent connections across all IPs
        public const long MaxGlobalBufferCost = 100000000; // 100MB total buffer across all IPs
        public const int MaxConnectionsPerIP = 200; // Per-IP connection limit
        public const int MaxBufferCostPerIP = 5000000; // 5MB per-IP buffer limit
        /// <summary>
        /// What one IP's requests to the peer hubs may hold at once while they wait and run, in bytes of memory. A
        /// request costs what its decoded block or transaction holds, two bytes a character, so this is the 5 MB of
        /// text one peer may have under way at those two bytes: the largest block a producer builds costs about
        /// 2.1 MB and the largest transaction about 0.5 MB.
        /// </summary>
        public const int MaxPeerRequestBytesPerIP = 2 * MaxBufferCostPerIP;
        /// <summary>Up to where a node this one has dialled may fill that with transactions it pushes: they wait here after it has gone too, and leave the others' requests room.</summary>
        public const int MaxPushedBytesPerIP = MaxPeerRequestBytesPerIP / 8;
        /// <summary>What the requests to the peer hubs hold at this moment, from every IP together, in the same bytes of memory.</summary>
        public static long PeerRequestBytes = 0;
        /// <summary>
        /// What the requests to the peer hubs may hold at once from every IP together: twenty IPs at their full
        /// <see cref="MaxPeerRequestBytesPerIP"/>, 200 MB of memory. The peer hubs count it on their own
        /// (<see cref="PeerRequestBytes"/>), apart from the beacon hub's total, which is counted in another unit: neither
        /// hub's traffic takes the other's room.
        /// </summary>
        public const long MaxPeerRequestBytesAllIPs = 20L * MaxPeerRequestBytesPerIP;
        /// <summary>The part of <see cref="MaxPeerRequestBytesAllIPs"/> only blocks may use, so that waiting transactions and queries never leave a block no room: about twenty of the largest.</summary>
        public const long PeerRequestBytesForBlocks = 4L * MaxPeerRequestBytesPerIP;

        #endregion

        #region P2P Adj Server Variables

        public static ConcurrentMultiDictionary<string, string, FortisPool> FortisPool = new ConcurrentMultiDictionary<string, string, FortisPool>(); // IP address, VFX address        
        public static ConcurrentMultiDictionary<string, string, BeaconPool> BeaconPool = new ConcurrentMultiDictionary<string, string, BeaconPool>(); // IP address, Reference
        public static ConcurrentDictionary<string, ConnectionHistory.ConnectionHistoryQueue> ConnectionHistoryDict = new ConcurrentDictionary<string, ConnectionHistory.ConnectionHistoryQueue>();
        public static ConcurrentBag<ConnectionHistory> ConnectionHistoryList = new ConcurrentBag<ConnectionHistory>();
        public static ConcurrentDictionary<string, long> Signatures = new ConcurrentDictionary<string, long>();
        
        public static TaskWinner CurrentWinner;
        public static string VerifySecret = "";        

        public static ConcurrentDictionary<string, ConcurrentDictionary<string, (DateTime Time, string Request, string Response)>> ConsensusDump = new ConcurrentDictionary<string, ConcurrentDictionary<string, (DateTime Time, string Request, string Response)>>();
        public static long ConsensusStartHeight = -1;
        public static long ConsensusSucceses = 0;
        
        public static ConcurrentDictionary<string, Transaction> BroadcastedTrxDict = new ConcurrentDictionary<string, Transaction>(); // TX Hash
        public static ConcurrentDictionary<string, TransactionBroadcast> ConsensusBroadcastedTrxDict = new ConcurrentDictionary<string, TransactionBroadcast>(); //TX Hash
        public static ConcurrentDictionary<string, DuplicateValidators> DuplicatesBroadcastedDict= new ConcurrentDictionary<string, DuplicateValidators>();
        public static ConcurrentDictionary<string, long> TxLastBroadcastTime = new ConcurrentDictionary<string, long>(); // TX Hash -> Unix timestamp of last broadcast

        #endregion        

        #region Bad TX Ignore List

        public static List<string> BadADNRTxList = new List<string> { "9ebe7eb08abcf35f7e5cad6a5346babcb045f0e52732cdfddd021296331c2056"};
        // NEW-27: the built-in entries (70e34dd1..., 9065618f..., b05b230c...) were added in 2023 as a testnet bypass; none of
        // them is in mainnet (scanned to 4,589,149) or the current testnet, and they let any content carrying one of those
        // hashes skip validation. Operator entries (console / bad-TX prompt) are added at runtime; see
        // LedgerIntegrityRules.IsHonoredWhitelistEntry.
        public static List<string> BadNFTTxList = new List<string>();
        public static List<string> BadTopicTxList = new List<string>();
        public static List<string> BadVoteTxList = new List<string>();
        public static List<string> BadTxList = new List<string>(); // NEW-27: see BadNFTTxList
        public static List<string> BadDSTList = new List<string> { "8f9eec99c69ace2ad758048ceb281c38099173ca95a97c31114f2d136b34916a", 
        "a898112b2770ca2182d330d71f8830ad7eeb2b7ac9030cf33312ebeefd72c8a5",
        "152250f2673234765ab61e3f46e2ef94a80e50cf24bcaaf0ad5e0341f8b5626a",
        "241546578f04a3dbcf9e9195352750f7ff087ba39840759fe38e56e22f9d6139",};

        public static List<string> BadNodeList = new List<string>();

        #endregion

        #region DST Variables
        public const decimal BidModifier = 100000000M;
        public const decimal BidMinimum = 0.00000001M;
        public static ConcurrentDictionary<string, DSTConnection> ConnectedClients = new ConcurrentDictionary<string, DSTConnection>();
        public static ConcurrentDictionary<string, DSTConnection> ConnectedShops = new ConcurrentDictionary<string, DSTConnection>();
        public static DSTConnection? STUNServer = null;
        public static ConcurrentQueue<Message> ClientMessageQueue = new ConcurrentQueue<Message>();
        public static ConcurrentQueue<Message> ServerMessageQueue = new ConcurrentQueue<Message>();
        public static ConcurrentDictionary<string, List<Chat.ChatMessage>> ChatMessageDict = new ConcurrentDictionary<string, List<Chat.ChatMessage>>();
        public static ConcurrentDictionary<string, IPEndPoint> ShopChatUsers = new ConcurrentDictionary<string, IPEndPoint>();
        public static ConcurrentDictionary<string, MessageState> ClientMessageDict = new ConcurrentDictionary<string, MessageState>();
        public static ConcurrentDictionary<string, Message> ServerMessageDict = new ConcurrentDictionary<string, Message>();
        public static DecShopData? DecShopData = null;
        public static ConcurrentDictionary<string, DecShopData> MultiDecShopData = new ConcurrentDictionary<string, DecShopData>();
        public static ConcurrentQueue<BidQueue> BidQueue = new ConcurrentQueue<BidQueue>();
        public static ConcurrentQueue<BidQueue> BuyNowQueue = new ConcurrentQueue<BidQueue>();
        public static ConcurrentDictionary<IPEndPoint, int> AssetAckEndpoint = new ConcurrentDictionary<IPEndPoint, int>();
        public static ConcurrentDictionary<string, (bool, int)> PingResultDict = new ConcurrentDictionary<string, (bool, int)>();
        public static bool AssetDownloadLock = false;
        public static readonly HashSet<string> ValidExtensions = new HashSet<string>()
        {
            "png",
            "jpg",
            "jpeg",
            "jp2",
            "gif",
            "tif",
            "tiff",
            "webp",
            "bmp",
            "pdf"
            // Other possible extensions
        };

        #endregion

    }
}
