using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.UserBridgeMintService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A holder's node takes up again, without the holder, its own locks whose mint on Base stopped short: a send whose
    /// answer was lost, a mint that failed, one left short of signatures. Base's contract is asked first and a lock it has
    /// minted is never sent again; a send again takes the earlier send's nonce while that is open; a failed mint waits
    /// past Base's finality before it is collected for again; the retries are bounded, with growing waits, and a lock
    /// that runs out of them is failed, marked for the holder and alarmed.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeMintRecheckTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly string _priorContract = BaseBridgeService.ContractAddress;
        private readonly int _priorPolls = MintReceiptPolls, _priorPollMs = MintReceiptPollMs, _priorRetryMs = MintRetryDelayMs;

        public BridgeMintRecheckTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"bridge_mint_recheck_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            BaseBridgeService.ContractAddress = "0x00000000000000000000000000000000000000bb";
            MintReceiptPolls = 2;
            MintReceiptPollMs = 1;
            MintRetryDelayMs = 1;
            AccountNoncesForTests = _ => Task.FromResult((0L, 0L));
            LockMintedOnBaseForTests = _ => Task.FromResult<bool?>(false);
            MintTxPendingForTests = _ => Task.FromResult<bool?>(false);
        }

        public void Dispose()
        {
            SendMintForTests = null;
            MintReceiptForTests = null;
            LockMintedOnBaseForTests = null;
            AccountNoncesForTests = null;
            MintTxPendingForTests = null;
            CollectForTests = null;
            MintReceiptPolls = _priorPolls;
            MintReceiptPollMs = _priorPollMs;
            MintRetryDelayMs = _priorRetryMs;
            BaseBridgeService.ContractAddress = _priorContract;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>An account whose key this node holds: the holder of the locks below.</summary>
        private static async Task<string> Holder()
        {
            var account = AccountData.CreateNewAccount()!;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && AccountData.GetSingleAccount(account.Address) == null) await Task.Delay(20);
            return account.Address;
        }

        private static BridgeLockRecord NewLock(string owner, BridgeLockStatus status, bool inAVfxBlock = true)
        {
            var record = new BridgeLockRecord
            {
                LockId = "lock-" + Guid.NewGuid().ToString("N"), OwnerAddress = owner, SmartContractUID = "vault:1", Amount = 0.001M, AmountSats = 100_000,
                EvmDestination = "0x00000000000000000000000000000000000000aa", VfxLockTxHash = "vfx-lock", VfxLockConfirmedOnChain = inAVfxBlock,
                VfxLockBlockHeight = 100, MintNonce = 100, Status = status, CreatedAtUtc = TimeUtil.GetTime() - 3600,
                MintContract = BaseBridgeService.ContractAddress,
            };
            BridgeLockRecord.Save(record);
            return record;
        }

        private static BridgeLockRecord Stored(BridgeLockRecord record) => BridgeLockRecord.GetByLockId(record.LockId)!;

        private static Exception Refusal(string why) => new Nethereum.JsonRpc.Client.RpcResponseException(new Nethereum.JsonRpc.Client.RpcError(3, "execution reverted: " + why));

        private static Task<(Dictionary<string, string>? Signatures, int Required)> Signed(string signer) =>
            Task.FromResult<(Dictionary<string, string>?, int)>((new Dictionary<string, string> { [signer] = "0xsig" }, 1));

        /// <summary>The holder's own first run of a lock's mint, as the flow after a lock runs it.</summary>
        private static Task FirstRun(BridgeLockRecord record) =>
            CollectAndMint(record, "", () => CollectForTests!(record), () => SubmitMintWithProofAsUser(record, record.OwnerAddress, "0xbase"));

        /// <summary>Recheck passes until the lock's planned look, then the look itself. Returns the look's time.</summary>
        private static async Task<long> ToTheLook(BridgeLockRecord record, long from)
        {
            Assert.Equal(0, await RecheckStoppedMintsAsync(from)); // plans the look
            var at = Stored(record).NextAutoRetryAtUtc;
            Assert.NotNull(at);
            Assert.Equal(0, await RecheckStoppedMintsAsync(at!.Value - 1)); // not before it
            return at.Value;
        }

        // ── A lock this node missed the block of ──────────────────────────────────────────────────────────────

        /// <summary>
        /// The note that a lock is in a VFX block is written once, as the block is applied. Where that write failed, the pass asks the
        /// chain's own record of the lock, and the mint is taken up. Not without one, and not by another's.
        /// </summary>
        [Theory]
        [InlineData("the chain has it", true)]
        [InlineData("the chain has none", false)]
        [InlineData("the chain has another owner's", false)]
        [InlineData("the chain has another transaction's", false)]
        public async Task ALockWhoseBlockWasNotNoted_IsNotedFromTheChain_AndItsMintIsTakenUp(string which, bool noted)
        {
            var record = NewLock(await Holder(), BridgeLockStatus.Locked, inAVfxBlock: false);
            BridgeLockRecord.Change(record.LockId, r => r.VfxLockBlockHeight = 0);
            if (which != "the chain has none")
                VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState
                {
                    LockId = record.LockId, SmartContractUID = record.SmartContractUID, Amount = record.Amount, AmountSats = record.AmountSats, EvmDestination = record.EvmDestination,
                    OwnerAddress = which == "the chain has another owner's" ? "xAnother" : record.OwnerAddress,
                    LockTxHash = which == "the chain has another transaction's" ? "vfx-other" : record.VfxLockTxHash, LockBlockHeight = 123,
                });
            CollectForTests = _ => Signed("signer");
            var sent = 0;
            SendMintForTests = _ => { sent++; return Task.FromResult("0xminted"); };
            MintReceiptForTests = _ => Task.FromResult<bool?>(true);

            var now = TimeUtil.GetTime();
            Assert.Equal(0, await RecheckStoppedMintsAsync(now));
            Assert.Equal((noted, noted ? 123L : 0L), (Stored(record).VfxLockConfirmedOnChain, Stored(record).VfxLockBlockHeight));
            Assert.Equal(noted, Stored(record).NextAutoRetryAtUtc != null);
            Assert.Equal(noted ? 1 : 0, await RecheckStoppedMintsAsync(Stored(record).NextAutoRetryAtUtc ?? now + 100_000));
            Assert.Equal(noted ? (1, BridgeLockStatus.Minted) : (0, BridgeLockStatus.Locked), (sent, Stored(record).Status));
        }

        /// <summary>One record of a lock this node cannot read keeps none of the others waiting.</summary>
        [Fact]
        public async Task ALockWhoseRecordCannotBeRead_KeepsNoOtherWaiting()
        {
            var holder = await Holder();
            var unreadable = NewLock(holder, BridgeLockStatus.Locked, inAVfxBlock: false);
            StoreBufferPoolTests.Misshape(DbContext.DB_vBTC, BridgeLockRecord.GetCollection().Name, DbContext.DB_vBTC.GetCollection(BridgeLockRecord.GetCollection().Name).FindAll().Single()["_id"], nameof(BridgeLockRecord.MintNonce));
            Assert.ThrowsAny<Exception>(() => BridgeLockRecord.GetByLockId(unreadable.LockId));
            var missed = NewLock(holder, BridgeLockStatus.Locked, inAVfxBlock: false);
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = missed.LockId, SmartContractUID = missed.SmartContractUID, OwnerAddress = holder, LockTxHash = missed.VfxLockTxHash, LockBlockHeight = 123 });
            var failed = NewLock(holder, BridgeLockStatus.Failed);

            Assert.Equal(0, await RecheckStoppedMintsAsync(TimeUtil.GetTime()));
            Assert.All(new[] { missed, failed }, l => Assert.NotNull(Stored(l).NextAutoRetryAtUtc)); // each has its look planned
        }

        // ── A send whose answer was lost ──────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task ALostSendThatNeverReachedBase_IsSentAgainByTheRecheck_AtItsOwnNonce_AndMinted()
        {
            var record = NewLock(await Holder(), BridgeLockStatus.Locked);
            AccountNoncesForTests = _ => Task.FromResult((7L, 7L)); // nothing of the account at nonce 7 or above reached Base
            CollectForTests = _ => Signed("signer");
            var sentAt = new List<long?>();
            SendMintForTests = r =>
            {
                sentAt.Add(r.MintTxNonce);
                return sentAt.Count == 1 ? throw new System.Net.Http.HttpRequestException("The response ended prematurely") : Task.FromResult("0xminted");
            };
            MintReceiptForTests = hash => Task.FromResult<bool?>(hash == "0xminted" ? true : null);

            await FirstRun(record);
            Assert.Equal(BridgeLockStatus.ProofSubmitted, Stored(record).Status);
            Assert.Equal(7, Stored(record).MintTxNonce); // kept before it was sent
            var sentTime = Stored(record).RelayedAtUtc!.Value;

            // While the send may still be followed, nothing; then a look is planned past Base's finality, and nothing is sent.
            Assert.Equal(0, await RecheckStoppedMintsAsync(sentTime + 60));
            Assert.Null(Stored(record).NextAutoRetryAtUtc);
            var planned = sentTime + SentMintFollowedSeconds;
            var look = await ToTheLook(record, planned);
            Assert.Equal(planned + AutoRetryFirstWaitSeconds, look);
            Assert.Single(sentAt);

            Assert.Equal(1, await RecheckStoppedMintsAsync(look));
            Assert.Equal(new long?[] { 7, 7 }, sentAt); // the same slot: the lost send and this one cannot both be in a block
            Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
            Assert.Equal(1, Stored(record).AutoRetries);
        }

        [Fact]
        public async Task AnEarlierSendThatLandsLate_IsMinted_AndNothingIsSentAgain()
        {
            var holder = await Holder();
            CollectForTests = _ => Signed("signer");
            var sends = 0;

            // The lost send reached Base after all: at the look the contract has minted the lock.
            var lost = NewLock(holder, BridgeLockStatus.Locked);
            SendMintForTests = _ => { sends++; throw new TimeoutException("no answer"); };
            await FirstRun(lost);
            var look = await ToTheLook(lost, Stored(lost).RelayedAtUtc!.Value + SentMintFollowedSeconds);
            LockMintedOnBaseForTests = _ => Task.FromResult<bool?>(true);
            var collected = 0;
            CollectForTests = _ => { collected++; return Signed("signer"); };
            Assert.Equal(0, await RecheckStoppedMintsAsync(look));
            Assert.Equal(BridgeLockStatus.Minted, Stored(lost).Status);
            Assert.Equal(1, sends);
            Assert.Equal(0, collected);

            // Sent and in no block within the wait; Base still holds it at the look: waited for, not sent again. Then in a block.
            LockMintedOnBaseForTests = _ => Task.FromResult<bool?>(false);
            sends = 0;
            var held = NewLock(holder, BridgeLockStatus.Locked);
            SendMintForTests = _ => { sends++; return Task.FromResult("0xheld"); };
            MintReceiptForTests = _ => Task.FromResult<bool?>(null);
            await FirstRun(held);
            Assert.Equal("0xheld", Stored(held).BaseTxHash);
            MintTxPendingForTests = hash => Task.FromResult<bool?>(hash == "0xheld");
            look = await ToTheLook(held, Stored(held).RelayedAtUtc!.Value + SentMintFollowedSeconds);
            Assert.Equal(0, await RecheckStoppedMintsAsync(look));
            Assert.Equal(1, sends);
            Assert.Equal(1, Stored(held).AutoRetries); // a look, counted against the bound
            Assert.Contains("still waiting at Base", Stored(held).ErrorMessage);
            MintReceiptForTests = _ => Task.FromResult<bool?>(true);
            Assert.Equal(0, await RecheckStoppedMintsAsync(Stored(held).NextAutoRetryAtUtc!.Value));
            Assert.Equal(BridgeLockStatus.Minted, Stored(held).Status);
            Assert.Equal(1, sends);

            // The lost send lands between the look's question and the send again: that send is at the same nonce, Base
            // refuses it, and the lock is minted once.
            MintTxPendingForTests = _ => Task.FromResult<bool?>(false);
            MintReceiptForTests = _ => Task.FromResult<bool?>(null);
            AccountNoncesForTests = _ => Task.FromResult((3L, 3L));
            var raced = NewLock(holder, BridgeLockStatus.Locked);
            var sentAt = new List<long?>();
            SendMintForTests = r => { sentAt.Add(r.MintTxNonce); throw new TimeoutException("no answer"); };
            await FirstRun(raced);
            look = await ToTheLook(raced, Stored(raced).RelayedAtUtc!.Value + SentMintFollowedSeconds);
            var asked = 0;
            LockMintedOnBaseForTests = _ => Task.FromResult<bool?>(++asked > 1);
            SendMintForTests = r => { sentAt.Add(r.MintTxNonce); throw Refusal("nonce too low"); };
            Assert.Equal(1, await RecheckStoppedMintsAsync(look));
            Assert.Equal(new long?[] { 3, 3 }, sentAt);
            Assert.Equal(BridgeLockStatus.Minted, Stored(raced).Status);
        }

        [Fact]
        public async Task ASendAgainTakesTheEarlierSendsNonceOnlyWhileThatIsOpen()
        {
            var record = NewLock(await Holder(), BridgeLockStatus.AttestationReady);
            record.ValidatorSignatures = new Dictionary<string, string> { ["signer"] = "0xsig" };
            BridgeLockRecord.Save(record);
            var sentAt = new List<long?>();
            SendMintForTests = r => { sentAt.Add(r.MintTxNonce); return Task.FromResult("0xsent"); };
            MintReceiptForTests = _ => Task.FromResult<bool?>(true);

            async Task<long?> SentAt(long? earlier, long latest, long pending)
            {
                BridgeLockRecord.Change(record.LockId, r => { r.MintTxNonce = earlier; r.Status = BridgeLockStatus.AttestationReady; });
                AccountNoncesForTests = _ => Task.FromResult((latest, pending));
                var stored = Stored(record);
                Assert.Equal(MintSend.Confirmed, (await SubmitMintWithProofAsUser(stored, stored.OwnerAddress, "0xbase")).Outcome);
                Assert.Equal(sentAt.Last(), Stored(record).MintTxNonce);
                return sentAt.Last();
            }

            Assert.Equal(4, await SentAt(null, 3, 4)); // never sent from here: the account's next nonce
            Assert.Equal(7, await SentAt(7, 5, 9)); // Base holds a transaction at 7: the same slot
            Assert.Equal(7, await SentAt(7, 7, 7)); // nothing at 7 reached Base
            Assert.Equal(9, await SentAt(7, 8, 9)); // a transaction at 7 is in a block: the next nonce

            // Nothing at 6, so the earlier send at 7 waits behind it and can still go into a block: nothing is sent at 6
            // or anywhere else, the earlier nonce is kept, and the lock says why.
            var before = sentAt.Count;
            BridgeLockRecord.Change(record.LockId, r => { r.MintTxNonce = 7; r.Status = BridgeLockStatus.AttestationReady; });
            AccountNoncesForTests = _ => Task.FromResult((5L, 6L));
            var held = await SubmitMintWithProofAsUser(Stored(record), record.OwnerAddress, "0xbase");
            Assert.Equal(MintSend.Held, held.Outcome);
            Assert.Equal(before, sentAt.Count);
            Assert.Equal(7, Stored(record).MintTxNonce);
            Assert.Equal(BridgeLockStatus.AttestationReady, Stored(record).Status);
            Assert.Contains("missing", Stored(record).ErrorMessage);
            Assert.Null(NonceFor(7, 5, 6));
            Assert.Equal(7, NonceFor(7, 7, 7));
            Assert.Equal(9, NonceFor(7, 8, 9));
            Assert.Equal(4, NonceFor(null, 3, 4));

            // A send Base refuses holds no nonce: the earlier send's is kept, or none, so the next send is not aimed at a
            // slot another transaction of the account holds.
            SendMintForTests = r => { sentAt.Add(r.MintTxNonce); throw Refusal("replacement transaction underpriced"); };
            foreach (var (earlier, expectSent) in new (long?, long)[] { (7, 7), (null, 9) })
            {
                BridgeLockRecord.Change(record.LockId, r => { r.MintTxNonce = earlier; r.Status = BridgeLockStatus.AttestationReady; });
                AccountNoncesForTests = _ => Task.FromResult((5L, 9L));
                var stored = Stored(record);
                Assert.Equal(MintSend.Refused, (await SubmitMintWithProofAsUser(stored, stored.OwnerAddress, "0xbase")).Outcome);
                Assert.Equal(expectSent, sentAt.Last());
                Assert.Equal(earlier, Stored(record).MintTxNonce);
                Assert.Equal(earlier, stored.MintTxNonce);
            }

            // The nonce cannot be read: nothing is sent, and the lock is not marked as sent.
            var sends = sentAt.Count;
            BridgeLockRecord.Change(record.LockId, r => r.Status = BridgeLockStatus.AttestationReady);
            AccountNoncesForTests = _ => throw new System.Net.Http.HttpRequestException("provider down");
            var (outcome, reason) = await SubmitMintWithProofAsUser(Stored(record), record.OwnerAddress, "0xbase");
            Assert.Equal(MintSend.Refused, outcome);
            Assert.Equal(NonceUnread, reason);
            Assert.Equal(sends, sentAt.Count);
            Assert.Equal(BridgeLockStatus.AttestationReady, Stored(record).Status);
        }

        [Fact]
        public async Task TheMintGoesToBaseSignedAtTheNonceKeptWithTheLock()
        {
            using var rpc = new FakeBaseRpc();
            var priorRpc = BaseBridgeService.BaseRpcUrl;
            var priorChain = BaseBridgeService.BaseChainId;
            AccountNoncesForTests = null; // read from Base, as the send does
            try
            {
                BaseBridgeService.BaseRpcUrl = rpc.Url;
                BaseBridgeService.BaseChainId = (int)Globals.BaseEvmChainId;
                var holder = await Holder();
                var payer = ValidatorEthKeyService.DeriveBaseAddressFromAccount(holder);
                var record = NewLock(holder, BridgeLockStatus.AttestationReady);
                record.ValidatorSignatures = new Dictionary<string, string> { ["0x00000000000000000000000000000000000000c1"] = "0x" + new string('1', 130) };
                BridgeLockRecord.Save(record);
                BridgeLockRecord.Change(record.LockId, r => r.MintTxNonce = 7); // an earlier send at 7 may still be on its way

                var raw = new List<string>();
                var noncesAskedFor = new List<string>();
                rpc.On = (method, args) =>
                {
                    switch (method)
                    {
                        case "eth_estimateGas": return "0x30000";
                        case "eth_gasPrice":
                        case "eth_maxPriorityFeePerGas": return "0x3b9aca00";
                        case "eth_feeHistory":
                            return new Newtonsoft.Json.Linq.JObject
                            {
                                ["oldestBlock"] = "0x3e0", ["baseFeePerGas"] = new Newtonsoft.Json.Linq.JArray("0x3b9aca00", "0x3b9aca00"),
                                ["gasUsedRatio"] = new Newtonsoft.Json.Linq.JArray(0.5), ["reward"] = Newtonsoft.Json.Linq.JArray.Parse("[[\"0x3b9aca00\"]]"),
                            };
                        case "eth_getTransactionCount":
                            noncesAskedFor.Add(args[0]!.ToString());
                            return args[1]!.ToString() == "latest" ? "0x5" : "0x9"; // 7 is open, and Base holds transactions up to 8
                        case "eth_getBlockByNumber" when args[0]!.ToString() is "latest" or "pending":
                            return new Newtonsoft.Json.Linq.JObject { ["number"] = "0x3e8", ["hash"] = FakeBaseRpc.BlockHash("head"), ["baseFeePerGas"] = "0x3b9aca00", ["timestamp"] = "0x1", ["transactions"] = new Newtonsoft.Json.Linq.JArray() };
                        case "eth_sendRawTransaction":
                            var signed = args[0]!.ToString();
                            raw.Add(signed);
                            var hash = "0x" + Nethereum.Util.Sha3Keccack.Current.CalculateHashFromHex(signed);
                            rpc.Receipts[hash] = FakeBaseRpc.Receipt(hash, succeeded: true);
                            return hash;
                        default: return null;
                    }
                };

                var (outcome, reason) = await SubmitMintWithProofAsUser(record, holder, payer);

                Assert.True(outcome == MintSend.Confirmed, $"{outcome} {reason} {Stored(record).ErrorMessage}");
                Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
                Assert.All(noncesAskedFor, a => Assert.Equal(payer, a, StringComparer.OrdinalIgnoreCase));
                Assert.Equal(7, NonceOf(raw.Single()));
                Assert.Equal(7, Stored(record).MintTxNonce);
            }
            finally
            {
                BaseBridgeService.BaseRpcUrl = priorRpc;
                BaseBridgeService.BaseChainId = priorChain;
            }
        }

        /// <summary>The nonce a signed Base transaction carries (a typed transaction or a legacy one).</summary>
        private static long NonceOf(string signedHex)
        {
            var bytes = Nethereum.Hex.HexConvertors.Extensions.HexByteConvertorExtensions.HexToByteArray(signedHex);
            var typed = bytes[0] < 0x7f;
            var fields = (Nethereum.RLP.RLPCollection)Nethereum.RLP.RLP.Decode(typed ? bytes[1..] : bytes);
            var nonce = fields[typed ? 1 : 0].RLPData ?? Array.Empty<byte>();
            return nonce.Aggregate(0L, (n, b) => (n << 8) | b);
        }

        [Fact]
        public async Task AnEarlierSendBehindAMissingNonce_IsNeverSentAgainAtASecondNonce_AndIsMintedWhenItLands()
        {
            var record = NewLock(await Holder(), BridgeLockStatus.Locked);
            var collected = 0;
            CollectForTests = _ => { collected++; return Signed("signer"); };
            var sentAt = new List<long?>();
            SendMintForTests = r => { sentAt.Add(r.MintTxNonce); throw new TimeoutException("no answer"); };
            AccountNoncesForTests = _ => Task.FromResult((7L, 7L));
            await FirstRun(record);
            Assert.Equal(new long?[] { 7 }, sentAt);

            // Base has dropped a transaction of the account at 6 (it now holds up to 5 and nothing from 6): the lost send at 7
            // waits behind that gap and can still land once it is filled.
            AccountNoncesForTests = _ => Task.FromResult((5L, 6L));
            var now = Stored(record).RelayedAtUtc!.Value + SentMintFollowedSeconds;
            for (var look = 0; look < 3; look++)
            {
                var at = await ToTheLook(record, now);
                Assert.Equal(0, await RecheckStoppedMintsAsync(at));
                now = at;
            }
            Assert.Equal(new long?[] { 7 }, sentAt); // no second nonce
            Assert.Equal(1, collected); // nor signatures collected for one
            Assert.Equal(7, Stored(record).MintTxNonce);
            Assert.Contains("missing", Stored(record).ErrorMessage);
            Assert.Equal(3, Stored(record).AutoRetries); // looks, bounded like any other

            // The gap is filled and the earlier send lands: the lock is minted, and nothing more is sent.
            LockMintedOnBaseForTests = _ => Task.FromResult<bool?>(true);
            Assert.Equal(0, await RecheckStoppedMintsAsync(await ToTheLook(record, now)));
            Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
            Assert.Equal(new long?[] { 7 }, sentAt);
        }

        [Fact]
        public async Task ASavedNonceSurvives_TheHoldersRetry_TheRecheck_AndTheCastersCollector()
        {
            var record = NewLock(await Holder(), BridgeLockStatus.Failed);
            var staleCopy = Stored(record); // read before the send below, as a retry or the collector would have read it

            // A send keeps its nonce and hash with the lock.
            BridgeLockRecord.Change(record.LockId, r => { r.MintTxNonce = 7; r.AutoRetries = 2; });
            BridgeLockRecord.UpdateStatus(record.LockId, BridgeLockStatus.Failed, baseTxHash: "0xearlier");

            // A whole-record write from the older copy changes what it means to, and leaves where the sends stand.
            staleCopy.Status = BridgeLockStatus.Locked;
            staleCopy.ErrorMessage = null;
            Assert.True(BridgeLockRecord.Save(staleCopy));
            var stored = Stored(record);
            Assert.Equal(BridgeLockStatus.Locked, stored.Status);
            Assert.Equal(7, stored.MintTxNonce);
            Assert.Equal("0xearlier", stored.BaseTxHash);
            Assert.Equal(2, stored.AutoRetries);
            Assert.Equal(7, staleCopy.MintTxNonce); // and the caller's copy is brought up to date
            BridgeLockRecord.UpdateStatus(record.LockId, BridgeLockStatus.Failed);

            // While the recheck holds the lock (collecting), the holder's retries and the casters' collector leave it alone.
            var inLook = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var letGo = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CollectForTests = async _ => { inLook.TrySetResult(true); await letGo.Task; return (new Dictionary<string, string> { ["signer"] = "0xsig" }, 1); };
            var sentAt = new List<long?>();
            SendMintForTests = r => { sentAt.Add(r.MintTxNonce); return Task.FromResult("0xminted"); };
            MintReceiptForTests = hash => Task.FromResult<bool?>(hash == "0xminted");
            AccountNoncesForTests = _ => Task.FromResult((5L, 8L)); // 7 is not used yet, and Base holds transactions up to 7
            var look = await ToTheLook(record, TimeUtil.GetTime());
            var recheck = RecheckStoppedMintsAsync(look);
            await inLook.Task;
            var beforeOthers = Stored(record);

            var (retried, retryMessage) = await RetryMintForLock(record.LockId, record.OwnerAddress);
            var (forced, forcedMessage) = await ForceRetryMintForLock(record.LockId, record.OwnerAddress);
            BridgeLockRecord.Change(record.LockId, r => r.Status = BridgeLockStatus.AttestationPending); // a status the collector takes
            await BaseBridgeAttestationService.CollectPendingAttestationsAsync(1);
            Assert.False(retried);
            Assert.Contains("already under way", retryMessage);
            Assert.False(forced);
            Assert.Contains("already under way", forcedMessage);
            var afterOthers = Stored(record);
            Assert.Equal(BridgeLockStatus.AttestationPending, afterOthers.Status); // the collector did not take it up
            Assert.Equal(beforeOthers.AutoRetries, afterOthers.AutoRetries); // the retries reset nothing
            Assert.Equal(7, afterOthers.MintTxNonce);

            letGo.SetResult(true);
            Assert.Equal(1, await recheck);
            Assert.Equal(new long?[] { 7 }, sentAt); // sent again at the nonce that was kept
            Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
        }

        [Fact]
        public async Task ALockedWallet_SpendsNoRetries_CollectsNothing_AndTheMintGoesOnOnceUnlocked()
        {
            var priorEncrypted = Globals.IsWalletEncrypted;
            try
            {
                var record = NewLock(await Holder(), BridgeLockStatus.Failed);
                var collected = 0;
                CollectForTests = _ => { collected++; return Signed("signer"); };
                SendMintForTests = _ => Task.FromResult("0xminted");
                MintReceiptForTests = _ => Task.FromResult<bool?>(true);
                var asked = 0;
                LockMintedOnBaseForTests = _ => { asked++; return Task.FromResult<bool?>(false); };

                Globals.IsWalletEncrypted = true; // encrypted, and no password given: locked
                Assert.False(MintKeyReady(record.OwnerAddress));
                var now = TimeUtil.GetTime();
                for (var look = 0; look < MaxAutoRetries + 3; look++)
                {
                    var at = await ToTheLook(record, now);
                    Assert.Equal(0, await RecheckStoppedMintsAsync(at));
                    now = at;
                    Assert.NotNull(Stored(record).NextAutoRetryAtUtc); // another look is planned
                }
                Assert.Equal(MaxAutoRetries + 3, asked); // Base is asked at every look
                Assert.Equal(0, collected);
                Assert.Equal(0, Stored(record).AutoRetries);
                Assert.False(Stored(record).AutoRetryGaveUp);
                Assert.Equal(WalletLocked, Stored(record).ErrorMessage);

                // The holder's own send stops before Base is asked anything.
                SendMintForTests = null;
                Assert.Equal(MintSend.NotPossible, (await SubmitMintWithProofAsUser(Stored(record), record.OwnerAddress, "0xbase")).Outcome);
                SendMintForTests = _ => Task.FromResult("0xminted");

                // Unlocked: the next look collects and sends, and the lock is minted.
                Globals.IsWalletEncrypted = false;
                Assert.Equal(1, await RecheckStoppedMintsAsync(Stored(record).NextAutoRetryAtUtc!.Value));
                Assert.Equal(1, collected);
                Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
            }
            finally { Globals.IsWalletEncrypted = priorEncrypted; }
        }

        // ── A mint that failed, or was left short of signatures ───────────────────────────────────────────────

        [Fact]
        public async Task AMintFailedByASignerListChange_IsCollectedForAgainOnlyOnceThatChangeIsFinal_AndMinted()
        {
            var record = NewLock(await Holder(), BridgeLockStatus.Locked);
            // The signer lists at Base's finalized block still name the old signer, whom the contract no longer counts.
            CollectForTests = _ => Signed("old-signer");
            var sentWith = new List<string>();
            SendMintForTests = r =>
            {
                var set = string.Join(",", r.ValidatorSignatures!.Keys);
                sentWith.Add(set);
                return set == "old-signer" ? throw Refusal("Insufficient valid signatures") : Task.FromResult("0xminted");
            };
            MintReceiptForTests = _ => Task.FromResult<bool?>(true);
            await FirstRun(record);
            Assert.Equal(BridgeLockStatus.Failed, Stored(record).Status);
            Assert.Equal(MintAttempts, sentWith.Count);

            // Base makes a block final in about 20 minutes: no collection before then.
            Assert.True(AutoRetryFirstWaitSeconds > 20 * 60);
            var failedAt = TimeUtil.GetTime();
            var look = await ToTheLook(record, failedAt);
            Assert.Equal(failedAt + AutoRetryFirstWaitSeconds, look);
            Assert.Equal(0, await RecheckStoppedMintsAsync(failedAt + 20 * 60));
            Assert.Equal(MintAttempts, sentWith.Count);

            // By the look the change is final, and the lists read name the new signer.
            CollectForTests = _ => Signed("new-signer");
            Assert.Equal(1, await RecheckStoppedMintsAsync(look));
            Assert.Equal("new-signer", sentWith.Last());
            Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
        }

        [Fact]
        public async Task AMintLeftShortOfSignaturesByAFailedRead_IsCollectedForAgain_AndMinted()
        {
            var record = NewLock(await Holder(), BridgeLockStatus.Locked);
            // One provider failed the signer-list read: nothing was collected, and nothing sent.
            CollectForTests = _ => Task.FromResult<(Dictionary<string, string>?, int)>((new Dictionary<string, string>(), 2));
            var sends = 0;
            SendMintForTests = _ => { sends++; return Task.FromResult("0xminted"); };
            MintReceiptForTests = _ => Task.FromResult<bool?>(true);
            await FirstRun(record);
            Assert.Equal(BridgeLockStatus.AttestationPending, Stored(record).Status);
            Assert.Equal(0, sends);

            var look = await ToTheLook(record, TimeUtil.GetTime());
            CollectForTests = _ => Signed("signer");
            Assert.Equal(1, await RecheckStoppedMintsAsync(look));
            Assert.Equal(1, sends);
            Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
        }

        [Fact]
        public async Task AMintThatNeverGoesThrough_IsTakenUpABoundedNumberOfTimes_WithGrowingWaits_ThenLeftToTheHolder()
        {
            var record = NewLock(await Holder(), BridgeLockStatus.Failed);
            var collected = 0;
            CollectForTests = _ => { collected++; return Signed("signer"); };
            SendMintForTests = _ => throw Refusal("Insufficient valid signatures");

            var now = TimeUtil.GetTime();
            var waits = new List<long>();
            for (var pass = 0; pass < MaxAutoRetries + 5 && !Stored(record).AutoRetryGaveUp; pass++)
            {
                var look = await ToTheLook(record, now);
                waits.Add(look - now);
                now = look;
                await RecheckStoppedMintsAsync(now);
            }

            Assert.Equal(MaxAutoRetries * MintAttempts, collected);
            // Waits that double after each retry; the last look, which only asks Base before giving up, comes at the first wait.
            Assert.Equal(Enumerable.Range(0, MaxAutoRetries).Select(i => AutoRetryFirstWaitSeconds << i).Append(AutoRetryFirstWaitSeconds), waits);
            var stored = Stored(record);
            Assert.True(stored.AutoRetryGaveUp);
            Assert.Equal(BridgeLockStatus.Failed, stored.Status);
            Assert.Contains("retry it from the wallet", stored.ErrorMessage);
            Assert.Contains("Insufficient valid signatures", stored.ErrorMessage);

            // Left to the holder: nothing is collected or sent again, however long after; Base is asked once a day whether
            // it minted the lock after all.
            Assert.Equal(now + GaveUpLookSeconds, Stored(record).NextAutoRetryAtUtc);
            Assert.Equal(0, await RecheckStoppedMintsAsync(now + GaveUpLookSeconds));
            Assert.Equal(MaxAutoRetries * MintAttempts, collected);
            Assert.Equal(BridgeLockStatus.Failed, Stored(record).Status);
            LockMintedOnBaseForTests = _ => Task.FromResult<bool?>(true);
            Assert.Equal(0, await RecheckStoppedMintsAsync(Stored(record).NextAutoRetryAtUtc!.Value));
            Assert.Equal(BridgeLockStatus.Minted, Stored(record).Status);
            Assert.Equal(MaxAutoRetries * MintAttempts, collected);
        }

        [Fact]
        public async Task ALockWhoseMintWasBegunOnAnotherContract_IsLeftToTheHolderWithAnAlarm_AndAnOlderRecordIsLeftAsBefore()
        {
            var collected = 0;
            CollectForTests = _ => { collected++; return Signed("signer"); };
            var holder = await Holder();
            var otherContract = NewLock(holder, BridgeLockStatus.Failed);
            BridgeLockRecord.Change(otherContract.LockId, r => r.MintContract = "0x00000000000000000000000000000000000000cc");
            var older = NewLock(holder, BridgeLockStatus.Failed);
            BridgeLockRecord.Change(older.LockId, r => r.MintContract = null);

            Assert.Equal(0, await RecheckStoppedMintsAsync(TimeUtil.GetTime()));
            var stored = Stored(otherContract);
            Assert.True(stored.AutoRetryGaveUp);
            Assert.Equal(BridgeLockStatus.Failed, stored.Status);
            Assert.Contains("0x00000000000000000000000000000000000000cc", stored.ErrorMessage);
            Assert.Contains("retry it from the wallet", stored.ErrorMessage);
            Assert.Null(Stored(older).NextAutoRetryAtUtc);

            Assert.Equal(0, await RecheckStoppedMintsAsync(TimeUtil.GetTime() + 365L * 24 * 3600));
            Assert.Equal(0, collected);
            Assert.Null(Stored(older).NextAutoRetryAtUtc);
        }

        [Fact]
        public async Task OnlyThisNodesOwnLocksInAVfxBlock_AreTakenUp_AndNoneWhoseMintIsUnderWay()
        {
            var collected = 0;
            CollectForTests = _ => { collected++; return Signed("signer"); };
            SendMintForTests = _ => Task.FromResult("0xminted");
            MintReceiptForTests = _ => Task.FromResult<bool?>(true);
            var notOurs = NewLock("xNotHeldHere", BridgeLockStatus.Failed);
            var notInABlock = NewLock(await Holder(), BridgeLockStatus.Failed, inAVfxBlock: false);
            var justMade = NewLock(await Holder(), BridgeLockStatus.Locked);
            BridgeLockRecord.Change(justMade.LockId, r => r.CreatedAtUtc = TimeUtil.GetTime());

            Assert.Equal(0, await RecheckStoppedMintsAsync(TimeUtil.GetTime()));
            Assert.Null(Stored(justMade).NextAutoRetryAtUtc); // the run after the lock may still be waiting for its VFX block
            Assert.Equal(0, await RecheckStoppedMintsAsync(TimeUtil.GetTime() + 365L * 24 * 3600));
            Assert.Null(Stored(notOurs).NextAutoRetryAtUtc); // its key is not here: this node cannot send its mint
            Assert.Null(Stored(notInABlock).NextAutoRetryAtUtc); // no VFX block holds the lock: nothing to mint yet

            // A lock whose mint this node is running now is left to that run.
            var running = NewLock(await Holder(), BridgeLockStatus.Failed);
            var look = await ToTheLook(running, TimeUtil.GetTime());
            var inRun = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var letGo = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = CollectAndMint(running, "", async () => { inRun.SetResult(true); await letGo.Task; return (null, 1); },
                () => Task.FromResult<(MintSend, string?)>((MintSend.Confirmed, null)));
            await inRun.Task;
            Assert.Equal(0, await RecheckStoppedMintsAsync(look));
            letGo.SetResult(true);
            await run;
            Assert.Equal(0, collected);
        }
    }
}
