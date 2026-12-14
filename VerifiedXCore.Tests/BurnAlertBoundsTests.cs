using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a committee caster's burn alerts can make a node keep is bounded: no text field longer than a real one, at
    /// most MaxUnverifiedAlertsPerCaster burns per caster that the node has not found on Base, and those are dropped
    /// after UNVERIFIED_ALERT_TTL_MINUTES; on a node that is not a block caster, so are those found on Base, with the round
    /// text held for them, and no proposal or confirmation text is longer than a real one. Alerts, proposals and
    /// confirmations go through HandleBurnAlert, HandleBurnExitProposal and HandleBurnExitConfirmation, as the validator
    /// API routes send them.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BurnAlertBoundsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorIsTestNet;
        private readonly Block _priorLastBlock;
        private readonly bool _priorIsBlockCaster;
        private readonly (PrivateKey Key, string Pub, string Address) _caster;
        private readonly (PrivateKey Key, string Pub, string Address) _otherCaster;
        private readonly List<string> _sent = new();
        private readonly string _run = Guid.NewGuid().ToString("N");

        public BurnAlertBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"burn_alert_bounds_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorIsTestNet = Globals.IsTestNet;
            Globals.IsTestNet = false; // the keys made here have mainnet addresses, and the fallback committee is this network's
            _priorLastBlock = Globals.LastBlock;
            _priorIsBlockCaster = Globals.IsBlockCaster;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 100 };
            _caster = NewKey();
            _otherCaster = NewKey();
            Globals.BootstrapCasterAddresses.Add(_caster.Address);
            Globals.BootstrapCasterAddresses.Add(_otherCaster.Address);
        }

        public void Dispose()
        {
            var records = (ConcurrentDictionary<string, ProcessedBurnRecord>)typeof(BurnExitConsensusService)
                .GetField("_processedBurns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (var hash in _sent) records.TryRemove(hash, out _);
            foreach (var hash in _sent) Confirmations().TryRemove(hash, out _);
            foreach (var hash in _sent) Proposals().TryRemove(hash, out _);
            Globals.IsBlockCaster = _priorIsBlockCaster;
            Globals.BootstrapCasterAddresses.Remove(_caster.Address);
            Globals.BootstrapCasterAddresses.Remove(_otherCaster.Address);
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.IsTestNet = _priorIsTestNet;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey, string, string) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        /// <summary>A fresh alert the caster signed, for a burn that is not on Base.</summary>
        private BurnAlert Alert((PrivateKey Key, string Pub, string Address) caster, int n, string? lockId = null, string? burner = null)
        {
            var hash = $"0x{_run}{new string('0', 24)}{n:x8}";
            var timestamp = TimeUtil.GetTime();
            const string destination = "xDestinationAddressForTheUnlock000";
            var message = BridgeCasterConsensus.BuildAlertMessage(hash, "POOL_EXIT", 100_000, destination, caster.Address, timestamp);
            _sent.Add(hash);
            return new BurnAlert
            {
                BaseBurnTxHash = hash, ExitType = BurnExitType.VfxPoolUnlock, VfxLockId = lockId ?? "lock", VfxDestinationAddress = destination,
                Amount = 0.001M, BurnerAddress = burner ?? "0x00000000000000000000000000000000000000aa", SenderCasterAddress = caster.Address,
                Timestamp = timestamp, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, caster.Key, caster.Pub),
            };
        }

        private int Kept() => _sent.Count(hash => ProcessedBurnForTests(hash) != null);

        private static ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitConfirmation>> Confirmations() =>
            (ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitConfirmation>>)typeof(BurnExitConsensusService)
                .GetField("_confirmations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private static ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitProposal>> Proposals() =>
            (ConcurrentDictionary<string, ConcurrentDictionary<string, BurnExitProposal>>)typeof(BurnExitConsensusService)
                .GetField("_proposals", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private static bool HoldsConfirmation(string burn, string caster) =>
            Confirmations().TryGetValue(burn, out var held) && held.ContainsKey(caster);

        private static bool HoldsProposal(string burn, string caster) =>
            Proposals().TryGetValue(burn, out var held) && held.ContainsKey(caster);

        /// <summary>A fresh confirmation the caster signed for the burn as this node holds it, electing <paramref name="handler"/>.</summary>
        private static BurnExitConfirmation Confirmation((PrivateKey Key, string Pub, string Address) caster, string burn, string handler)
        {
            var timestamp = TimeUtil.GetTime();
            var record = ProcessedBurnForTests(burn)!;
            return new BurnExitConfirmation
            {
                BaseBurnTxHash = burn, ConfirmingCasterAddress = caster.Address, AgreedHandlerAddress = handler, Timestamp = timestamp,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(RoundVoteMessage(record, timestamp, VBTCService.NextBlockHeight), caster.Key, caster.Pub),
                HandlerSignature = VerifiedXCore.Services.SignatureService.CreateSignature(
                    BridgeCasterConsensus.BuildConfirmationHandlerMessage(burn, caster.Address, handler, timestamp), caster.Key, caster.Pub),
            };
        }

        /// <summary>A fresh proposal the caster signed for the burn.</summary>
        private static BurnExitProposal Proposal((PrivateKey Key, string Pub, string Address) caster, string burn)
        {
            var timestamp = TimeUtil.GetTime();
            var hash = BridgeCasterConsensus.ComputeProposalHash(caster.Address, burn, timestamp);
            return new BurnExitProposal
            {
                BaseBurnTxHash = burn, ProposerCasterAddress = caster.Address, ProposerHash = hash, Timestamp = timestamp,
                Signature = VerifiedXCore.Services.SignatureService.CreateSignature(
                    BridgeCasterConsensus.BuildProposalMessage(burn, caster.Address, hash, timestamp), caster.Key, caster.Pub),
            };
        }

        /// <summary>The same signature, spelled with whitespace the base64 reader skips (a node takes it before the canonical-signature height).</summary>
        private static string Padded(string signature, int length)
        {
            var dot = signature.IndexOf('.');
            return signature[..dot] + new string(' ', length - signature.Length) + signature[dot..];
        }

        [Fact]
        public async Task OneCastersAlerts_ForBurnsNotOnBase_AreKeptUpToTheLimit()
        {
            for (var i = 0; i < MaxUnverifiedAlertsPerCaster * 4; i++)
                await HandleBurnAlert(Alert(_caster, i));

            Assert.Equal(MaxUnverifiedAlertsPerCaster, Kept());
        }

        [Fact]
        public async Task ACasterAtItsLimit_DoesNotHoldBackAnotherCaster()
        {
            for (var i = 0; i < MaxUnverifiedAlertsPerCaster + 5; i++)
                await HandleBurnAlert(Alert(_caster, i));
            var fromOther = Alert(_otherCaster, 1000);
            await HandleBurnAlert(fromOther);

            Assert.Equal(_otherCaster.Address, ProcessedBurnForTests(fromOther.BaseBurnTxHash)?.AlertedBy);
        }

        [Fact]
        public async Task BurnsFoundOnBase_DoNotCountAgainstTheirCaster()
        {
            for (var i = 0; i < MaxUnverifiedAlertsPerCaster; i++)
                await HandleBurnAlert(Alert(_caster, i));
            foreach (var hash in _sent.ToList())
                ProcessedBurnForTests(hash)!.FoundOnBase = true; // as a consensus round marks a burn it verified

            var next = Alert(_caster, 2000);
            await HandleBurnAlert(next);

            Assert.NotNull(ProcessedBurnForTests(next.BaseBurnTxHash));
        }

        [Fact]
        public async Task AlertsLookedUpAndNotOnBase_StillCountAgainstTheirCaster()
        {
            // Base answers that none of these is a burn; a consensus round on each marks it failed.
            BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => (false, null, "No matching burn event in receipt");
            try
            {
                var round = typeof(BurnExitConsensusService).GetMethod("RunConsensusRound", BindingFlags.NonPublic | BindingFlags.Static)!;
                for (var i = 0; i < MaxUnverifiedAlertsPerCaster; i++)
                {
                    var alert = Alert(_caster, i);
                    await HandleBurnAlert(alert);
                    await (Task)round.Invoke(null, new object[] { alert.BaseBurnTxHash })!;
                    Assert.Equal(BurnExitStatus.Failed, ProcessedBurnForTests(alert.BaseBurnTxHash)!.Status);
                }

                for (var i = 100; i < 100 + MaxUnverifiedAlertsPerCaster; i++)
                    await HandleBurnAlert(Alert(_caster, i));

                Assert.Equal(MaxUnverifiedAlertsPerCaster, Kept());
            }
            finally { BaseBridgeService.BurnEventsForTests = null; }
        }

        [Fact]
        public async Task ABurnBeingLookedUp_StillCountsAgainstItsCaster()
        {
            for (var i = 0; i < MaxUnverifiedAlertsPerCaster; i++)
                await HandleBurnAlert(Alert(_caster, i));
            ProcessedBurnForTests(_sent[0])!.Status = BurnExitStatus.InConsensus; // as a round holds it while Base is asked

            await HandleBurnAlert(Alert(_caster, 4000));

            Assert.Equal(MaxUnverifiedAlertsPerCaster, Kept());

            // And it is not dropped from under its round, however old.
            ProcessedBurnForTests(_sent[0])!.DetectedAt = DateTime.UtcNow.AddMinutes(-(UNVERIFIED_ALERT_TTL_MINUTES + 1));
            PruneExpiredRecords();
            Assert.NotNull(ProcessedBurnForTests(_sent[0]));
        }

        [Fact]
        public async Task AnAlertedBurnThisNodesWatchReadsFromBase_IsKeptPastTheTime_AndFreesItsCaster()
        {
            Globals.IsBlockCaster = true; // a block caster puts it to a round
            for (var i = 0; i < MaxUnverifiedAlertsPerCaster; i++)
                await HandleBurnAlert(Alert(_caster, i));
            var seen = _sent[0];

            Assert.True(IsAlreadyProcessed(seen)); // the watch of Base asks this for each burn it reads
            ProcessedBurnForTests(seen)!.DetectedAt = DateTime.UtcNow.AddMinutes(-(UNVERIFIED_ALERT_TTL_MINUTES + 1));
            PruneExpiredRecords();

            Assert.NotNull(ProcessedBurnForTests(seen));
            var next = Alert(_caster, 3000);
            await HandleBurnAlert(next);
            Assert.NotNull(ProcessedBurnForTests(next.BaseBurnTxHash));
            Assert.False(IsAlreadyProcessed("0xnot-tracked"));
        }

        [Fact]
        public async Task AnAlertWithAnOversizedField_IsNotKept_AndAnOrdinaryOneIs()
        {
            var huge = new string('A', 1024 * 1024);
            var longLock = Alert(_caster, 1, lockId: huge);
            var longBurner = Alert(_caster, 2, burner: huge);
            var atTheLimit = Alert(_caster, 3, lockId: new string('a', MaxAlertFieldLength));
            var ordinary = Alert(_caster, 4);

            foreach (var alert in new[] { longLock, longBurner, atTheLimit, ordinary })
                await HandleBurnAlert(alert);

            Assert.Null(ProcessedBurnForTests(longLock.BaseBurnTxHash));
            Assert.Null(ProcessedBurnForTests(longBurner.BaseBurnTxHash));
            Assert.NotNull(ProcessedBurnForTests(atTheLimit.BaseBurnTxHash));
            var kept = ProcessedBurnForTests(ordinary.BaseBurnTxHash);
            Assert.NotNull(kept);
            Assert.Equal(BurnExitStatus.Pending, kept!.Status);
            Assert.Equal(0.001M, kept.Amount);
        }

        [Fact]
        public async Task AnAlertedBurnNeverFoundOnBase_IsDroppedAfterItsTime_AndOneFoundIsKept()
        {
            Globals.IsBlockCaster = true; // a block caster puts the one found to a round
            var never = Alert(_caster, 1);
            var found = Alert(_caster, 2);
            var recent = Alert(_caster, 3);
            foreach (var alert in new[] { never, found, recent })
                await HandleBurnAlert(alert);
            var old = DateTime.UtcNow.AddMinutes(-(UNVERIFIED_ALERT_TTL_MINUTES + 1));
            ProcessedBurnForTests(never.BaseBurnTxHash)!.DetectedAt = old;
            ProcessedBurnForTests(found.BaseBurnTxHash)!.DetectedAt = old;
            ProcessedBurnForTests(found.BaseBurnTxHash)!.FoundOnBase = true;

            PruneExpiredRecords();

            Assert.Null(ProcessedBurnForTests(never.BaseBurnTxHash));
            Assert.NotNull(ProcessedBurnForTests(found.BaseBurnTxHash));
            Assert.NotNull(ProcessedBurnForTests(recent.BaseBurnTxHash));

            // Its caster has room again.
            for (var i = 10; i < 10 + MaxUnverifiedAlertsPerCaster; i++)
                await HandleBurnAlert(Alert(_caster, i));
            Assert.Equal(MaxUnverifiedAlertsPerCaster, _sent.Count(h => ProcessedBurnForTests(h) is { FoundOnBase: false }));
        }

        [Fact]
        public async Task OnANodeThatIsNotABlockCaster_AnAlertedBurnFoundOnBase_IsDroppedAfterItsTime_WithItsRoundText()
        {
            Globals.IsBlockCaster = false;
            var old = Alert(_caster, 1);
            var recent = Alert(_caster, 2);
            foreach (var alert in new[] { old, recent })
            {
                await HandleBurnAlert(alert);
                // The watch of Base reads the burn: the record is found on Base and no longer counts against its caster.
                Assert.True(IsAlreadyProcessed(alert.BaseBurnTxHash, BurnExitType.VfxPoolUnlock, alert.Amount, alert.BurnerAddress, "", alert.VfxDestinationAddress));
                HandleBurnExitProposal(Proposal(_otherCaster, alert.BaseBurnTxHash));
                HandleBurnExitConfirmation(Confirmation(_otherCaster, alert.BaseBurnTxHash, _otherCaster.Address));
                Assert.True(HoldsProposal(alert.BaseBurnTxHash, _otherCaster.Address));
                Assert.True(HoldsConfirmation(alert.BaseBurnTxHash, _otherCaster.Address));
            }
            ProcessedBurnForTests(old.BaseBurnTxHash)!.DetectedAt = DateTime.UtcNow.AddMinutes(-(UNVERIFIED_ALERT_TTL_MINUTES + 1));

            PruneExpiredRecords();

            Assert.Null(ProcessedBurnForTests(old.BaseBurnTxHash));
            Assert.False(HoldsProposal(old.BaseBurnTxHash, _otherCaster.Address));
            Assert.False(HoldsConfirmation(old.BaseBurnTxHash, _otherCaster.Address));
            // One within its time is kept, with its round text.
            Assert.NotNull(ProcessedBurnForTests(recent.BaseBurnTxHash));
            Assert.True(HoldsConfirmation(recent.BaseBurnTxHash, _otherCaster.Address));
        }

        [Fact]
        public async Task OnABlockCaster_AnAlertedBurnFoundOnBase_IsKeptPastTheTime_UntilItsRoundSettlesIt()
        {
            Globals.IsBlockCaster = true;
            var alert = Alert(_caster, 1);
            await HandleBurnAlert(alert);
            Assert.True(IsAlreadyProcessed(alert.BaseBurnTxHash, BurnExitType.VfxPoolUnlock, alert.Amount, alert.BurnerAddress, "", alert.VfxDestinationAddress));
            HandleBurnExitConfirmation(Confirmation(_otherCaster, alert.BaseBurnTxHash, _otherCaster.Address));
            ProcessedBurnForTests(alert.BaseBurnTxHash)!.DetectedAt = DateTime.UtcNow.AddMinutes(-(UNVERIFIED_ALERT_TTL_MINUTES + 1));

            PruneExpiredRecords();

            Assert.NotNull(ProcessedBurnForTests(alert.BaseBurnTxHash));
            Assert.True(HoldsConfirmation(alert.BaseBurnTxHash, _otherCaster.Address));
        }

        [Fact]
        public async Task OnANodeThatIsNotABlockCaster_APoolUnlockWatchedForAReorganisation_IsKept()
        {
            // A pool unlock the chain holds is watched for a reorganisation whatever the node: not dropped as waiting.
            Globals.IsBlockCaster = false;
            var alert = Alert(_caster, 1);
            await HandleBurnAlert(alert);
            Assert.True(IsAlreadyProcessed(alert.BaseBurnTxHash));
            var record = ProcessedBurnForTests(alert.BaseBurnTxHash)!;
            record.Status = BurnExitStatus.Complete;
            record.RedemptionSeenAtBlock = 90;
            record.DetectedAt = DateTime.UtcNow.AddDays(-2);

            PruneExpiredRecords();

            Assert.NotNull(ProcessedBurnForTests(alert.BaseBurnTxHash));
        }

        [Fact]
        public async Task AConfirmationWithAnOversizedField_IsNotHeld_AndAnOrdinaryOneIs()
        {
            var alert = Alert(_caster, 1);
            await HandleBurnAlert(alert);
            var burn = alert.BaseBurnTxHash;

            var longHandler = Confirmation(_otherCaster, burn, new string('x', 64 * 1024));
            HandleBurnExitConfirmation(longHandler);
            Assert.False(HoldsConfirmation(burn, _otherCaster.Address));

            var paddedVote = Confirmation(_otherCaster, burn, _otherCaster.Address);
            paddedVote.Signature = Padded(paddedVote.Signature, 64 * 1024);
            HandleBurnExitConfirmation(paddedVote);
            Assert.False(HoldsConfirmation(burn, _otherCaster.Address));

            var paddedHandler = Confirmation(_otherCaster, burn, _otherCaster.Address);
            paddedHandler.HandlerSignature = Padded(paddedHandler.HandlerSignature, 64 * 1024);
            HandleBurnExitConfirmation(paddedHandler);
            Assert.False(HoldsConfirmation(burn, _otherCaster.Address));

            var atTheLimit = Confirmation(_otherCaster, burn, _otherCaster.Address);
            atTheLimit.HandlerSignature = Padded(atTheLimit.HandlerSignature, MaxRoundSignatureLength);
            HandleBurnExitConfirmation(atTheLimit);
            Assert.True(HoldsConfirmation(burn, _otherCaster.Address));

            Confirmations()[burn].Clear();
            var ordinary = Confirmation(_otherCaster, burn, _otherCaster.Address);
            HandleBurnExitConfirmation(ordinary);
            Assert.Equal(ordinary.HandlerSignature, Confirmations()[burn][_otherCaster.Address].HandlerSignature);
        }

        [Fact]
        public async Task AProposalWithAnOversizedSignature_IsNotHeld_AndAnOrdinaryOneIs()
        {
            var alert = Alert(_caster, 1);
            await HandleBurnAlert(alert);
            var burn = alert.BaseBurnTxHash;

            var padded = Proposal(_otherCaster, burn);
            padded.Signature = Padded(padded.Signature, 64 * 1024);
            HandleBurnExitProposal(padded);
            Assert.False(HoldsProposal(burn, _otherCaster.Address));

            // The same spelling within the limit is taken: the longer one was refused for its length alone.
            var atTheLimit = Proposal(_otherCaster, burn);
            atTheLimit.Signature = Padded(atTheLimit.Signature, MaxRoundSignatureLength);
            HandleBurnExitProposal(atTheLimit);
            Assert.True(HoldsProposal(burn, _otherCaster.Address));

            Proposals()[burn].Clear();
            HandleBurnExitProposal(Proposal(_otherCaster, burn));
            Assert.True(HoldsProposal(burn, _otherCaster.Address));
        }
    }
}
