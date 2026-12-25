using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The owner of a web wallet signs every attempt of its creation beforehand, 64 at any number of validators. It is given as many to sign as
    /// a creation among those validators has now, and all of them are taken.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        /// <summary>So many validators that may take part in a key ceremony, with those of the base chain. Before the chain is read.</summary>
        private void ValidatorsUpTo(int count)
        {
            var more = Enumerable.Range(0, count - Signers.Count).Select(i => (Key: NewKey(), Ip: $"46.{33 + i / 250}.{i % 250}.7")).ToList();
            foreach (var (key, _) in more) Holds(key.Address, 5_000M);
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = 20, Hash = $"h20-{Guid.NewGuid():N}",
                Transactions = more.Select(v => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Key.Address, ToAddress = v.Key.Address, Hash = "r-" + v.Key.Address,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Key.Address, IPAddress = v.Ip, FrostPublicKey = v.Key.Pub, IsS3C = false }),
                }).ToList(),
            });
            VBTCValidatorRegistry.InvalidateCache();
            FrostSessionStorage.CeremonyValidatorsForTests = () => FrostDkgAttestation.EligibleAtTip().Count; // else kept for the height, from the test before
        }

        /// <summary>
        /// Prepare and execute, as a web wallet calls them: as many validators as the floor can spare fail one after another, and before each of
        /// them another has no room for a moment. The ceremony completes, each attempt under a session, a vault UID and a delegation of its own.
        /// One session more than it was given to sign is not looked at.
        /// </summary>
        [Theory]
        [InlineData(40, 64)]
        [InlineData(512, 216)]
        public async Task AWebWallet_SignsAsManyAttemptsAsItsCreationMayNeed(int validators, int attempts)
        {
            using var reachable = new Reachable();
            ValidatorsUpTo(validators);
            await Start();
            var prior = (Globals.CeremonyStartSignedHeight, Globals.VbtcV2DkgAttestationHeight);
            Globals.CeremonyStartSignedHeight = Globals.VbtcV2DkgAttestationHeight = Globals.LastBlock.Height + 1; // the starts signed in full, and the floor
            var owner = NewKey();
            Holds(owner.Address, 100M);
            string Sign(string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, owner.Key, owner.Pub);
            var needed = FrostDkgAttestation.RequiredParticipants(validators);
            var (failing, refused) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
            var (ran, last) = (new List<(string Uid, string Session, PreSignedUse Use)>(), 0);
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, _) =>
            {
                ran.Add((uid, auth!.SessionId, new PreSignedUse(auth.Coordinator?.Address, auth.DelegationSignature)));
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                if (failing.Count == 0) failing.UnionWith(here.Skip(needed));
                if (here.FirstOrDefault(failing.Contains) is { } slow)
                {
                    if (ran.Count % 2 == 1 && here.FirstOrDefault(a => !failing.Contains(a) && refused.Add(a)) is { } full)
                    {
                        attempt.Failed[full] = "refused the DKG start (HTTP 429)";
                        attempt.Busy.Add(full);
                    }
                    else attempt.Failed[slow] = "did not finish the key ceremony";
                    return Task.FromResult(attempt);
                }
                last = here.Count;
                attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = here };
                return Task.FromResult(attempt);
            };
            try
            {
                var controller = new VBTCController();
                var prepared = JObject.Parse(await controller.PrepareMPCCeremonyRaw(new PrepareMPCCeremonyRawPayload { OwnerAddress = owner.Address }));
                Assert.True((bool)prepared["Success"]!, (string?)prepared["Message"]);
                Assert.Equal((validators, attempts - 1), ((int)prepared["ValidatorCount"]!, prepared["RetrySessions"]!.Count()));
                var payload = JsonConvert.SerializeObject(new ExecuteMPCCeremonyRawPayload
                {
                    OwnerAddress = owner.Address, CeremonyId = (string)prepared["CeremonyId"]!, SessionId = (string)prepared["SessionId"]!,
                    StartTimestamp = (long)prepared["StartTimestamp"]!, StartSignature = Sign((string)prepared["StartMessage"]!),
                    ShareDistributionTimestamp = (long)prepared["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign((string)prepared["ShareDistributionMessage"]!),
                    DelegationSignature = Sign((string)prepared["DelegationMessage"]!),
                    RetrySessions = prepared["RetrySessions"]!.Select(r => new RawCeremonySession
                    {
                        SessionId = (string)r["SessionId"]!, StartTimestamp = (long)r["StartTimestamp"]!, StartSignature = Sign((string)r["StartMessage"]!),
                        ShareDistributionTimestamp = (long)r["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign((string)r["ShareDistributionMessage"]!),
                        ContractUid = (string)r["ContractUid"]!, DelegationSignature = Sign((string)r["DelegationMessage"]!),
                    }).Append(new RawCeremonySession { SessionId = "one more than it was given", StartSignature = "not looked at" }).ToList(),
                });
                var begun = JObject.Parse(await controller.ExecuteMPCCeremonyRaw(JsonConvert.DeserializeObject<ExecuteMPCCeremonyRawPayload>(payload)!));
                Assert.True((bool)begun["Success"]!, begun.ToString());
                var status = await Ended((string)prepared["CeremonyId"]!);
                Assert.True(last == needed, $"{status["ErrorMessage"]} with {last} of the {needed} needed after {ran.Count} attempts");
                Assert.Equal(2 * (validators - needed) + 1, ran.Count);
                Assert.Equal((ran.Count, ran.Count, ran.Count), (ran.Select(r => r.Uid).Distinct().Count(), ran.Select(r => r.Session).Distinct().Count(), ran.Select(r => r.Use.Delegation).Distinct().Count()));
                Assert.All(ran, r => Assert.Equal((string)prepared["CoordinatorAddress"]!, r.Use.Coordinator));
            }
            finally { (FrostMPCService.AttemptRunnerForTests, FrostSessionStorage.CeremonyValidatorsForTests, (Globals.CeremonyStartSignedHeight, Globals.VbtcV2DkgAttestationHeight)) = (null, null, prior); }
        }

        /// <summary>
        /// The fee that a web wallet's owner signed beforehand is good for some minutes yet as the creation begins, prepared and executed as that wallet
        /// calls it. Two of forty validators ask for it, one of the others fails, and the fee is sent then, not left to lapse as attempts remain.
        /// Where it is good for long, the creation goes on without those two.
        /// </summary>
        [Theory]
        [InlineData(45 * 60, true)]
        [InlineData(60, false)]
        public async Task ASignedFeeThatLapsesSoon_IsSentOnceAnAttemptWithoutItFailed(int signedAgo, bool isSent)
        {
            using var reachable = new Reachable();
            ValidatorsUpTo(40);
            await Start();
            FrostSessionStorage.DkgPriorityFeePerPlace = 1M;
            var prior = (Globals.CeremonyStartSignedHeight, Globals.VbtcV2DkgAttestationHeight);
            Globals.CeremonyStartSignedHeight = Globals.VbtcV2DkgAttestationHeight = Globals.LastBlock.Height + 1;
            var owner = NewKey();
            Holds(owner.Address, 100M);
            using var chain = new Miner(owner.Address);
            var (ran, asking) = (new List<int>(), new HashSet<string>(StringComparer.Ordinal));
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, _) =>
            {
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                var here = participants.Select(p => p.ValidatorAddress).ToList();
                ran.Add(here.Count);
                if (ran.Count == 1)
                {
                    asking.UnionWith(here.Take(2));
                    foreach (var address in asking) { attempt.Failed[address] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add(address); }
                }
                else if (ran.Count == 2) (attempt.Began, attempt.Failed[here[0]]) = (true, "did not finish the key ceremony");
                else attempt.Result = new FrostDKGResult { TaprootAddress = "tb1q", ParticipantAddresses = here };
                return Task.FromResult(attempt);
            };
            try
            {
                var begun = await FrostDkgStartSignatureReuseTests.CreateFromAWebWallet(owner.Key, owner.Pub, owner.Address, signedAgo);
                Assert.True((bool)begun["Success"]!, begun.ToString());
                await chain.Until(Ended((string)begun["CeremonyId"]!));
                Assert.Equal((isSent ? "40 38 39" : "40 38 37", isSent ? 1M : 0M), (string.Join(" ", ran), chain.Paid));
            }
            finally { (FrostMPCService.AttemptRunnerForTests, FrostSessionStorage.CeremonyValidatorsForTests, (Globals.CeremonyStartSignedHeight, Globals.VbtcV2DkgAttestationHeight)) = (null, null, prior); }
        }

        private readonly record struct PreSignedUse(string? Coordinator, string? Delegation);
    }
}
