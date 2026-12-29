using NBitcoin;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Net.Http.Json;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// FROST MPC Service - Coordinates DKG and signing ceremonies across validators
    /// This is the C# orchestration layer that wraps the FROST protocol
    /// </summary>
    public class FrostMPCService
    {
        private static HttpClient _httpClient = FrostPeerHttp.ForCeremonies(TimeSpan.FromSeconds(30));

        /// <summary>Tests only: the client the signing ceremony's requests go through.</summary>
        internal static HttpClient SigningHttpForTests { get => _httpClient; set => _httpClient = value; }

        /// <summary>The longest one holder is waited for in a phase of a signing ceremony.</summary>
        internal static TimeSpan SigningPeerDeadline = TimeSpan.FromSeconds(30);
        /// <summary>
        /// Once enough holders have answered a phase, how much longer the others get. A holder that takes a request and
        /// does not answer it then costs a ceremony this, and no longer the whole of <see cref="SigningPeerDeadline"/>.
        /// </summary>
        internal static TimeSpan SigningGrace = TimeSpan.FromSeconds(3);
        /// <summary>The longest one holder is waited for when it is asked again for a share it has not sent.</summary>
        internal static TimeSpan SharePollDeadline = TimeSpan.FromSeconds(10);
        /// <summary>
        /// The longest Round 2 of one session lasts, from the moment the commitment set is sent: a holder gives its share
        /// in a few seconds. Whoever has given none when it ends is named as withholding it, while the run the session is
        /// part of still has time to say so.
        /// </summary>
        internal static TimeSpan SigningRound2Window = TimeSpan.FromSeconds(20);
        /// <summary>
        /// Once half of a session's signers have given their shares, how much longer the others get. A holder that gives
        /// its share later than that in every session is named and left out, where it used to slow each one down unnamed.
        /// </summary>
        internal static TimeSpan SigningRound2Grace = TimeSpan.FromSeconds(10);
        /// <summary>The part of a signing Round 2's window a manifest exchange gets before the whole set is posted instead.</summary>
        internal static TimeSpan ManifestShareOfRound2 = TimeSpan.FromSeconds(10);
        /// <summary>
        /// The deadline of the run this ceremony is part of (a transaction signed input after input), when its caller
        /// set one: the ceremony stops waiting when it passes.
        /// </summary>
        internal static readonly AsyncLocal<CancellationToken> RunDeadline = new();

        /// <summary>
        /// Dedicated long-timeout HttpClient for DKG Round 2 share generation.
        /// FROST crypto with 85+ participants involves generating 84 secret shares per validator,
        /// which can take significant time. 90-second timeout accommodates this.
        /// </summary>
        // An honest Round 2 output is a few hundred bytes per participant; a larger answer fails its sender, not its
        // recipients.
        private static HttpClient _ceremonyHttpClient = FrostPeerHttp.ForCeremonies(TimeSpan.FromSeconds(90));
        /// <summary>Tests only: the client a key ceremony's heavy rounds are sent with.</summary>
        internal static HttpClient CeremonyHttpForTests { get => _ceremonyHttpClient; set => _ceremonyHttpClient = value; }

        #region Validator Reachability

        /// <summary>
        /// Dedicated short-timeout HttpClient for health check probes.
        /// Uses a 5-second timeout so we don't wait 30 seconds per offline validator. On a connection pool of its own: on
        /// the short requests' pool, a few slow pin, backup or report requests to a validator used up the 5 seconds and a
        /// working validator was marked unreachable.
        /// </summary>
        private static readonly HttpClient _probeHttpClient = FrostPeerHttp.ForProbes(TimeSpan.FromSeconds(5));

        /// <summary>Tests only: the client the reachability probe asks through.</summary>
        internal static HttpClient ProbeHttpForTests => _probeHttpClient;

        /// <summary>The client a vault's pins are read through: a short request whose answer grows with the vault's signed withdrawals.</summary>
        private static HttpClient _pinsHttpClient = FrostPeerHttp.ForShortRequests(TimeSpan.FromSeconds(5), FrostPeerHttp.PinsAnswerBytes);

        /// <summary>Tests only: the client a vault's pins are read through.</summary>
        internal static HttpClient PinsHttpForTests { get => _pinsHttpClient; set => _pinsHttpClient = value; }

        /// <summary>
        /// Probe all validators to find which ones are actually reachable on the FROST port.
        /// Uses the /health endpoint with a short timeout to quickly identify online validators.
        /// This prevents the DKG ceremony from being passed 34 validators when only 4 are online.
        /// </summary>
        /// <param name="validators">All registered/active validators to probe</param>
        /// <param name="takesDelegatedStarts">Filled with the reachable validators whose answer says they take a web wallet's
        /// start delegated to a coordinator key below the signed-start height (FrostDkgLeaderAuth.DelegatedStartsField).</param>
        /// <returns>List of validators that responded successfully to the health check</returns>
        public static Task<List<VBTCValidator>> ProbeValidatorReachability(List<VBTCValidator> validators) =>
            ProbeValidatorReachability(validators, null);

        public static async Task<List<VBTCValidator>> ProbeValidatorReachability(List<VBTCValidator> validators,
            System.Collections.Concurrent.ConcurrentDictionary<string, bool>? takesDelegatedStarts)
        {
            var reachable = new System.Collections.Concurrent.ConcurrentBag<VBTCValidator>();
            var unreachableCount = 0;

            LogUtility.Log($"[FROST MPC] Probing {validators.Count} validators for FROST port reachability...", 
                "FrostMPCService.ProbeValidatorReachability");

            var tasks = validators.Select(async validator =>
            {
                try
                {
                    // Validate IP before making HTTP call
                    if (!InputValidationHelper.ValidateValidatorIPAddress(validator.IPAddress, out string ipError))
                    {
                        Interlocked.Increment(ref unreachableCount);
                        return;
                    }

                    var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/health";
                    var response = await _probeHttpClient.GetAsync(url);

                    if (response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync();
                        if (body.Contains("\"Success\":true") || body.Contains("\"Success\": true"))
                        {
                            reachable.Add(validator);
                            if (takesDelegatedStarts != null && TakesDelegatedStarts(body)) takesDelegatedStarts[validator.ValidatorAddress] = true;
                            return;
                        }
                    }

                    Interlocked.Increment(ref unreachableCount);
                }
                catch
                {
                    // Timeout or connection refused — validator is offline
                    Interlocked.Increment(ref unreachableCount);
                }
            });

            await Task.WhenAll(tasks);

            var reachableList = reachable.ToList();

            LogUtility.Log($"[FROST MPC] Reachability probe complete: {reachableList.Count}/{validators.Count} validators online on FROST port {Globals.FrostValidatorPort}. " +
                $"({unreachableCount} unreachable)", "FrostMPCService.ProbeValidatorReachability");

            if (reachableList.Count > 0)
            {
                var addressList = string.Join(", ", reachableList.Select(v => v.ValidatorAddress));
                LogUtility.Log($"[FROST MPC] Reachable validators: {addressList}", "FrostMPCService.ProbeValidatorReachability");
            }

            return reachableList;
        }

        /// <summary>One outstanding signed withdrawal tx on a contract, merged across the validators that report it.</summary>
        public sealed class ContractPinView
        {
            public string WithdrawalRequestHash { get; set; } = "";
            public string BtcTxId { get; set; } = "";
            public HashSet<string> Outpoints { get; set; } = new();
            /// <summary>True only when every validator that reported the pin marks it reclaimable (a withheld tx).</summary>
            public bool Reclaimable { get; set; }
        }

        /// <summary>
        /// Reads /frost/pins/{scUID} from the contract's validators so a withdrawal is built from coins no other
        /// withdrawal's signed transaction holds. Pins are merged by withdrawal; a pin is reclaimable only when
        /// every validator reporting it agrees (the stricter view wins). AnyAnswered is false when no validator
        /// served the endpoint (older build or unreachable) — the build then proceeds without exclusions and a
        /// validator refusal names the held coins instead.
        /// </summary>
        public static async Task<(bool AnyAnswered, List<ContractPinView> Pins)> FetchContractPins(string scUID, List<VBTCValidator> validators)
        {
            var merged = new System.Collections.Concurrent.ConcurrentDictionary<string, ContractPinView>(StringComparer.OrdinalIgnoreCase);
            var answered = 0;

            var tasks = validators.Select(async validator =>
            {
                try
                {
                    if (!InputValidationHelper.ValidateValidatorIPAddress(validator.IPAddress, out _))
                        return;
                    var response = await _pinsHttpClient.GetAsync($"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/pins/{Uri.EscapeDataString(scUID)}");
                    if (!response.IsSuccessStatusCode)
                        return;
                    // Read as the fields a pin has and nothing else: whatever more an answer holds is passed over, not kept.
                    var body = JsonConvert.DeserializeObject<PinsAnswer>(await response.Content.ReadAsStringAsync());
                    if (body?.Success != true)
                        return;
                    Interlocked.Increment(ref answered);

                    foreach (var p in body.Pins ?? new List<PinAnswer?>())
                    {
                        var wrh = p?.WithdrawalRequestHash ?? "";
                        if (string.IsNullOrEmpty(wrh))
                            continue;
                        var reclaimable = p!.Reclaimable == true;
                        var outpoints = (p.Outpoints ?? new List<string?>()).Where(o => o != null).Select(o => o!).ToList();
                        merged.AddOrUpdate(wrh,
                            _ => new ContractPinView
                            {
                                WithdrawalRequestHash = wrh,
                                BtcTxId = p.BtcTxId ?? "",
                                Outpoints = outpoints.Select(o => o.ToLowerInvariant()).ToHashSet(),
                                Reclaimable = reclaimable
                            },
                            (_, existing) =>
                            {
                                lock (existing)
                                {
                                    foreach (var o in outpoints) existing.Outpoints.Add(o.ToLowerInvariant());
                                    existing.Reclaimable &= reclaimable;
                                }
                                return existing;
                            });
                    }
                }
                catch (Exception ex)
                {
                    // Unreachable or older validator, or an answer that could not be read: it contributes nothing; its
                    // refusal (if any) surfaces at signing.
                    LogUtility.Log($"[FROST MPC] Pins of {scUID} not read from {validator.ValidatorAddress}: {ex.Message}", "FrostMPCService.FetchContractPins");
                }
            });

            await Task.WhenAll(tasks);
            return (answered > 0, merged.Values.ToList());
        }

        /// <summary>A validator's answer to a request for a vault's pins, as far as it is read.</summary>
        private sealed class PinsAnswer
        {
            public bool? Success { get; set; }
            public List<PinAnswer?>? Pins { get; set; }
        }

        private sealed class PinAnswer
        {
            public string? WithdrawalRequestHash { get; set; }
            public string? BtcTxId { get; set; }
            public List<string?>? Outpoints { get; set; }
            public bool? Reclaimable { get; set; }
        }

        #endregion

        #region DKG Ceremony - Taproot Address Generation

        /// <summary>The outcome of a key ceremony run: the result, the contract UID it was attested for, and who was dropped.</summary>
        public sealed class FrostDkgRun
        {
            public FrostDKGResult? Result { get; set; }
            /// <summary>The contract UID the validators attested and stored their key packages under (see CoordinateDKGCeremony).</summary>
            public string? ContractUID { get; set; }
            public int Attempts { get; set; }
            /// <summary>Participants dropped from the ceremony, with the reason (address -> reason).</summary>
            public Dictionary<string, string> Excluded { get; } = new(StringComparer.Ordinal);
            public string? Error { get; set; }
            /// <summary>
            /// For a creation that failed for want of places: the least priority fee with which it would have had the validators it needs, as
            /// they said when they last refused it (FrostSessionStorage.DkgFeeThatWins). Null when no fee would have been enough. Its owner
            /// decides whether to begin again with it.
            /// </summary>
            public decimal? PriorityFeeThatWins { get; set; }
        }

        internal sealed class DkgAttempt
        {
            public FrostDKGResult? Result;
            public readonly Dictionary<string, string> Failed = new(StringComparer.Ordinal);
            /// <summary>
            /// Of <see cref="Failed"/>: the validators that had no room for the ceremony (<see cref="HadNoRoom"/>). They failed nothing:
            /// they sit out and may come back (<see cref="DkgSitsOut.NoRoom"/>), and are not remembered as failing.
            /// </summary>
            public readonly HashSet<string> Busy = new(StringComparer.Ordinal);
            /// <summary>
            /// Of <see cref="Failed"/>: the validators whose fault is shown by what they themselves gave (a Round 1 commitment or
            /// Round 2 output that does not hold, a share shown bad or a good one reported bad, another key or package, a
            /// possession proof or attestation that does not verify, a registered key no share can be sealed to). Only these
            /// are remembered across ceremonies from the first time: a refusal, a timeout or a reset can be anyone's doing
            /// (<see cref="UnshownDkgFailures"/>).
            /// </summary>
            public readonly HashSet<string> Proven = new(StringComparer.Ordinal);
            /// <summary>Of <see cref="Busy"/>: the ones that took the start and hold the ceremony no more (<see cref="LostItsPlace"/>).</summary>
            public readonly HashSet<string> LostPlace = new(StringComparer.Ordinal);
            /// <summary>Of <see cref="Failed"/>: the ones that answered the start with a refusal. Dropped, but not counted (<see cref="UnshownDkgFailures"/>).</summary>
            public readonly HashSet<string> RefusedStart = new(StringComparer.Ordinal);
            /// <summary>
            /// Of <see cref="RefusedStart"/>: the ones that refused it for who takes part (<see cref="FrostDkgAttestation.RefusesWhoTakesPart"/>).
            /// They may take the next start: they are not dropped for it (<see cref="DkgSitsOut.AtAnotherTip"/>).
            /// </summary>
            public readonly HashSet<string> OthersCount = new(StringComparer.Ordinal);
            /// <summary>
            /// Of <see cref="Busy"/>: the ones where this leader's network has as many ceremonies under way as it may
            /// (FrostSessionStorage.ItsNetworkHasAsManyAsItMay).
            /// </summary>
            public readonly HashSet<string> AtItsMost = new(StringComparer.Ordinal);
            /// <summary>The ones that said in their answer to the start that they keep a place the fee was paid for (<see cref="KeptDkgPlace.Header"/>).</summary>
            public readonly HashSet<string> KeepPlaces = new(StringComparer.Ordinal);
            /// <summary>Of <see cref="KeepPlaces"/>: the ones that took the start, or one of their own beside it (<see cref="HoldPlaces"/>).</summary>
            public readonly HashSet<string> TookPlace = new(StringComparer.Ordinal);
            /// <summary>The ones that took a start beside it (<see cref="HoldPlaces"/>): each had room, also one of an earlier version, which keeps no place.</summary>
            public readonly HashSet<string> HadRoom = new(StringComparer.Ordinal);
            /// <summary>Of an attempt that gave the key: done once those whose place was held beside it are told so. <see cref="TookPlace"/> is whole then.</summary>
            public Task HeldPlacesLetGo = Task.CompletedTask;
            /// <summary>Of <see cref="Failed"/>: the ones with every place taken, each with the fee it says would win one (<see cref="FeeThatWinsIn"/>).</summary>
            public readonly Dictionary<string, decimal> FeeThatWins = new(StringComparer.Ordinal);
            public string? Error;
            /// <summary>Every participant took the start: one that has no room after that costs the attempt minutes, not seconds.</summary>
            public bool Began;
            /// <summary>It gave a key that the chain takes no more: a holder stopped counting while it ran, or the floor rose above its holders.</summary>
            public bool Outdated;
            /// <summary>Some participant took the start, or may have (<see cref="Unanswered"/>): it holds a place for it until it is given up or lapses.</summary>
            public bool SomeTookTheStart;
            /// <summary>The ones that were sent the start, or one beside it (<see cref="HoldPlaces"/>), and gave no answer: they may have taken it, and keep a place.</summary>
            public readonly HashSet<string> Unanswered = new(StringComparer.Ordinal);
            /// <summary>The hash of the start every participant opened its session with (reports are signed over it).</summary>
            public string? StartBodyHash;
        }

        /// <summary>
        /// Why a participant sits out a ceremony's attempts though it did nothing wrong in this ceremony, in the order such
        /// participants come back once the participation floor needs them: what brings them back costs more with each. Where the
        /// attempts are few (an owner's six signed ones), those that asked for the fee come before those that had no room: an
        /// attempt spent on asking the latter once more is one the ceremony may lack in the end. For the same reason no more of them
        /// come back there than the floor needs, those that sat out last first (of those that stayed full, the ones not asked for longest).
        /// Where the attempts are enough, those that stayed full come back a few at a time too, as each of them may cost an attempt again:
        /// the ones that had no room the fewest times when they were asked again for the fee that was paid, and of those the last to say so.
        /// While a place waited for at another is still not free, they come back together after two refused starts.
        /// </summary>
        private enum DkgSitsOut
        {
            /// <summary>Left out for the Round 2 upload budget (<see cref="UploadBudgetLeftOutFailure"/>): comes back sent the whole set.</summary>
            UploadBudget,
            /// <summary>
            /// It had no room for the ceremony (<see cref="DkgAttempt.Busy"/>): it is asked once more, and comes last if it has none then
            /// (<see cref="StayedFull"/>). Once the fee is paid, it is asked first for some attempts more.
            /// </summary>
            NoRoom,
            /// <summary>
            /// It refused a start for who takes part in it, though all of them count here: its tip is a block apart. It is asked again once this
            /// node's tip moves on, and comes last if it refuses again (<see cref="StayedFull"/>).
            /// </summary>
            AtAnotherTip,
            /// <summary>
            /// Its places are full and it asked for the priority fee (<see cref="PriorityFeeNeededFailure"/>), or it gave the ceremony's
            /// place away again (<see cref="DkgAttempt.LostPlace"/>), or once with no attempt left to ask it once more: the fee is paid first.
            /// Not one that had no room for another reason: its limits for one leader or network, or its checks, are not opened by a fee.
            /// </summary>
            AskedForFee,
            /// <summary>It failed a recent ceremony (<see cref="RecentDkgFailures"/>), and may fail this one.</summary>
            FailedLately,
            /// <summary>
            /// It had no room again when it came back, or refused again for who takes part, or counted for no key ceremony for a while itself. A place
            /// may come free there, or be held at it beside the attempts while a paid fee counts.
            /// It comes back where the ceremony would end without it, as often as there are attempts, and is counted among those the floor lost
            /// until then. Without a paid fee it is asked again after a pause, until those come to two minutes with no start that it took.
            /// Not one that took the start and had no room after that, twice; nor, before the fee is paid, one where the
            /// leader's network has as many ceremonies as it may, which is waited for (<see cref="WaitForAPlace"/>).
            /// </summary>
            StayedFull,
        }

        /// <summary>
        /// Test seam: runs one attempt (contract UID, session, participants, auth, and whether nobody is left out for the upload
        /// budget) in place of the validator network.
        /// </summary>
        internal static Func<string, string, List<VBTCValidator>, PreSignedLeaderAuth?, bool, Task<DkgAttempt>>? AttemptRunnerForTests;
        /// <summary>Test seam: told, before an attempt runs there, of the validators a place is taken at beside it (<see cref="HoldPlaces"/>).</summary>
        internal static Action<List<VBTCValidator>>? PlacesHeldForTests;
        /// <summary>Test seam: lets so many blocks pass, in place of the wait for them between two attempts.</summary>
        internal static Func<long, Task>? BlocksPassForTests;

        /// <summary>
        /// Attempts per ceremony whose participation floor can spare <paramref name="spare"/> of its participants: each failed attempt
        /// drops the participants that caused it, so the floor bounds the loop; this caps the time. It was 6: six validators refusing one
        /// after another, each only when the ones before it had been dropped, spent every attempt while 156 of 162 accepted, and no public
        /// vault could be created or re-keyed. Now the floor ends a ceremony first: stopping it takes more refusing validators than the
        /// floor leaves room for (the bound the trust model sets), however they take turns.
        /// <para>
        /// It was 64 for every size: a re-key's floor spares 70 of 350 and up to 168 of 512, so its attempts ran out first, and a creation's
        /// spares 51 of 512, which left 12 for all the validators that have no room for a moment. Four for each that the floor can spare:
        /// one that fails may say twice before that it has no room, and the fourth is for those it cannot spare, of which there are more to
        /// refuse a start the larger the ceremony is.
        /// </para>
        /// </summary>
        public static int MaxDkgAttempts(int spare) => Math.Max(LeastDkgAttempts, 4 * Math.Min(spare, MostToSpare) + 12);

        /// <summary>
        /// The attempts of a ceremony that no validator asks a fee of, once those of <see cref="MaxDkgAttempts"/> are used up: five for each that the floor
        /// can spare, and two for each beside the least a ceremony has. Those two are refused at their start and over in seconds. There a validator
        /// may say twice that it has no room, or as often that somebody else does not count, before it is lost to the floor, and then still fail.
        /// </summary>
        internal static int MostAttemptsWithoutAFee(int spare) => Math.Max(LeastDkgAttempts + 2 * Math.Min(spare, MostToSpare), 5 * Math.Min(spare, MostToSpare) + 12);

        /// <summary>The attempts a ceremony has at the least. A creation asks for the priority fee once so many would leave it none to spare, however many it has.</summary>
        private const int LeastDkgAttempts = 64;

        /// <summary>The most that any floor can spare: of as many participants as a ceremony takes, by a re-key's lowest floor.</summary>
        private static int MostToSpare => FrostDkgAttestation.MaxParticipants
            - FrostDkgAttestation.RequiredParticipants(FrostDkgAttestation.MaxParticipants, FrostDkgAttestation.RekeyParticipationShare);

        /// <summary>The most attempts a public vault's creation has (<see cref="MaxDkgAttempts"/>) where <paramref name="validators"/> may take part.</summary>
        public static int MaxCreationAttempts(int validators) => MaxDkgAttempts(validators - FrostDkgAttestation.RequiredParticipants(validators));

        /// <summary>
        /// Attempts of a web wallet's ceremony signed by its owner alone (below the signed-start height): this node holds no
        /// key that may give its failed attempts up on the participants, so each holds its place there for two minutes, and a
        /// leader has <see cref="Bitcoin.FROST.Models.FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER"/> places.
        /// </summary>
        public const int MaxPreSignedDkgAttempts = 6;

        /// <summary>
        /// Attempts of a web wallet's ceremony whose owner delegated it to a coordinator key on this node (from the signed-start
        /// height): that key gives each failed attempt up on the participants, as a leader's own key does, so the attempts are
        /// bounded by what the owner signs beforehand (three signatures each), not by the room. Six validators taking turns
        /// spent all six attempts there was. As many as a node's own ceremony has (<see cref="MaxCreationAttempts"/>): with fewer,
        /// fewer validators than the participation floor leaves room for, taking turns to fail one attempt each, spent every
        /// attempt before the floor ended the ceremony, and no public vault could be created from a web wallet. This is what it
        /// has with as many validators as a ceremony takes.
        /// </summary>
        public static int MaxDelegatedDkgAttempts => MaxCreationAttempts(FrostDkgAttestation.MaxParticipants);

        /// <summary>A signer's answer to Round 2: a few flat fields, the share among them.</summary>
        private static readonly VerifiedXCore.Utilities.JsonShape Round2ShareAnswerShape = new(MaxDepth: 2, MaxItems: 16, MaxContainers: 2, MaxStringBytes: 4096, ObjectRoot: true);
        /// <summary>A validator's /health answer: a few flat fields.</summary>
        private static readonly VerifiedXCore.Utilities.JsonShape HealthAnswerShape = new(MaxDepth: 2, MaxItems: 32, MaxContainers: 2, MaxStringBytes: 512, ObjectRoot: true);

        /// <summary>Whether a validator's /health answer says it takes a delegated start below the signed-start height.</summary>
        internal static bool TakesDelegatedStarts(string healthAnswer)
        {
            try
            {
                var field = VerifiedXCore.Utilities.BoundedJson.Parse(healthAnswer, HealthAnswerShape)[FrostDkgLeaderAuth.DelegatedStartsField];
                return field?.Type == JTokenType.Boolean && field.Value<bool>();
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Below the signed-start height a validator on an earlier build refuses a delegated start: a web wallet's ceremony is
        /// delegated to its coordinator key only when every participant says it takes one, else it runs signed by its owner
        /// alone, as before. From the height every participant takes one, and nothing is changed.
        /// </summary>
        internal static void DelegateOnlyWhereTaken(IEnumerable<PreSignedLeaderAuth> auths, IEnumerable<VBTCValidator> participants,
            IReadOnlyDictionary<string, bool> takesDelegatedStarts, bool startsSigned)
        {
            if (startsSigned || participants.All(v => takesDelegatedStarts.ContainsKey(v.ValidatorAddress))) return;
            foreach (var auth in auths)
            {
                auth.Coordinator = null;
                auth.DelegationSignature = null;
            }
        }

        /// <summary>
        /// The creations this node runs at once. A validator has no more than this many under way from one network, and all of this node's are
        /// from one: those begun beyond it were refused by every validator at once, and ended within seconds. They wait their turn here,
        /// in the order they came. The public validators and an S3C pool each count for themselves.
        /// </summary>
        private static readonly SemaphoreSlim PublicCreations = new(VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE);
        /// <summary>See <see cref="PublicCreations"/>.</summary>
        private static readonly SemaphoreSlim S3CCreations = new(VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE);

        /// <summary>How often a creation that waits its turn is looked at (whether it is still wanted, and has time left).</summary>
        internal static TimeSpan TurnLookedAtEvery = TimeSpan.FromSeconds(2);

        /// <summary>The owners with a creation here that holds a turn, or waits for one next: one each.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> OwnersCreating = new(StringComparer.Ordinal);

        /// <summary>
        /// The turn of <paramref name="owner"/>'s creation among those this node runs at once (<see cref="PublicCreations"/>), held until it is
        /// disposed of; null when it is no longer wanted, or did not come within <paramref name="atMost"/>. Taken before the creation's
        /// validators are chosen, which may be others by then, and told of its waiting every little while (<paramref name="stillWaiting"/>):
        /// that is no stalled ceremony.
        ///
        /// An owner has one turn at a time: a creation cancelled while an attempt runs ends with that attempt, and the owner's next one
        /// waits for it. An owner that no validator lets lead a ceremony, by what its account holds, takes none: its creation ends at its
        /// start, and holds no place that others wait for.
        /// </summary>
        internal static async Task<IDisposable?> TurnToCreate(string owner, bool isS3C, TimeSpan atMost, Func<bool> stillWanted, Action stillWaiting)
        {
            if (!MayLead(owner)) return new Turn(null, null);
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!OwnersCreating.TryAdd(owner, true))
            {
                if (!stillWanted() || waited.Elapsed >= atMost) return null;
                stillWaiting();
                await Task.Delay(TurnLookedAtEvery);
            }
            var creations = isS3C ? S3CCreations : PublicCreations;
            using var leaves = new CancellationTokenSource();
            var turn = creations.WaitAsync(leaves.Token);
            while (!turn.IsCompleted && stillWanted() && waited.Elapsed < atMost)
            {
                stillWaiting();
                await Task.WhenAny(turn, Task.Delay(TurnLookedAtEvery));
            }
            leaves.Cancel();                                                   // nothing to a turn that has come
            try { await turn; }
            catch (OperationCanceledException)
            {
                OwnersCreating.TryRemove(owner, out _);
                return null;
            }
            var mine = new Turn(creations, owner);
            if (stillWanted()) return mine;
            mine.Dispose();
            return null;
        }

        /// <summary>Whether validators let an owner lead a creation, by what its account holds. They judge it themselves: a read that fails here says nothing.</summary>
        private static bool MayLead(string owner)
        {
            try { return VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.LeaderBalanceRefusal(owner) == null; }
            catch (Exception) { return true; }
        }

        private sealed class Turn : IDisposable
        {
            private SemaphoreSlim? _creations;
            private readonly string? _owner;
            public Turn(SemaphoreSlim? creations, string? owner) => (_creations, _owner) = (creations, owner);
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _creations, null) is not { } creations) return;
                OwnersCreating.TryRemove(_owner!, out _);
                creations.Release();
            }
        }

        /// <summary>
        /// A place at the validators (the public ones, or an S3C pool's) that one of this node's creations holds: while its attempt runs, and
        /// for a while after a failed one that nobody here can give up, as its owner signed its start alone (<see cref="AbortDkgAttempt"/>).
        /// </summary>
        internal sealed class Place : IDisposable
        {
            public readonly string Owner;
            public readonly bool IsS3C;
            /// <summary>Until when it is held, by this node's own clock, in milliseconds.</summary>
            public long Until = long.MaxValue;
            public Place(string owner, bool isS3C) => (Owner, IsS3C) = (owner, isS3C);
            /// <summary>The attempt that runs in it failed, and its validators hold it still.</summary>
            public void IsLeft() { lock (Places) Until = Environment.TickCount64 + (long)PlaceLeftFor.TotalMilliseconds; }
            public void Dispose() { lock (Places) if (Until == long.MaxValue) Places.Remove(this); }
        }

        /// <summary>See <see cref="Place"/>. Under its own lock.</summary>
        private static readonly List<Place> Places = new();
        /// <summary>How long a place is held that a failed attempt left. Settable for tests only.</summary>
        internal static TimeSpan PlaceLeftFor = TimeSpan.FromSeconds(VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DKG_UNPROGRESSED_SECONDS);

        /// <summary>
        /// The place of a creation's attempt. A web wallet's waits for it (<paramref name="wait"/>, while it says there is time) as long as its
        /// owner, or this node's creations together, hold as many as validators take: they would refuse the start, and that costs one of the
        /// few its owner signed. Any other's is only counted: refused, it is asked again.
        /// </summary>
        internal static async Task<Place> PlaceFor(string owner, bool isS3C, Func<Task<bool>>? wait)
        {
            while (true)
            {
                lock (Places)
                {
                    Places.RemoveAll(p => p.Until <= Environment.TickCount64);
                    var held = Places.Where(p => p.IsS3C == isS3C).ToList();
                    if (wait == null || (held.Count < VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE
                        && held.Count(p => p.Owner == owner) < VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER))
                    {
                        var place = new Place(owner, isS3C);
                        Places.Add(place);
                        return place;
                    }
                }
                if (!await wait()) wait = null;
            }
        }

        /// <summary>
        /// The longest that a ceremony short only of validators where its network has as many under way as it may waits for places there, all
        /// its waits together: by then every ceremony that held one has ended or lapsed.
        /// </summary>
        internal const int WaitForPlacesSeconds = VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DKG_LEADER_CAP_WINDOW_SECONDS;
        /// <summary>The waits between a ceremony's attempts. Settable for tests only.</summary>
        internal static Func<TimeSpan, Task> WaitBetweenAttempts = Task.Delay;

        /// <summary>
        /// How long to wait before the next attempt for a place to come free, in seconds: the time that is <paramref name="left"/> shared out
        /// over the attempts there are for it. Forty seconds at the least, so that two creations of one leader that go on to the end leave no more
        /// refused starts than a validator remembers (FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader), and at the most as long as a
        /// ceremony that no longer goes on holds its place; and a quarter more or less, so that the ceremonies of two nodes in one network,
        /// each refused for the other's, do not ask again together. Null when no attempt or no time is left.
        /// </summary>
        internal static double? WaitForAPlace(int attemptsLeft, double left) =>
            attemptsLeft <= 0 || left <= 0 ? null
                : Math.Min(left, Math.Clamp(left / attemptsLeft, 40, VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DKG_UNPROGRESSED_SECONDS) * (0.75 + Random.Shared.NextDouble() / 2));

        /// <summary>
        /// What must be left of the time a web wallet's starts are good for, in seconds: when its creation's turn comes, and when its fee is
        /// paid, which takes some blocks to be mined.
        /// </summary>
        internal const int StartsLeftToRunSeconds = 300;

        /// <summary>
        /// What is left of the time a fee signed beforehand can be sent in, in seconds, when it is asked for whatever number of attempts there is.
        /// It is looked at between attempts, of some six minutes at their longest: a validator may ask for it in the first one that ends after that
        /// only, and one more is made without it before the fee is paid.
        /// </summary>
        internal const int FeeLeftToRunSeconds = 1_200;

        /// <summary>
        /// The least that the owner's signatures must still be good for, in seconds, to send a fee again whose block the chain dropped: for it to be
        /// mined and the start after it to be sent. Less than for the first payment (<see cref="StartsLeftToRunSeconds"/>): this fee is paid already,
        /// and is most often mined again in the next block. Settable for tests only.
        /// </summary>
        internal static int StartsLeftToSendAgainSeconds = 90;

        /// <summary>
        /// Until when validators take the starts that a web wallet's owner signed beforehand. They judge a start's age by the time its owner
        /// signed for; a delegated one's, from CeremonyLivenessHeight, by the time its coordinator sends it (<see cref="BroadcastDKGStart"/>), and
        /// that lasts longer than any ceremony here. Null then, and for a leader whose key is here.
        /// </summary>
        internal static long? StartsGoodUntil(IEnumerable<PreSignedLeaderAuth>? signed)
        {
            var timedHere = (Globals.LastBlock?.Height ?? 0) + 1 >= Globals.CeremonyLivenessHeight;
            var ends = signed?.Where(a => a.Coordinator == null || !timedHere).Select(a => a.StartTimestamp + VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DKG_START_MAX_AGE_SECONDS).ToList();
            return ends is { Count: > 0 } ? ends.Min() : null;
        }

        /// <summary>
        /// The attempts a web wallet's owner signs beforehand for a creation among <paramref name="validators"/>: more when this node holds a
        /// coordinator key to give the failed ones up.
        /// </summary>
        public static int PreSignedAttemptsFor(bool delegated, int validators = FrostDkgAttestation.MaxParticipants) => delegated ? MaxCreationAttempts(validators) : MaxPreSignedDkgAttempts;

        /// <summary>
        /// Participants that failed a key ceremony coordinated by this node, until when, and why. A later ceremony leaves
        /// them out from the start (while the participation floor still holds), instead of spending attempts finding them
        /// again: the mainnet validators that never finish failed every ceremony at its last step. Only a fault a
        /// participant's own output shows is remembered (<see cref="DkgAttempt.Proven"/>): a validator refusing for reasons
        /// it did not cause (its memory or room taken by others, another leader's ceremony, a tip a block apart) or one
        /// request lost to a reset was left out of this coordinator's ceremonies for six hours. One that wastes one ceremony
        /// after another without its output showing why is remembered too, from the second (<see cref="UnshownDkgFailures"/>).
        /// </summary>
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Until, string Reason)> RecentDkgFailures = new(StringComparer.Ordinal);
        public const long DkgFailureMemorySeconds = 6 * 3600;

        /// <summary>
        /// Participants that failed a ceremony coordinated by this node with nothing of theirs to show it (no commitment, no shares, no
        /// answer): in how many ceremonies, and when last. Once can be anyone's doing. Never remembered, one that withheld its
        /// commitment cost every ceremony an attempt, again and again. From the second, within a day of the one before, it is left
        /// out as one shown at fault is (<see cref="RecentDkgFailures"/>), for <see cref="LeftOutAfter"/>, and like it comes back
        /// before a ceremony falls short. A completed ceremony does not clear the count: one that fails every other time is known.
        /// <para>
        /// Not counted is what another can bring about at a validator of its choice, to have others' ceremonies go without it: an answer
        /// that it has no room, is busy, or holds the ceremony no more, however long it took (a leader's abort or fee, or a request
        /// that holds its session); and a refusal of the start (a key it was made to keep under the ceremony's UID, a tip a block apart).
        /// </para>
        /// </summary>
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Times, long Last)> UnshownDkgFailures = new(StringComparer.Ordinal);
        /// <summary>How long after its last failure such a participant's count is kept.</summary>
        public const long UnshownDkgFailureKeptSeconds = 24 * 3600;
        /// <summary>Failures nearer to the last one counted than this are the same one: a short outage met by several ceremonies at once is one failure.</summary>
        public const long UnshownDkgFailureApartSeconds = 600;

        /// <summary>How long a participant that failed <paramref name="times"/> ceremonies, unshown, is left out: an hour from the second, twice as long each time, <see cref="DkgFailureMemorySeconds"/> at most.</summary>
        internal static long LeftOutAfter(int times) => times < 2 ? 0 : Math.Min(DkgFailureMemorySeconds, 3600L << Math.Min(times - 2, 3));

        private static void NoteUnshownDkgFailure(string address, string reason)
        {
            var now = TimeUtil.GetTime();
            foreach (var known in UnshownDkgFailures)
                if (now - known.Value.Last > UnshownDkgFailureKeptSeconds) UnshownDkgFailures.TryRemove(known);
            var times = UnshownDkgFailures.AddOrUpdate(address, (1, now), (_, known) => now - known.Last < UnshownDkgFailureApartSeconds ? known : (known.Times + 1, now)).Times;
            if (LeftOutAfter(times) is var seconds and > 0)
                RecentDkgFailures.AddOrUpdate(address, (now + seconds, reason), (_, known) => known.Until > now + seconds ? known : (now + seconds, reason));
        }

        /// <summary>
        /// Coordinate a FROST key ceremony (DKG) for a vBTC V2 vault. Any node (validator or wallet) can coordinate; the
        /// coordinator only relays and never holds key material.
        ///
        /// A DKG needs every participant to finish, and consensus (NEW-26) needs an attestation from every participant, so
        /// one participant that fails - by accident or on purpose - used to fail the whole ceremony (mainnet: 3 of 162
        /// validators did not finish and no vault could be created). Now each attempt that fails names the participants
        /// that caused it (did not join, no or invalid Round 1 commitment, no shares, a bad or unopenable share reported by
        /// its recipients and resolved by FrostDkgBlame, did not finish, a different group key, no valid attestation); they
        /// are dropped and the ceremony runs again, up to <see cref="MaxDkgAttempts"/> times, while the remaining participants still meet
        /// <paramref name="participantShortfall"/> (the NEW-26 participation rule). One left out for want of room, or for what an
        /// earlier ceremony showed, is not dropped: it sits out and comes back before the rest fall short (<see cref="DkgSitsOut"/>).
        /// Nor is one dropped that counts for no key ceremony any more, or that refuses a start for naming one: who counts is read again before
        /// every start, and the ceremony goes on with the others.
        /// Where the rest fall short only of validators at which this leader's network has as many ceremonies under way as it may, a creation
        /// waits for some of those to end, and asks again (<see cref="WaitForAPlace"/>), for as long as its owner's signatures and the fee it
        /// paid count. A re-key does not: it is begun again by whoever leads it next.
        ///
        /// Every attempt is a separate ceremony with its own session and its own contract UID: validators that finished an
        /// earlier attempt stored a key package under its UID and refuse a second, different key for it. The first attempt
        /// uses <paramref name="ceremonyId"/>, so an untroubled ceremony's contract UID is its ceremony id;
        /// <see cref="FrostDkgRun.ContractUID"/> is the one to create the contract with.
        ///
        /// <paramref name="preSignedAuths"/> (web wallet flow) holds one pre-signed leader authorization per attempt; the
        /// number given bounds the attempts.
        ///
        /// <paramref name="payPriorityFee"/> pays the fee that full validators ask a creation for (<see cref="DkgPriorityFee"/>), once and
        /// only when the ceremony cannot do without them, or has no attempt to spare on more of them, or the fee was signed beforehand and is about
        /// to lapse (<paramref name="feeGoodFor"/>): a web wallet's owner signs it so; without it, a creation this wallet
        /// leads with its owner's key pays it from that owner's account. Once <paramref name="stillWanted"/> says the ceremony no longer
        /// is (cancelled), no fee is paid and no further attempt is made.
        ///
        /// <paramref name="priorityFee"/> is what its owner is to have paid in all when it chose more than the priority fee (DkgPriorityFee). Only
        /// then is a fee also paid for validators where the owner paid the priority fee and is outbid: left to itself the ceremony pays the
        /// priority fee and no more. Neither is paid while the floor needs validators that say it would not win a place there. A ceremony that
        /// falls short names the fee that would have been enough (<see cref="FrostDkgRun.PriorityFeeThatWins"/>).
        ///
        /// <paramref name="feeGoodFor"/>: for how many seconds yet a fee that its owner signed beforehand can be sent; null for one that is signed when it is paid.
        /// </summary>
        public static async Task<FrostDkgRun> CoordinateDKGCeremony(
            string ceremonyId,
            string ownerAddress,
            List<VBTCValidator> validators,
            int threshold,
            Action<int, int>? progressCallback = null,
            IReadOnlyList<PreSignedLeaderAuth>? preSignedAuths = null,
            Func<int, string?>? participantShortfall = null,
            string? rekeyOf = null,
            Func<string>? newContractUid = null,
            Func<Task<bool>>? payPriorityFee = null,
            Func<bool>? stillWanted = null,
            decimal? priorityFee = null,
            Func<long>? feeGoodFor = null)
        {
            var run = new FrostDkgRun();
            if (!FrostLibraryGate.Ready) { run.Error = FrostLibraryGate.Unavailable; return run; }
            var leaderAddress = ownerAddress;
            if (payPriorityFee == null && preSignedAuths is not { Count: > 0 } && rekeyOf == null)
            {
                var begunAt = Globals.LastBlock?.Height ?? 0;
                payPriorityFee = () => DkgPriorityFee.PayFromThisWalletAsync(ownerAddress, begunAt, priorityFee, stillWanted);
            }
            var fee = priorityFee ?? VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgPriorityFeePerPlace;
            var ownerChoseMore = fee > VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgPriorityFeePerPlace;
            var participants = validators.GroupBy(v => v.ValidatorAddress, StringComparer.Ordinal).Select(g => g.First()).ToList();
            var spare = SpareForTheFloor(participants.Count, participantShortfall);
            var attempts = preSignedAuths is { Count: > 0 }
                ? Math.Min(preSignedAuths.All(a => a.Coordinator != null) ? MaxDkgAttempts(spare) : MaxPreSignedDkgAttempts, preSignedAuths.Count)
                : MaxDkgAttempts(spare);
            var (all, everyone, mostAttempts) = (participants, participants, MaxDkgAttempts(spare));
            progressCallback?.Invoke(0, 5);

            // Participants that did nothing wrong in this ceremony sit out while the participation floor holds without them, and
            // come back before a shortfall is declared, the ones that cost least first (DkgSitsOut). Dropped as failing, as they
            // were, they used up what the floor can spare, and one ordinary failure more ended a ceremony they would have completed.
            var sittingOut = new Dictionary<string, (DkgSitsOut Why, string Reason, int Attempt)>(StringComparer.Ordinal);
            var hadNoRoom = new HashSet<string>(StringComparer.Ordinal);   // came back after having no room: comes last if it has none again
            var askedForFee = new HashSet<string>(StringComparer.Ordinal); // came back after asking for the fee: not dropped for want of room before it is paid
            var droppedForRoom = new HashSet<string>(StringComparer.Ordinal); // dropped for want of room, and nothing else
            var tookTheStart = new HashSet<string>(StringComparer.Ordinal); // had no room after it, since the fee was paid if it was
            var now = TimeUtil.GetTime();
            foreach (var v in participants)
                if (RecentDkgFailures.TryGetValue(v.ValidatorAddress, out var known) && known.Until > now)
                    sittingOut[v.ValidatorAddress] = (DkgSitsOut.FailedLately, $"failed a recent key ceremony ({known.Reason})", 0); // before the first attempt
            if (sittingOut.Count > 0)
                LogUtility.Log($"[FROST MPC] {sittingOut.Count} validator(s) failed a recent key ceremony and sit out while the participation floor holds without them: " +
                    string.Join(", ", sittingOut.Keys), "FrostMPCService.CoordinateDKGCeremony");
            var noted = new HashSet<string>(StringComparer.Ordinal);       // failed this ceremony unshown: counted once for it
            var feeThatWins = new Dictionary<string, decimal>(StringComparer.Ordinal); // where every place is taken: the fee each named last
            var namesItStill = new HashSet<string>(StringComparer.Ordinal);  // named it in its last answer
            var gavePlaceAway = new HashSet<string>(StringComparer.Ordinal); // gave the ceremony's place away, by its last answer
            var asksAgain = new HashSet<string>(StringComparer.Ordinal);     // asks for a fee once one was paid, and names no amount, as an earlier version does not
            var atItsMost = new Dictionary<string, int>(StringComparer.Ordinal); // lost to the floor as its network has as many there as it may, until that is waited for: in which attempt
            var saidAtItsMost = new HashSet<string>(StringComparer.Ordinal); // said so in its last answer
            var (waited, waitedLast) = (0.0, false);                         // for places there, in seconds; and before the attempt to come
            var waitedFor = new HashSet<string>(StringComparer.Ordinal);     // came back after such a wait: asked once more if busy for another reason
            var tookPartLast = new HashSet<string>(StringComparer.Ordinal);  // in the last attempt
            var atAnotherTip = new HashSet<string>(StringComparer.Ordinal);  // refused a start for who takes part, since everyone took one or somebody stopped counting
            var hadRoomLast = new HashSet<string>(StringComparer.Ordinal);   // had room for a start beside it
            var onceMore = false;                                            // an attempt was added, as the chain dropped the fee's block during the last one
            int? refusedSinceAWait = null;                                   // starts refused since the first wait for a place there; none once one began
            // What the owner paid that validators still count once a fee sent now is mined, and what they count with that fee.
            decimal PaidAlready() => VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.LeaderTicketAhead(ownerAddress, DkgPriorityFee.MinedWithinBlocks);
            // Less than a place's price may count still, of anything else the owner sent: it wins no place.
            bool WinsAPlace(decimal paid) => paid >= VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgPriorityFeePerPlace;
            decimal PaidWithTheFee() => ownerChoseMore ? Math.Max(PaidAlready(), fee) : PaidAlready() + fee;
            var sendWholeSet = false;
            var feeAsked = payPriorityFee == null;                         // the fee is asked of the owner once, whether it could be paid or not
            var feePaid = false;
            var paidBefore = 0;                                            // the attempt it was paid before
            var paidTheRest = false;                                       // what was paid for it is less than a place's price by itself
            var paidWith = new List<(VerifiedXCore.Models.Transaction Tx, long Height)>(); // the owner's fees in blocks then
            var refusedLast = new HashSet<string>(StringComparer.Ordinal); // had no room for a start in the last attempt
            var waitedOn = new Dictionary<string, double>(StringComparer.Ordinal); // with no fee paid: how long each of those was waited for before it was asked again, in seconds, since it last took a start
            var keepPlaces = new HashSet<string>(StringComparer.Ordinal);  // said that a place the fee was paid for stays the ceremony's when it counts no more
            // The last start of a failed attempt that each of those took, and any sent there since that it gave no answer to, in their order.
            var tookPlace = new Dictionary<string, List<(string SessionId, PreSignedLeaderAuth? Auth)>>(StringComparer.Ordinal);
            var (feeWanted, feeNotPaid) = (false, false);                  // validators it wins a place at were met; it was asked, and could not be paid
            var stayedFull = new Dictionary<string, int>(StringComparer.Ordinal); // how often each had no room once the fee was paid and it was asked again
            string? ShortfallOf(int count) => count < FrostDkgAttestation.MinParticipants
                ? $"Only {count} validator(s) remain; a key ceremony needs at least {FrostDkgAttestation.MinParticipants}."
                : participantShortfall?.Invoke(count);
            // An attempt that drops nobody brings the floor no nearer: beside the one to finish with, an attempt is kept for each
            // validator the floor can still lose, as they may fail in turn, and two for the fee: the attempt it is asked in, and one
            // for those that do not see it mined yet. Where the attempts are too few for that from the start (an owner's few signed
            // ones), they are used as they come.
            var fewAttempts = attempts - 1 - spare < 4;
            var order = fewAttempts ? new[] { DkgSitsOut.UploadBudget, DkgSitsOut.AtAnotherTip, DkgSitsOut.AskedForFee, DkgSitsOut.NoRoom, DkgSitsOut.FailedLately, DkgSitsOut.StayedFull } : Enum.GetValues<DkgSitsOut>();
            // When one that sits out comes back, the lowest first (DkgSitsOut).
            (int Turn, int Times, int Since) ComesBack(string address, DkgSitsOut why, int since)
            {
                var full = why == DkgSitsOut.StayedFull;
                if (fewAttempts) return (Array.IndexOf(order, why), 0, full ? since : -since);
                // All together once two starts were refused since a wait for a place that is still not free: asked one by one between such waits, they used
                // up the attempts before it was. Not sooner, nor after that: with them come those that fail next, and each of them costs an attempt.
                return full && (atItsMost.Count == 0 || (refusedSinceAWait ?? 0) < 2) ? (Array.IndexOf(order, why), stayedFull.GetValueOrDefault(address), -since) : (Array.IndexOf(order, why), 0, 0);
            }
            // Once the fee is paid, a wait for places ends two blocks before validators stop counting it, with the starts that are left still to be sent:
            // made after that, they are refused one after another by every validator without a free place.
            bool WinsAPlaceStill() => WinsAPlace(VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.LeaderTicketAhead(ownerAddress, 2));
            // A priority fee that the owner paid before is taken off this one, and the rest may be less than a place's price. Waits go on while that counts, when
            // the earlier one does no more: where its network has as many as it may a place comes free without a fee, and the others keep theirs for it.
            bool FeeCountsOn() => WinsAPlaceStill() || (paidTheRest && VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.PriorityFeesAhead(ownerAddress, 2)[0] > 0M);
            // Not past the time its owner's signatures are good for either: no validator takes a start then.
            var startsGoodUntil = StartsGoodUntil(preSignedAuths);
            bool StartsNearlyOver(int seconds = StartsLeftToRunSeconds) => startsGoodUntil - TimeUtil.GetTime() < seconds;
            var readAt = Globals.LastBlock?.Height;                            // the tip who counts was read at before the last start
            bool AskedForLongEnough(string address) => !feePaid && (waitedOn.GetValueOrDefault(address) >= VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DKG_UNPROGRESSED_SECONDS || startsGoodUntil - 30 <= TimeUtil.GetTime());
            double LeftToWait() => feePaid && !FeeCountsOn() ? 0 : Math.Min(WaitForPlacesSeconds - waited, (startsGoodUntil - 30 - TimeUtil.GetTime()) ?? double.MaxValue);
            async Task Wait(double seconds, bool forItsNetwork = true)
            {
                if (forItsNetwork) waited += seconds;
                progressCallback?.Invoke(0, 5);
                var (tip, wonAPlace) = (Globals.LastBlock?.Height, feePaid && WinsAPlaceStill());
                for (var left = seconds; left > 0 && stillWanted?.Invoke() != false; left -= 1)
                {
                    await WaitBetweenAttempts(TimeSpan.FromSeconds(Math.Min(1, left)));
                    if (!feePaid || Globals.LastBlock?.Height == tip) continue;
                    tip = Globals.LastBlock?.Height;                           // read once a block: it goes through those that the fee counts in
                    if (wonAPlace ? !WinsAPlaceStill() : !FeeCountsOn()) return;
                }
            }
            // Few starts signed beforehand: none is spent on asking a validator again at once that said its network has too many, if it can be waited for.
            var fewSigned = attempts <= MaxPreSignedDkgAttempts;
            bool CountsAsLost(string address) => sittingOut.TryGetValue(address, out var sits) && sits.Why == DkgSitsOut.StayedFull;
            int Dropped() => everyone.Count(v => run.Excluded.ContainsKey(v.ValidatorAddress));
            bool NoneToSpareOf(int count) => !fewAttempts && count - run.Attempts - 1 - Math.Max(0, spare - Dropped() - sittingOut.Keys.Count(CountsAsLost)) <= (feeAsked ? 0 : 2);
            bool NoneToSpare() => NoneToSpareOf(attempts);
            // The fee is asked for as soon as in a ceremony of 64 attempts, by those it wins a place at: all that a large one has may take hours, and one
            // that its owner signed beforehand is good for an hour. Nor is that one left to lapse while attempts remain, each of which may take
            // minutes: it is due as its time runs out, once an attempt without those that ask for it has failed too.
            // Only that: whoever else has no room may come back while there are attempts.
            bool FeeLapsesSoon() => !feeAsked && feeGoodFor?.Invoke() is > 0 and < FeeLeftToRunSeconds;
            bool FeeIsDue() => NoneToSpareOf(feeAsked ? attempts : Math.Min(attempts, LeastDkgAttempts))
                || (FeeLapsesSoon() && sittingOut.Values.Any(sits => sits.Why == DkgSitsOut.AskedForFee && sits.Attempt < run.Attempts));
            // Missing in the end, or as often as it is asked, because its network has as many there as it may: no fee wins a place then.
            bool FullForItsNetwork(string address) => saidAtItsMost.Contains(address) && (run.Excluded.ContainsKey(address) || CountsAsLost(address));
            // The least fee with which those that refused for want of a place, and were won with it, would have met the floor. Those that name
            // none are missing, unless they are to count as won.
            decimal? FeeThatCompletes(decimal paidAlready, bool withThoseThatAsk = false, bool withPlacesGivenAway = false)
            {
                var outbid = feeThatWins.Where(v => v.Value > paidAlready && !FullForItsNetwork(v.Key)).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
                var count = everyone.Count(v => !outbid.ContainsKey(v.ValidatorAddress) && !FullForItsNetwork(v.ValidatorAddress) && (gavePlaceAway.Contains(v.ValidatorAddress) ? withPlacesGivenAway
                    : asksAgain.Contains(v.ValidatorAddress) ? withThoseThatAsk
                    : (!run.Excluded.ContainsKey(v.ValidatorAddress) && !CountsAsLost(v.ValidatorAddress)) || feeThatWins.ContainsKey(v.ValidatorAddress)));
                if (ShortfallOf(count) == null) return 0M;
                foreach (var wins in outbid.Values.OrderBy(wins => wins))
                    if (ShortfallOf(++count) == null) return wins;
                return null;
            }
            // An attempt that is refused for want of a place is over in seconds: made one after another, the attempts were used up in half the
            // time the fee counts, and a place that came free after that was missed. They are spread over the blocks it counts in: one a block
            // while there are enough, the last few further and further apart, and the last one a block before the fee counts no more. A part of it
            // that was paid later, enough for a place, still wins one then.
            async Task WaitToAskAgain()
            {
                long CountsFor(decimal paid, bool onlyPriorityFees = false) => VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.BlocksAFeeStillCounts(ownerAddress, paid, onlyPriorityFees) - 1;
                var (counts, left) = (CountsFor(fee), attempts - run.Attempts);
                if (counts <= 0) counts = CountsFor(VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgPriorityFeePerPlace);
                // Nor asked in one go where what was paid for it is less than that by itself: places come free while it counts, as for the waits (FeeCountsOn).
                if (counts <= 0 && paidTheRest) counts = CountsFor(0.00000001M, onlyPriorityFees: true);
                // Nor past the time its owner's signatures are good for, as LeftToWait.
                var usable = Math.Min(counts, (startsGoodUntil - 30 - TimeUtil.GetTime()) * 1000 / Globals.BlockTime ?? counts);
                if (usable <= 0) return;
                var blocks = Math.Max(1, usable >> Math.Min(left - 1, 62));        // a shift by 64 is none
                LogUtility.Log($"[FROST MPC] No room yet at {refusedLast.Count} validator(s): the next attempt, of {left} left, is made in {blocks} block(s). The priority fee counts for {counts + 1} more.",
                    "FrostMPCService.CoordinateDKGCeremony");
                if (BlocksPassForTests != null) { await BlocksPassForTests(blocks); return; }
                // Twice their time at the most: a stalled chain is not waited on, and a place can come free all the same.
                var (until, deadline) = ((Globals.LastBlock?.Height ?? 0) + blocks, DateTime.UtcNow.AddMilliseconds(2L * blocks * Globals.BlockTime));
                while ((Globals.LastBlock?.Height ?? 0) < until && DateTime.UtcNow < deadline && !(startsGoodUntil - 30 <= TimeUtil.GetTime()) && stillWanted?.Invoke() != false && DkgPriorityFee.Dropped(paidWith).Count == 0)
                {
                    progressCallback?.Invoke(0, 5);                        // the time limits around the ceremony count from it
                    await Task.Delay(DkgPriorityFee.PollMilliseconds);
                }
            }
            // Who counts for a key ceremony changes while one runs: a validator asks to leave, falls silent, is slashed, or holds too little. Every
            // other one refuses a start that names it, and the chain a key it holds a share of. So the list is read again before each start, and one
            // that counts no more takes no part from then on; it failed nothing. One that counts again comes last. Whether somebody stopped counting
            // since the last time.
            bool SomebodyCountsNoMore()
            {
                if (CountingAtTip(all) is not { } counting) return false;
                var there = everyone.Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                var gone = there.Where(address => !counting.Contains(address)).ToList();
                foreach (var address in gone)
                {
                    foreach (var known in new[] { namesItStill, gavePlaceAway, asksAgain, saidAtItsMost, refusedLast, droppedForRoom }) known.Remove(address);
                    sittingOut.Remove(address);
                    atItsMost.Remove(address);
                    feeThatWins.Remove(address);
                    LogUtility.Log($"[FROST MPC] {address} counts for no key ceremony any more and takes no further part in {ceremonyId}.", "FrostMPCService.CoordinateDKGCeremony");
                }
                var back = counting.Where(address => !there.Contains(address)).ToList();
                foreach (var address in back)
                    if (!run.Excluded.ContainsKey(address)) sittingOut[address] = (DkgSitsOut.StayedFull, "counted for no key ceremony for a while", 0);
                if (gone.Count + back.Count == 0) return false;
                if (gone.Count > 0) atAnotherTip.Clear();                      // those that refused for it had the block sooner
                there.ExceptWith(gone);
                there.UnionWith(back);
                everyone = all.Where(v => there.Contains(v.ValidatorAddress)).ToList();
                participants = everyone.Where(v => !run.Excluded.ContainsKey(v.ValidatorAddress)).ToList();
                spare = SpareForTheFloor(everyone.Count, participantShortfall);
                return gone.Count > 0;
            }
            // A fee takes ten blocks to be mined at the most, or ten minutes while none comes. Those are progress too: the time limits around the ceremony count from it.
            async Task<bool> WhileItWaits(Task<bool> mined)
            {
                do progressCallback?.Invoke(0, 5);
                while (await Task.WhenAny(mined, Task.Delay(DkgPriorityFee.PollMilliseconds)) != mined);
                return await mined;
            }
            // Until this node's tip is another than the one it last read that list at, for a block's time at the most.
            async Task WaitForTheNextBlock(long? tip)
            {
                progressCallback?.Invoke(0, 5);
                for (var left = Globals.BlockTime / 1000; left > 0 && Globals.LastBlock?.Height == tip && stillWanted?.Invoke() != false; left--)
                    await WaitBetweenAttempts(TimeSpan.FromSeconds(1));
            }
            FrostDkgRun Ended()
            {
                foreach (var v in all.Where(v => !everyone.Contains(v))) run.Excluded.TryAdd(v.ValidatorAddress, "counts for no key ceremony any more");
                foreach (var (address, sits) in sittingOut)
                    if (sits.Why != DkgSitsOut.UploadBudget) run.Excluded.TryAdd(address, sits.Reason);
                return run;
            }

            void MayHaveTaken(string address, string sessionId, PreSignedLeaderAuth? auth)
            {
                if (!tookPlace.TryGetValue(address, out var starts)) tookPlace[address] = starts = new();
                starts.Add((sessionId, auth));
            }
            // No start of this ceremony follows the last one that each of these took: the place it keeps for one is free. Where starts were left unanswered since,
            // only the validator knows which of them has it: it is told of the next one only once it says that it freed none, for whatever reason. A second place that
            // it frees would be another creation's of the leader; one alone never is, as the leader's places serve any of its starts, one for one. Once they lapse
            // nothing is left to free.
            void TellPlacesAreFree(IEnumerable<string> addresses)
            {
                async Task Tell(VBTCValidator validator, List<(string SessionId, PreSignedLeaderAuth? Auth)> starts)
                {
                    var since = System.Diagnostics.Stopwatch.StartNew();
                    foreach (var (sessionId, auth) in starts)
                        if (await AbortDkgAttempt(sessionId, leaderAddress, new[] { validator }, auth, finished: true, rekeyOf) != false
                            || since.Elapsed.TotalSeconds > VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DKG_PLACE_KEPT_SECONDS) return;
                }
                foreach (var validator in addresses.Select(address => validators.FirstOrDefault(v => v.ValidatorAddress == address)))
                    if (validator != null) _ = Tell(validator, tookPlace[validator.ValidatorAddress]);
            }

            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                SomebodyCountsNoMore();
                participants = everyone.Where(v => !run.Excluded.ContainsKey(v.ValidatorAddress)).ToList();
                var back = new List<KeyValuePair<string, (DkgSitsOut Why, string Reason, int Attempt)>>();
                var shortfall = ShortfallOf(participants.Count - sittingOut.Count);
                foreach (var next in sittingOut.Where(sits => !atItsMost.ContainsKey(sits.Key) && !(CountsAsLost(sits.Key) && AskedForLongEnough(sits.Key))).GroupBy(sits => ComesBack(sits.Key, sits.Value.Why, sits.Value.Attempt)).OrderBy(group => group.Key).ToList())
                {
                    if (shortfall == null) break;
                    back.AddRange(next);
                    shortfall = ShortfallOf(participants.Count - sittingOut.Count + back.Count);
                }
                // One that stayed full is asked in turns with those at their most, where these would do too: asked alone for as long as it stays full,
                // it used up the attempts before a place came free at the others. One that came back with the fee sat that attempt out, and is asked
                // at once: it may have room. Where few starts are signed, only if it had room beside the attempt: it was asked for a place then.
                if (shortfall == null && atItsMost.Count > 0 && back.Any(sits => sits.Value.Why == DkgSitsOut.StayedFull && sits.Value.Attempt == run.Attempts
                        && (tookPartLast.Contains(sits.Key) || (fewSigned && !hadRoomLast.Contains(sits.Key))))
                    && ShortfallOf(participants.Count - sittingOut.Count + back.Count(sits => sits.Value.Why != DkgSitsOut.StayedFull) + atItsMost.Count) == null)
                {
                    back.RemoveAll(sits => sits.Value.Why == DkgSitsOut.StayedFull);
                    shortfall = ShortfallOf(participants.Count - sittingOut.Count + back.Count);
                }
                // Those chosen first may not be needed beside those chosen last, and each may cost one of the few attempts there are.
                if (fewAttempts && shortfall == null)
                    foreach (var sooner in back.GroupBy(sits => (sits.Value.Why, sits.Value.Attempt)).ToList())
                        if (ShortfallOf(participants.Count - sittingOut.Count + back.Count - sooner.Count()) == null)
                            back = back.Except(sooner).ToList();
                if (shortfall != null)
                {
                    run.Error = run.Excluded.Count == 0 ? shortfall
                        : $"{shortfall} {run.Excluded.Count} validator(s) were dropped after failing the ceremony.";
                    if (atItsMost.Count == 0 || ShortfallOf(participants.Count - sittingOut.Count + back.Count + atItsMost.Count) != null) break;
                    // Only for want of those where its network has as many ceremonies as it may: a place comes free there as one of them ends,
                    // and no fee wins one. They come back after a while, as ones that had no room: asked with those that want the fee, before
                    // it is paid. The waits are spaced so as to leave an attempt for each validator the floor can lose, and two for the fee; but
                    // these too are used before the ceremony ends for want of a place. The last of all waits to the end of the time, but not once
                    // a fee is paid, which counts for some blocks only.
                    var left = attempts - run.Attempts;
                    var keptBack = fewAttempts ? 0 : Math.Max(0, spare - (Dropped() + sittingOut.Keys.Count(CountsAsLost) - atItsMost.Count)) + (feeAsked ? 0 : 2);
                    var seconds = left == 1 && !feePaid ? LeftToWait() : WaitForAPlace(left <= 0 ? 0 : Math.Max(1, left - keptBack), LeftToWait()) ?? 0;
                    if (seconds <= 0)
                    {
                        // No time left: those that stay with the ceremony, as its fee is paid, come back like any that stayed full.
                        var stay = atItsMost.Keys.Where(sittingOut.ContainsKey).ToList();
                        if (stay.Count == 0) break;
                        stay.ForEach(address => atItsMost.Remove(address));
                        attempt--;                                             // none was run
                        continue;
                    }
                    LogUtility.Log($"[FROST MPC] {atItsMost.Count} validator(s) have as many ceremonies from this leader's network as they take. Asking them again in {seconds:0} s.",
                        "FrostMPCService.CoordinateDKGCeremony");
                    await Wait(seconds);
                    waitedLast = true;
                    refusedSinceAWait ??= 0;
                    waitedFor.UnionWith(atItsMost.Keys);
                    foreach (var (address, refusedIn) in atItsMost)
                        sittingOut[address] = (DkgSitsOut.NoRoom, run.Excluded.Remove(address, out var why) ? why : sittingOut[address].Reason, refusedIn);
                    atItsMost.Clear();
                    participants = everyone.Where(v => !run.Excluded.ContainsKey(v.ValidatorAddress)).ToList();
                    attempt--;                                                 // none was run
                    continue;
                }
                // Its start is sent now, but for the wait for a place of this node's: that comes before a fee is paid, and after those above, so
                // that none is waited for without a start to follow. Validators don't count a re-key by its network, and refuse a leader that
                // holds too little: neither takes a creation's place. Once its fee is paid they keep the creation's places for it: it waits for none here.
                var waitedHere = false;
                using var place = rekeyOf != null || !MayLead(ownerAddress) ? null
                    : await PlaceFor(ownerAddress, everyone.Count > 0 && everyone.All(v => v.IsS3C), preSignedAuths is not { Count: > 0 } || feePaid ? null : async () =>
                    {
                        var left = LeftToWait();
                        if (left > 0) await Wait(Math.Min(5, left));
                        waitedHere |= left > 0;
                        return left > 0 && stillWanted?.Invoke() != false;
                    });
                // Cancelled: it runs no more. Run on, it held at each validator the place the owner's next ceremony, and its fee, are for.
                if (stillWanted?.Invoke() == false) break;
                // The floor goes by the tip, which moved on as it waited: those that take part are chosen again. There may be too few for it now, or
                // enough without those that ask for the fee.
                if (waitedHere || ShortfallOf(participants.Count - sittingOut.Count + back.Count) != null)
                {
                    attempt--;                                                 // none was run
                    continue;
                }
                // No attempt left to spare on more of them taking turns: from here on nobody is left out for the budget, one that has no
                // room comes last, and those that asked for the fee come back though the floor holds without them.
                sendWholeSet |= NoneToSpare();
                if (FeeIsDue())
                    back = back.Union(sittingOut.Where(sits => sits.Value.Why == DkgSitsOut.AskedForFee || (sendWholeSet && sits.Value.Why == DkgSitsOut.UploadBudget))).ToList();
                // The one added for a dropped fee looks for it first, also where the ceremony goes on without those that refused and nobody comes back.
                if (back.Count > 0 || onceMore)
                {
                    var asking = back.Count(sits => sits.Value.Why == DkgSitsOut.AskedForFee);
                    var paid = false;
                    // Where some that had no room are needed too, the fee waits for them: refused by those again, it would be paid for
                    // nothing. Not where no attempt can be spared to ask them first: after a wait for places, there is one.
                    var othersFirst = back.Any(sits => sits.Value.Why is DkgSitsOut.NoRoom or DkgSitsOut.AtAnotherTip) && (waitedLast || (attempt + 1 < attempts && !FeeIsDue()));
                    // Nor is it paid where it cannot complete the ceremony: more is asked by some of those needed, or they had no room again
                    // and are asked first. By their last answers: one that had a place since then, and gave it away, may keep it for the fee.
                    var withTheFee = asking > 0 && !feeAsked ? PaidWithTheFee() : 0M;
                    if (asking > 0 && !feeAsked && !othersFirst && ShortfallOf(participants.Count(v => !CountsAsLost(v.ValidatorAddress) && (!namesItStill.Contains(v.ValidatorAddress) || feeThatWins[v.ValidatorAddress] <= withTheFee))) == null)
                    {
                        // Validators whose places were full and that asked for the priority fee: it is sent once, only here, where the
                        // ceremony cannot do without them (a validator's word that its places are full is not checked), or not for much
                        // longer (FeeIsDue), and has an attempt left to run with them. Not paid, they are asked once more all the same: a place may be free by now.
                        feeAsked = true;
                        // Nor where its owner's signatures may lapse before it is mined: no validator would take the start it was paid for.
                        var before = Globals.LastBlock?.Height ?? 0;
                        paid = !StartsNearlyOver() && await WhileItWaits(payPriorityFee!());
                        var sent = VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.FeesPaid(ownerAddress, before + 1, Globals.LastBlock?.Height ?? 0, onlyPriorityFees: true);
                        paidTheRest = paid && !WinsAPlace(sent) && (sent > 0M || ownerChoseMore);
                        feeNotPaid = !paid;
                        LogUtility.Log($"[FROST MPC] {asking} validator(s) asked for the priority fee; " +
                            (paid ? "sent and mined, running again with them." : "it could not be paid."), "FrostMPCService.CoordinateDKGCeremony");
                    }
                    else if (feePaid && refusedLast.Count > 0)
                    {
                        // After a wait for places (above) too: that is not spread over the fee's blocks. Others than those that just refused are asked at once,
                        // but where few starts are signed: they were used up in seconds, by validators that refused in turn, as the fee counted on.
                        if (fewSigned || back.Any(sits => refusedLast.Contains(sits.Key))) await WaitToAskAgain();
                        refusedLast.Clear();
                        // Refused all the same: the chain may have dropped the block with the fee since. It counts nowhere until it is mined again,
                        // whoever is asked next.
                        if (DkgPriorityFee.Dropped(paidWith) is { Count: > 0 } dropped)
                        {
                            // Not sent again for starts that are nearly over, as it is not paid for them: only looked for in the blocks.
                            paid = await WhileItWaits(DkgPriorityFee.MinedAgainAsync(dropped, () => !StartsNearlyOver(StartsLeftToSendAgainSeconds) && stillWanted?.Invoke() != false));
                            (feePaid, feeNotPaid) = (paid, !paid);
                            LogUtility.Log($"[FROST MPC] The priority fee was in a block the chain dropped; " +
                                (paid ? "it is mined again, running again with it." : "it was not mined again in time."), "FrostMPCService.CoordinateDKGCeremony");
                        }
                    }
                    else if (back.Where(sits => sits.Value.Why == DkgSitsOut.StayedFull && refusedLast.Contains(sits.Key)).Select(sits => sits.Key).ToList() is { Count: > 0 } again)
                    {
                        // Only those that just refused are left to ask, and no fee spreads the attempts: a moment later, then after longer and longer, and
                        // in all as long as a ceremony that goes no further holds a place there. A start is refused in seconds: asked at once each
                        // time, one that stays full used up every attempt before the owner was told of it. Each by itself: seven that had no room
                        // for a moment one after another used up the time of all.
                        var pause = Math.Clamp(again.Max(address => waitedOn.GetValueOrDefault(address)), 5, 40);
                        foreach (var address in again) waitedOn[address] = waitedOn.GetValueOrDefault(address) + pause;
                        pause = Math.Min(startsGoodUntil - 30 - TimeUtil.GetTime() ?? double.MaxValue, pause);
                        if (pause > 0) await Wait(pause, forItsNetwork: false);
                    }
                    if (back.Any(sits => sits.Value.Why == DkgSitsOut.AtAnotherTip && sits.Value.Attempt == run.Attempts)) await WaitForTheNextBlock(readAt);
                    if (stillWanted?.Invoke() == false) break;
                    foreach (var (address, sits) in back)
                    {
                        sittingOut.Remove(address);
                        if (sits.Why == DkgSitsOut.UploadBudget) sendWholeSet = true;
                        else if (sits.Attempt > 0 && sits.Why != DkgSitsOut.AtAnotherTip) hadNoRoom.Add(address);
                        if (sits.Why == DkgSitsOut.AskedForFee) askedForFee.Add(address);
                    }
                    // Any of them may be a block behind the fee: one that has no room in the attempt after it sits out once more, whatever came before.
                    if (paid) { hadNoRoom.Clear(); tookTheStart.Clear(); stayedFull.Clear(); }
                    if (paid) (feePaid, paidBefore, paidWith) = (true, attempt, DkgPriorityFee.InBlocks(ownerAddress));
                    // One dropped for want of room by then did nothing wrong, and used up what the floor can spare: it sits out from now on, level
                    // with those that stayed full before.
                    if (paid)
                    {
                        foreach (var address in sittingOut.Keys.Where(CountsAsLost).ToList()) sittingOut[address] = (DkgSitsOut.StayedFull, sittingOut[address].Reason, attempt);
                        foreach (var address in droppedForRoom)
                            if (run.Excluded.Remove(address, out var noRoom)) sittingOut[address] = (DkgSitsOut.StayedFull, noRoom, attempt);
                        participants = everyone.Where(v => !run.Excluded.ContainsKey(v.ValidatorAddress)).ToList();
                    }
                    if (back.Count > 0) LogUtility.Log($"[FROST MPC] Bringing back {back.Count} validator(s) that sat out: " + string.Join(", ", back.Select(sits => $"{sits.Key} ({sits.Value.Why})")),
                        "FrostMPCService.CoordinateDKGCeremony");
                }
                readAt = Globals.LastBlock?.Height;
                SomebodyCountsNoMore();
                var running = participants.Where(v => !sittingOut.ContainsKey(v.ValidatorAddress)).ToList();
                // The tip moved on while the fee was mined, too, or a place waited for: with too few for the floor now, more come back before a start is
                // sent. A key of too few is refused (FrostDkgAttestation.CeremonyResultError), with the fee spent.
                if (ShortfallOf(running.Count) != null)
                {
                    attempt--;                                                 // none was run
                    continue;
                }
                // A validator that takes a start while the fee counts keeps the place for the starts after it (KeptDkgPlace); one that sits
                // out until the floor needs it would come when the fee counts no more, and be refused for want of it. So with a re-key's turn.
                var holdPlaceAt = feePaid || (rekeyOf != null && participants.All(v => !v.IsS3C)) ? participants.Where(v => sittingOut.ContainsKey(v.ValidatorAddress)).ToList() : new List<VBTCValidator>();

                var (attemptsToSpare, feeIsDue) = (!NoneToSpare(), FeeIsDue());
                (run.Attempts, waitedLast) = (attempt, false);
                tookPartLast = running.Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                // Each attempt's start is progress too: one that fails at its start reaches no round, and the time limits
                // around the ceremony count from its last progress.
                if (attempt > 1) progressCallback?.Invoke(0, 5);
                var auth = preSignedAuths is { Count: > 0 } ? preSignedAuths[attempt - 1] : null;
                // A rerun runs under a fresh UID: the one a web wallet's owner delegated for it (TM-K1), else a new one.
                // A creation's rerun UID is made from its owner (FrostDkgAttestation.UidBoundTo); a re-key's names the vault it re-keys.
                var contractUid = attempt == 1 ? ceremonyId
                    : (auth?.ContractUid ?? newContractUid?.Invoke() ?? (rekeyOf == null ? FrostDkgAttestation.NewContractUid(ownerAddress) : FrostDkgAttestation.NewContractUid()));
                var sessionId = !string.IsNullOrEmpty(auth?.SessionId) ? auth!.SessionId : FrostDkgLeaderAuth.NewSessionId(leaderAddress);
                LogUtility.Log($"[FROST MPC] DKG attempt {attempt}/{attempts}. Ceremony: {ceremonyId}, Contract: {contractUid}, Session: {sessionId}, " +
                    $"Validators: {running.Count}, Threshold: {threshold}%, PreSigned: {auth != null}", "FrostMPCService.CoordinateDKGCeremony");

                if (AttemptRunnerForTests != null) PlacesHeldForTests?.Invoke(holdPlaceAt);
                var outcome = AttemptRunnerForTests != null
                    ? await AttemptRunnerForTests(contractUid, sessionId, running, auth, sendWholeSet)
                    : await RunDkgAttempt(contractUid, sessionId, leaderAddress, running, threshold, progressCallback, auth, rekeyOf, participantShortfall, sendWholeSet, holdPlaceAt);
                keepPlaces.UnionWith(outcome.KeepPlaces);
                hadRoomLast = outcome.HadRoom;
                if (outcome.Result != null)
                {
                    // One that was dropped, or sat the last attempt out, keeps the place of the last start it took: that is free now too. Each is
                    // told for one start alone, the last: the place of one before that may be another creation's of this leader by now.
                    // Nobody is told before the creation has its key.
                    async Task TellOfEarlierStarts()
                    {
                        await outcome.HeldPlacesLetGo;
                        foreach (var address in outcome.Unanswered) MayHaveTaken(address, sessionId, auth);
                        TellPlacesAreFree(tookPlace.Keys.Where(address => !outcome.TookPlace.Contains(address)).ToList());
                    }
                    _ = TellOfEarlierStarts();
                    run.Result = outcome.Result;
                    run.ContractUID = contractUid;
                    run.Error = null;
                    foreach (var p in outcome.Result.ParticipantAddresses ?? new List<string>())
                        RecentDkgFailures.TryRemove(p, out _);
                    LogUtility.Log($"[FROST MPC] DKG ceremony completed on attempt {attempt}. Contract: {contractUid}, Address: {outcome.Result.TaprootAddress}, " +
                        $"Participants: {outcome.Result.ParticipantAddresses.Count}, Dropped: {run.Excluded.Count}, Sitting out: {sittingOut.Count}", "FrostMPCService.CoordinateDKGCeremony");
                    return Ended();
                }

                refusedLast.Clear();
                if (outcome.Began) atAnotherTip.Clear();
                // Those that refused the start for who takes part were right where one of them counts no more here either: they take the next one.
                var oneLess = SomebodyCountsNoMore() && everyone.Count(v => tookPartLast.Contains(v.ValidatorAddress)) < tookPartLast.Count;
                if (oneLess) foreach (var address in outcome.OthersCount) outcome.Failed.Remove(address);
                foreach (var address in outcome.TookPlace)
                {
                    tookPlace[address] = new() { (sessionId, auth) };
                    atItsMost.Remove(address);                                 // it had a place free beside the attempt
                    saidAtItsMost.Remove(address);
                }
                foreach (var address in outcome.Unanswered) if (!outcome.TookPlace.Contains(address)) MayHaveTaken(address, sessionId, auth);
                refusedSinceAWait = outcome.Began ? null : refusedSinceAWait + 1;
                foreach (var address in tookPartLast) if (!outcome.Failed.ContainsKey(address)) waitedOn.Remove(address);
                feeIsDue |= FeeLapsesSoon();                                   // one that gave its place away in this attempt waits for the fee then
                run.Error = outcome.Error ?? "The key ceremony failed.";
                if (auth is { Coordinator: null } && outcome.SomeTookTheStart) place?.IsLeft();
                // No fee wins a place for a start that a web wallet's owner signed alone (FrostSessionStorage.DkgPlaceToTake).
                var feeWinsAPlace = auth == null || auth.Coordinator != null;
                bool SaidNoRoom(string address, string reason) => (reason == PriorityFeeNeededFailure || outcome.Busy.Contains(address)) && !outcome.Proven.Contains(address);
                // Once the fee is paid, one that has no room yet (it may see the fee's block late) is asked before any other that sits out in the
                // first twelve attempts, or in half of those there were to spare where that is fewer: an attempt that is refused is over in
                // seconds. After them those that may take part come first. Not where fewer validators than the floor needs said that they keep
                // places: the others' are the ceremony's only while the fee counts. Nor one that took the start: that attempt took minutes.
                // One that names a higher fee than was paid is asked again too: a place comes free there for this one as ceremonies end.
                var askAgain = feePaid && !outcome.Began && attempt - paidBefore < Math.Min(12, (attempts - 1 - spare) / 2) && ShortfallOf(participants.Count(v => keepPlaces.Contains(v.ValidatorAddress) && !CountsAsLost(v.ValidatorAddress))) == null;
                var paidNow = feePaid || feeThatWins.Count > 0 ? PaidAlready() : 0M;
                var feeLapsed = feePaid && !WinsAPlace(paidNow);
                foreach (var address in running.Select(v => v.ValidatorAddress))
                {
                    var named = outcome.FeeThatWins.TryGetValue(address, out var wins);
                    if (named) feeThatWins[address] = wins;
                    // One that refused, or gave the place away, without naming a fee: what it named before stands. Not where that much is paid: it
                    // is full for another reason then, and no fee answers that.
                    else if (!outcome.Failed.TryGetValue(address, out var said) || !SaidNoRoom(address, said) || (feeThatWins.TryGetValue(address, out var before) && before <= paidNow)) feeThatWins.Remove(address);
                    if (named) namesItStill.Add(address); else namesItStill.Remove(address);
                    if (rekeyOf == null && outcome.AtItsMost.Contains(address)) saidAtItsMost.Add(address); else saidAtItsMost.Remove(address);
                    // Not for a re-key, nor for a start its owner signed alone: no fee keeps their places.
                    var lostPlace = outcome.LostPlace.Contains(address) && feeWinsAPlace && rekeyOf == null;
                    var says = outcome.Failed.GetValueOrDefault(address);
                    // One that is only busy once the fee counts no more says less than it did: that stands.
                    var asks = feePaid && !named && says == PriorityFeeNeededFailure;
                    if (asks || !feeLapsed || says == null || !SaidNoRoom(address, says)) { gavePlaceAway.Remove(address); asksAgain.Remove(address); }
                    if (lostPlace) gavePlaceAway.Add(address);
                    if (asks) asksAgain.Add(address);
                }
                var (paidAlready, paidWithTheFee) = outcome.FeeThatWins.Count > 0 ? (PaidAlready(), PaidWithTheFee()) : (0M, 0M);
                // Where a fee is named, it must be one that this fee is enough for; and, for one its owner chose, that it did not pay already.
                bool FeeWins(string address) => !outcome.FeeThatWins.TryGetValue(address, out var wins) || (wins <= paidWithTheFee && (!ownerChoseMore || wins > paidAlready));
                var timeLeft = LeftToWait() > 0;                               // once an attempt: it reads the blocks the fee counts in
                var waitsFirst = fewSigned && rekeyOf == null && timeLeft;
                // One that is full from now on starts level with those that are already: counted from one, it was asked alone as often as those had been
                // asked together, which used up the attempts though they had room by then.
                var leastFull = sittingOut.Where(sits => sits.Value.Why == DkgSitsOut.StayedFull && !atItsMost.ContainsKey(sits.Key)).Select(sits => stayedFull.GetValueOrDefault(sits.Key)).DefaultIfEmpty(0).Min();
                foreach (var (address, reason) in outcome.Failed)
                {
                    if (!outcome.Proven.Contains(address) && !everyone.Any(v => v.ValidatorAddress == address)) continue; // out of it in any case
                    var othersCount = outcome.OthersCount.Contains(address);
                    if (!outcome.Began && (othersCount || SaidNoRoom(address, reason))) refusedLast.Add(address);
                    // One that gave the place away for a fee is not asked once more for having been waited for: the fee is paid.
                    var feeKeepsIt = outcome.LostPlace.Contains(address) && !feeAsked && feeWinsAPlace && FeeWins(address);
                    var mayComeBack = attemptsToSpare && !(feeKeepsIt && feeIsDue) && (outcome.AtItsMost.Contains(address) ? !waitsFirst && !hadNoRoom.Contains(address)
                        : askAgain || (!feeKeepsIt && waitedFor.Remove(address)) || !hadNoRoom.Contains(address));
                    // One that took the start and had no room after it comes back once, whether or not it refused a start before.
                    var firstAfterTheStart = outcome.Began && SaidNoRoom(address, reason) && tookTheStart.Add(address);
                    DkgSitsOut? why = reason == UploadBudgetLeftOutFailure ? (sendWholeSet ? null : DkgSitsOut.UploadBudget)
                        : othersCount ? (atAnotherTip.Add(address) ? DkgSitsOut.AtAnotherTip : DkgSitsOut.StayedFull)
                        : !SaidNoRoom(address, reason) ? null
                        : !feeAsked && feeWinsAPlace && !outcome.AtItsMost.Contains(address) && FeeWins(address) && (reason == PriorityFeeNeededFailure || askedForFee.Contains(address) || (outcome.LostPlace.Contains(address) && !mayComeBack)
                            || (ownerChoseMore && outcome.FeeThatWins.ContainsKey(address))) ? DkgSitsOut.AskedForFee
                        : mayComeBack ? DkgSitsOut.NoRoom
                        : (feePaid || !saidAtItsMost.Contains(address)) && (!outcome.Began || firstAfterTheStart) ? DkgSitsOut.StayedFull : null;
                    // Lost to the floor, it is waited for while there is time: asked again and again, it used up the attempts there are in seconds.
                    if (why is null or DkgSitsOut.StayedFull && saidAtItsMost.Contains(address) && timeLeft) atItsMost[address] = attempt;
                    if (why != null)
                    {
                        feeWanted |= why == DkgSitsOut.AskedForFee;
                        if (why == DkgSitsOut.StayedFull) stayedFull[address] = Math.Max(stayedFull.GetValueOrDefault(address) + 1, leastFull);
                        sittingOut[address] = (why.Value, reason, attempt);
                        LogUtility.Log($"[FROST MPC] DKG attempt {attempt}: {address} sits out — {reason}", "FrostMPCService.CoordinateDKGCeremony");
                        continue;
                    }
                    run.Excluded.TryAdd(address, reason);
                    if (SaidNoRoom(address, reason)) droppedForRoom.Add(address); else droppedForRoom.Remove(address);
                    if (outcome.Proven.Contains(address))
                        RecentDkgFailures[address] = (TimeUtil.GetTime() + DkgFailureMemorySeconds, reason);
                    LogUtility.Log($"[FROST MPC] DKG attempt {attempt}: dropping {address} — {reason}", "FrostMPCService.CoordinateDKGCeremony");
                }
                // What its own output does not show is counted, once a ceremony (UnshownDkgFailures says what is not). More at once than the
                // floor can spare are likely this node's own connection. In a ceremony a web wallet's owner signed alone
                // anybody can send the rounds' messages, so a participant that refuses them is not counted.
                var unshown = outcome.Failed.Where(f => !outcome.Proven.Contains(f.Key) && f.Value != UploadBudgetLeftOutFailure
                    && !SaidNoRoom(f.Key, f.Value) && !outcome.RefusedStart.Contains(f.Key)).ToList();
                if (unshown.Count <= spare && feeWinsAPlace)
                    foreach (var (address, reason) in unshown)
                        if (noted.Add(address)) NoteUnshownDkgFailure(address, reason);
                if (outcome.Failed.Count == 0 && !oneLess && !outcome.Outdated)
                    break; // nobody to drop: another attempt would fail the same way
                // Refused in the last attempt because the chain dropped the fee's block meanwhile: one more is made, once the fee is mined again (above).
                // Not for a web wallet, whose owner signed no other start: sent again then, the fee would be paid for a ceremony that is over.
                if (attempt == attempts && attempts == mostAttempts && preSignedAuths is not { Count: > 0 } && refusedLast.Count > 0 && DkgPriorityFee.Dropped(paidWith).Count > 0) (attempts, onceMore) = (attempts + 1, true);
                if (attempt == attempts && attempts == mostAttempts && preSignedAuths is not { Count: > 0 } && !feeWanted && !feePaid) attempts = MostAttemptsWithoutAFee(spare);
            }

            // A re-key that ends without its key leaves its vault to the next leader. Its places, kept on for ten minutes, kept the re-keys of the other vaults
            // out meanwhile. Not a creation's: its owner may begin again with the fee it paid.
            if (rekeyOf != null) TellPlacesAreFree(tookPlace.Keys.ToList());
            if (stillWanted?.Invoke() == false) run.Error = "The ceremony was cancelled.";
            var fullForItsNetwork = everyone.Count(v => FullForItsNetwork(v.ValidatorAddress));
            var stillThere = everyone.Count(v => !run.Excluded.ContainsKey(v.ValidatorAddress) && !CountsAsLost(v.ValidatorAddress));
            if (fullForItsNetwork > 0 && stillWanted?.Invoke() != false && ShortfallOf(stillThere) != null && ShortfallOf(stillThere + fullForItsNetwork) == null)
                run.Error += $" {fullForItsNetwork} validator(s) it needs have as many key ceremonies from this leader's network under way as they take: begin again once some of those have ended.";
            if (StartsNearlyOver() && stillWanted?.Invoke() != false)
                run.Error += " Validators take the starts its owner signed for half an hour, which is over or nearly so: prepare and sign it again.";
            if (stillWanted?.Invoke() != false && (feeThatWins.Count > 0 || gavePlaceAway.Count > 0 || asksAgain.Count > 0))
            {
                var paidAlready = PaidAlready();
                // Some ask for a fee without an amount, or gave the place away for one they did not name. Those that ask may cost less than what
                // others name. Those that gave it away are counted on only where the creation needs them. Either way what the others name is the least.
                var named = FeeThatCompletes(paidAlready);
                var withThoseThatAsk = FeeThatCompletes(paidAlready, withThoseThatAsk: true);
                var enough = withThoseThatAsk ?? FeeThatCompletes(paidAlready, withThoseThatAsk: true, withPlacesGivenAway: true);
                var aFeeCounts = WinsAPlace(paidAlready);
                // The most was paid, and it needs some that gave the place away. One that only asks for a fee did not refuse the most: that counts no more.
                var paidTheMost = feeAsked && fee >= DkgPriorityFee.Most && withThoseThatAsk == null;
                var refusedTheMost = paidTheMost && FeeThatCompletes(paidAlready, withPlacesGivenAway: true) == 0M;
                const string places = "Places cost less once fewer ceremonies run.";
                var noneLeftForIt = !feeAsked && run.Attempts >= attempts && PaidWithTheFee() > paidAlready;     // nothing is sent of a chosen fee that is paid
                const string noAttemptLeft = "The priority fee was not sent, as no attempt was left to run with it: a web wallet's owner signs more sessions.";
                var couldNotBe = feeNotPaid ? $"The priority fee of {fee} VFX was to be paid, and was not in time: the owner's account must hold it beside what a leader and a validator must keep, a signed one lapses after {Globals.MaxTxAgeSeconds / 60} minutes, or once the account sends anything else, and it must be mined within a few blocks." : "";
                if (enough > 0M)
                {
                    run.PriorityFeeThatWins = enough;
                    var withinTheFee = enough <= PaidWithTheFee();
                    run.Error += $" Validators it needs have every key ceremony place taken. By their answers, a priority fee of {(named != enough ? "at least " : "")}{enough} VFX would have won it places there" +
                        (paidAlready > 0M ? $"; {paidAlready} VFX of it is paid and still counts. " : ". ") +
                        (enough > DkgPriorityFee.Most ? $"That is more than the {DkgPriorityFee.Most} VFX an owner can choose. {places}"
                        : withinTheFee && feeNotPaid ? couldNotBe
                        : withinTheFee && feeWanted && noneLeftForIt ? noAttemptLeft
                        : $"To pay that, begin the creation again with it as the priority fee; nothing is paid above {VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgPriorityFeePerPlace} VFX unless its owner chooses to. {couldNotBe}".TrimEnd());
                }
                // Not where the fee counts, and is only not seen yet by those that ask for it.
                else if (enough != null && named != enough && (withThoseThatAsk == null || !aFeeCounts))
                    run.Error += " Validators it needs gave its places away while it ran, to leaders that paid or hold more. " +
                        (feeNotPaid ? couldNotBe
                        : noneLeftForIt ? noAttemptLeft
                        : paidAlready >= DkgPriorityFee.Most || refusedTheMost ? $"As much as an owner can choose was paid. {places}"
                        : paidTheMost ? $"As much as an owner can choose was paid, and does not count in full once another fee is mined. A priority fee may keep them. {places}"
                        : $"A {(aFeeCounts ? "higher " : "")}priority fee may keep them.");
            }
            LogUtility.Log($"[FROST MPC] DKG ceremony {ceremonyId} failed after {run.Attempts} attempt(s): {run.Error}", "FrostMPCService.CoordinateDKGCeremony");
            return Ended();
        }

        /// <summary>A participant this attempt left out for the Round 2 upload budget (<see cref="LeftOutForTheUploadBudget"/>).</summary>
        public const string UploadBudgetLeftOutFailure = "does not take its Round 2 set as a manifest, beyond what the ceremony's upload holds";

        /// <summary>
        /// Whether a validator's answer says it has no room for the ceremony: "too many" (429) or "busy" (503), or, once it took the
        /// start (<paramref name="started"/>), that it holds no such ceremony (404): its place went to a leader that paid the
        /// priority fee. A large set or batch for a ceremony it does not hold is refused for its length before that is looked at
        /// (413, FrostRequestBodyLimits.MaxBytesFor). Booked as failing, those used up what the participation floor can spare, with
        /// the fee that would have brought them back never asked for.
        /// </summary>
        internal static bool HadNoRoom(System.Net.HttpStatusCode answer, bool started) =>
            answer is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable
                || (started && LostItsPlace(answer));

        /// <summary>Whether that answer of a validator that took the start says that it holds the ceremony no more, not only that it is busy.</summary>
        private static bool LostItsPlace(System.Net.HttpStatusCode answer) => answer is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.RequestEntityTooLarge;

        /// <summary>Books a step's validators that had no room, each with whether it lost the place it had.</summary>
        private static void NoteNoRoom(IReadOnlyDictionary<string, bool> noRoom, HashSet<string>? busy, HashSet<string>? lostPlace)
        {
            busy?.UnionWith(noRoom.Keys);
            lostPlace?.UnionWith(noRoom.Where(v => v.Value).Select(v => v.Key));
        }

        /// <summary>
        /// Whether a validator whose connection broke off as it was sent a set or batch holds the ceremony no more: one refused for
        /// its length unread ends so as often as in an answer (<see cref="HadNoRoom"/>). Its answer to a read of its commitment says it.
        /// </summary>
        private static async Task<bool> HoldsItNoMore(string sessionId, VBTCValidator validator, (string Caller, Func<string, string?> Sign)? reader)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var response = await _httpClient.SendAsync(SignedRead($"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/round1/{sessionId}",
                    VerifiedXCore.Bitcoin.FROST.FrostReadAuth.DkgRound1, sessionId, reader, validator.ValidatorAddress), limit.Token);
                return response.StatusCode == System.Net.HttpStatusCode.NotFound;
            }
            catch { return false; }
        }

        /// <summary>A refused start's answer: a few flat fields.</summary>
        private static readonly VerifiedXCore.Utilities.JsonShape StartRefusalShape = new(MaxDepth: 2, MaxItems: 16, MaxContainers: 2, MaxStringBytes: 4096, ObjectRoot: true);

        /// <summary>
        /// The fee that a full validator says would win a place there (its answer's PriorityFeeThatWins), or null: none named, as an earlier
        /// version's, or one that no leader could have to pay (FrostSessionStorage.MostDkgFeeThatWins). An owner may act on it, and nothing else
        /// checks a validator's word that its places are taken.
        /// </summary>
        internal static decimal? FeeThatWinsIn(string answer)
        {
            try
            {
                var fee = VerifiedXCore.Utilities.BoundedJson.Parse(answer, StartRefusalShape)["PriorityFeeThatWins"] is JValue { Type: JTokenType.Float or JTokenType.Integer } named ? named.Value<decimal>() : 0M;
                fee = Math.Ceiling(fee / VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgFeeStep) * VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgFeeStep;
                return fee > 0M && fee >= VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.DkgPriorityFeePerPlace && fee <= VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.MostDkgFeeThatWins() ? fee : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>A validator refused the start: its places are full and the leader has not paid the priority fee (DkgPriorityFee).</summary>
        public const string PriorityFeeNeededFailure = "refused the DKG start: its places are full and a priority fee is needed";

        /// <summary>
        /// Why a dealer's Round 2 output is not one sealed package for each of <paramref name="recipientIds"/>, each within
        /// the size a recipient opens (as relayed to it); null when it is.
        /// </summary>
        /// <summary>The longest sealed share the coordinator relays (an honest one is about 300 characters).</summary>
        public const int MaxSealedShareLength = 4_096;

        internal static string? Round2OutputRefusal(string shares, IReadOnlyCollection<string> recipientIds)
        {
            JObject map;
            try { map = JObject.Parse(shares); }
            catch { return "gave a Round 2 output that is not a map of sealed shares"; }
            var names = map.Properties().Select(p => p.Name).ToList();
            if (names.Count != recipientIds.Count || !recipientIds.All(id => map.Property(id, StringComparison.Ordinal) != null))
                return "gave a Round 2 output that is not one share for each other participant";
            foreach (var p in map.Properties())
            {
                if (p.Value.Type != JTokenType.String || !((string)p.Value!).StartsWith(FrostShareCrypto.Prefix, StringComparison.Ordinal))
                    return "gave a Round 2 share that is not sealed";
                if (new JObject { [p.Name] = p.Value }.ToString(Formatting.None).Length > FrostDkgBlame.MaxDealerEntryLength)
                    return "gave a Round 2 share over the size a recipient opens";
                // An honest sealed share is a few hundred characters, always: one near the recipients' limit, copied into
                // every other recipient's batch, could time their deliveries out (round 14). Only the coordinator is this
                // strict; it only ever drops the dealer.
                if (((string)p.Value!).Length > MaxSealedShareLength)
                    return "gave a Round 2 share far over a sealed share's size";
            }
            return null;
        }

        /// <summary>The pause before a request answered "busy" or "too many" is asked again. Settable for tests only.</summary>
        internal static TimeSpan AskedAgainAfter = TimeSpan.FromSeconds(2);

        /// <summary>
        /// A request answered "busy" (503: the session's lock was held past the validator's wait) or "too many" (429: a count
        /// of signature checks or of asks was full) is asked again twice before the answer counts against the validator: requests anyone can send can hold that lock a while (fifth
        /// review, round 16). The tries share one deadline, the client's limit for a single request: a validator that
        /// answered "busy" just inside that limit each time was otherwise waited for three times over, and one that stays
        /// inside it is never the one left out. <paramref name="cancel"/> ends them sooner (the caller's own deadline).
        /// </summary>
        /// <param name="completion">When the answer is returned: <see cref="HttpCompletionOption.ResponseHeadersRead"/> for a
        /// caller that reads the body itself within a bound, so a peer's long reply is never held whole first.</param>
        /// <param name="busy">Told of each such answer that is asked again: the time may end before the next one.</param>
        internal static async Task<HttpResponseMessage> SendRetryingBusy(HttpClient client, Func<HttpRequestMessage> make, int tries = 3, CancellationToken cancel = default,
            HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, Action? busy = null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            deadline.CancelAfter(client.Timeout);
            for (var i = 1; ; i++)
            {
                using var request = make();
                HttpResponseMessage response;
                try { response = await client.SendAsync(request, completion, deadline.Token); }
                catch (HttpRequestException) when (i < tries && !deadline.IsCancellationRequested)
                {
                    // A connection reset or refused: asked again, as a "busy" answer is, within the same deadline.
                    await Task.Delay(AskedAgainAfter, deadline.Token);
                    continue;
                }
                // "Too many" (429) is asked again as "busy" is: a count of checks or asks full a moment, the caller's share of it back soon.
                if ((response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable && response.StatusCode != System.Net.HttpStatusCode.TooManyRequests) || i >= tries) return response;
                busy?.Invoke();
                response.Dispose();
                await Task.Delay(AskedAgainAfter, deadline.Token);
            }
        }

        /// <summary>A request's body that tells when it is sent: there is a connection by then, and the other side may have the request whether or not it answers.</summary>
        private sealed class ToldWhenSent : HttpContent
        {
            private readonly HttpContent _body;
            private readonly Action _sent;
            public ToldWhenSent(HttpContent body, Action sent)
            {
                (_body, _sent) = (body, sent);
                Headers.ContentType = body.Headers.ContentType;
            }
            protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            {
                _sent();
                return _body.CopyToAsync(stream, context);
            }
            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) _body.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>The tries of one request (<see cref="SendRetryingBusy"/>): whether one of them was sent and got no answer. The other side may have acted on it, whatever it says to the next.</summary>
        private sealed class AnswersLost
        {
            /// <summary>The last try was sent, and is not answered yet or never was.</summary>
            public bool LastWasSent { get; private set; }
            /// <summary>One before it was sent, and is asked again without an answer.</summary>
            public bool OneWasLost { get; private set; }
            public HttpRequestMessage Next(string url, HttpContent body)
            {
                (OneWasLost, LastWasSent) = (OneWasLost || LastWasSent, false);
                return new HttpRequestMessage(HttpMethod.Post, url) { Content = new ToldWhenSent(body, () => LastWasSent = true) };
            }
            /// <summary>The last try was answered, and is asked again.</summary>
            public void Answered() => LastWasSent = false;
        }

        /// <summary>
        /// The hash of the public key package the holders of a key attested when they made it, when the chain has it. For
        /// the key a vault was created with (named by the vault's UID) the vault's proof names it, whether or not the vault
        /// has since moved to a later key. For a later key it is the hash recorded with the key (from
        /// Globals.RekeyPackageHashRecordedHeight). Null otherwise: an older proof, or a later key recorded without it.
        /// </summary>
        internal static string? AttestedPackageHash(string scUID)
        {
            try
            {
                var key = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID);
                if (key != null && key.Generation != 0) return string.IsNullOrEmpty(key.PublicKeyPackageHash) ? null : key.PublicKeyPackageHash;
                if (key != null && VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyUidOf(key) != key.SmartContractUID) return null;
                var hash = FrostDkgAttestation.ParseProof(VBTCChainView.GetVault(key?.SmartContractUID ?? scUID)?.Feature?.DKGProof)?.PublicKeyPackageHash;
                return string.IsNullOrEmpty(hash) ? null : hash;
            }
            catch { return null; }
        }

        /// <summary>The group key a public key package carries (its verifying key, as a ceremony's result gives the group key); null when it cannot be read.</summary>
        internal static string? GroupKeyOf(string? pubkeyPackage)
        {
            try
            {
                return string.IsNullOrEmpty(pubkeyPackage) ? null
                    : VerifiedXCore.Utilities.BoundedJson.Parse(pubkeyPackage, FrostRequestBodyLimits.PackageShape)["verifying_key"] is JValue { Type: JTokenType.String } key ? key.Value<string>() : null;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>The participants no share can be sealed to: no registered key, or one that does not derive the address.</summary>
        internal static List<string> UnsealableParticipants(IEnumerable<VBTCValidator> validators, Func<string, string?> verifiedKeyOf) =>
            validators.Select(v => v.ValidatorAddress).Where(a => string.IsNullOrEmpty(verifiedKeyOf(a))).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>
        /// One ceremony over exactly these participants; on failure, the participants that caused it. While it runs, a place is taken for the
        /// creation at each of <paramref name="holdPlaceAt"/>, which are not of it (<see cref="HoldPlaces"/>).
        /// </summary>
        private static async Task<DkgAttempt> RunDkgAttempt(
            string contractUid,
            string sessionId,
            string leaderAddress,
            List<VBTCValidator> validators,
            int threshold,
            Action<int, int>? progressCallback,
            PreSignedLeaderAuth? preSignedAuth,
            string? rekeyOf = null,
            Func<int, string?>? participantShortfall = null,
            bool sendWholeSet = false,
            List<VBTCValidator>? holdPlaceAt = null)
        {
            var attempt = new DkgAttempt();
            Func<bool, Task>? letGo = null;
            try
            {
                // A participant whose registered key does not derive its address can be sent no share: every honest
                // dealer refused Round 2 over it and was dropped, while it stayed in (fifth review, round 13). It is left
                // out before the start. When nobody's key can be used, this node's registry is not ready: nobody is blamed.
                // Each participant's key, taken once: disputes are settled with these, not the registry at settlement time
                // (a participant that left the registry in between had its honest dealer ruled bad; round 14).
                var keys = validators.Select(v => v.ValidatorAddress).Distinct(StringComparer.Ordinal)
                    .Select(a => (Address: a, Key: FrostShareCrypto.VerifiedPublicKey(a))).Where(x => x.Key != null)
                    .ToDictionary(x => x.Address, x => x.Key!, StringComparer.Ordinal);
                var unsealable = UnsealableParticipants(validators, a => keys.TryGetValue(a, out var k) ? k : null);
                if (unsealable.Count == validators.Count && validators.Count > 0)
                {
                    attempt.Error = "This node cannot see the validators' registered keys yet (registry not synced).";
                    return attempt;
                }
                if (unsealable.Count > 0)
                {
                    foreach (var address in unsealable) { attempt.Failed[address] = "its registered key does not derive its address (no share can be sealed to it)"; attempt.Proven.Add(address); }
                    attempt.Error = $"{unsealable.Count} of {validators.Count} validators have no usable registered key.";
                    return attempt;
                }

                // Start: FROST DKG needs every participant from here on.
                await BroadcastDKGStart(sessionId, contractUid, leaderAddress, validators, threshold, preSignedAuth, attempt.Failed, rekeyOf, attempt.Busy, attempt);
                if (holdPlaceAt is { Count: > 0 }) letGo = HoldPlaces(sessionId, contractUid, leaderAddress, validators, holdPlaceAt, threshold, preSignedAuth, attempt, rekeyOf);
                if (attempt.Failed.Count > 0)
                {
                    attempt.Error = $"{attempt.Failed.Count} of {validators.Count} validators did not join the key ceremony.";
                    // Those that asked for the priority fee or had no room too: they may be asked again under a new start, and by
                    // then no copy of this one is taken there.
                    bool MayBeAskedAgain(VBTCValidator v) => !attempt.Failed.TryGetValue(v.ValidatorAddress, out var why) || why == PriorityFeeNeededFailure || attempt.Busy.Contains(v.ValidatorAddress) || attempt.OthersCount.Contains(v.ValidatorAddress);
                    // The others too, though no attempt waits for them: one whose answer was lost may have taken the start, and holds a place for it;
                    // one that refused it, or never had it, takes no copy of it later.
                    _ = AbortDkgAttempt(sessionId, leaderAddress, validators.Where(v => !MayBeAskedAgain(v)).ToList(), preSignedAuth, rekeyOf: rekeyOf);
                    await AbortDkgAttempt(sessionId, leaderAddress, validators.Where(MayBeAskedAgain), preSignedAuth, rekeyOf: rekeyOf);
                    return attempt;
                }
                attempt.Began = true;
                progressCallback?.Invoke(0, 10);

                // Round 1: each validator's own commitment, and its proof of knowledge (a bad one fails every honest
                // participant's Round 2, which would otherwise look like everyone failing).
                progressCallback?.Invoke(1, 30);
                var reader = ReadSigner(leaderAddress, preSignedAuth);
                var pullsRound2 = new HashSet<string>(StringComparer.Ordinal);
                var commitments = await CollectDKGRound1Commitments(sessionId, validators, reader, pullsRound2, attempt.Busy, attempt.LostPlace);
                foreach (var v in validators.Where(v => !commitments.ContainsKey(v.ValidatorAddress)))
                    attempt.Failed[v.ValidatorAddress] = "did not provide a Round 1 commitment" + (attempt.Busy.Contains(v.ValidatorAddress) ? " (it had no room left for the ceremony)" : "");
                if (attempt.Failed.Count == 0)
                {
                    var minSigners = FrostDkgAttestation.CeremonyThreshold(validators.Count, threshold, rekeyOf);
                    var invalid = FrostDkgBlame.InvalidRound1Packages(commitments, validators.Select(v => v.ValidatorAddress).ToList(), minSigners);
                    if (invalid == null)
                        LogUtility.Log("[FROST MPC] Round 1 commitment check unavailable (native library); continuing without it.", "FrostMPCService.RunDkgAttempt");
                    else
                        foreach (var address in invalid)
                        {
                            attempt.Failed[address] = "invalid Round 1 commitment (its form or its proof of knowledge)";
                            attempt.Proven.Add(address);
                        }
                }
                // A participant that does not take its Round 2 set as a manifest is sent the whole set, and its commitment is
                // carried in every other participant's manifest. A few such at the largest P brought the leader's upload back to
                // the whole set for each participant. Beyond what the upload budget holds they are left out of this attempt,
                // and the rerun goes on without them, but only as many as the participation floor can spare: the rest are sent
                // the whole set, as before manifests, rather than the ceremony failing while validators run older builds.
                if (attempt.Failed.Count == 0)
                    foreach (var address in LeftOutThisAttempt(commitments, pullsRound2, participantShortfall, sendWholeSet))
                        attempt.Failed[address] = UploadBudgetLeftOutFailure;
                if (attempt.Failed.Count > 0)
                {
                    attempt.Error = $"Round 1 failed for {attempt.Failed.Count} of {validators.Count} validators.";
                    await AbortDkgAttempt(sessionId, leaderAddress, validators, preSignedAuth, rekeyOf: rekeyOf);
                    return attempt;
                }
                progressCallback?.Invoke(1, 40);

                // Round 2: shares generated by each validator and delivered to each recipient.
                progressCallback?.Invoke(2, 50);
                await CoordinateShareDistribution(sessionId, validators, commitments, leaderAddress, preSignedAuth, attempt.Failed, attempt.StartBodyHash, keys, attempt.Proven, pullsRound2, attempt.Busy, reader, attempt.LostPlace);
                if (attempt.Failed.Count > 0)
                {
                    attempt.Error = $"Round 2 failed for {attempt.Failed.Count} of {validators.Count} validators.";
                    await AbortDkgAttempt(sessionId, leaderAddress, validators, preSignedAuth, rekeyOf: rekeyOf);
                    return attempt;
                }
                progressCallback?.Invoke(2, 65);

                // Results: every participant must have finished with the same key and attested it.
                progressCallback?.Invoke(3, 85);
                attempt.Result = await AggregateDKGResult(sessionId, contractUid, validators, threshold, leaderAddress, attempt.Failed, rekeyOf,
                    requirePossession: FrostDkgAttestation.PossessionRequiredAtTip(validators.Count > 0 && validators.All(v => v.IsS3C), rekeyOf), round1Commitments: commitments, reader: reader, proven: attempt.Proven, busy: attempt.Busy, lostPlace: attempt.LostPlace);
                // One of them stopped counting since the start: the chain takes no key that it holds a share of, and the ceremony runs again without it. Nor
                // does it take one of fewer than the floor is now, as others came to count: it runs again with those that sit out.
                var countedNoMore = attempt.Result == null ? new List<string>() : FrostDkgAttestation.CountedNoMore(attempt.Result.ParticipantAddresses, validators.All(v => v.IsS3C), rekeyOf);
                var tooFew = attempt.Result == null ? null : participantShortfall?.Invoke(attempt.Result.ParticipantAddresses.Count);
                attempt.Outdated = countedNoMore.Count > 0 || tooFew != null;
                if (attempt.Outdated) attempt.Result = null;
                if (attempt.Result == null)
                    await AbortDkgAttempt(sessionId, leaderAddress, validators, preSignedAuth, rekeyOf: rekeyOf);
                if (attempt.Result == null)
                    attempt.Error = countedNoMore.Count > 0 ? $"{string.Join(", ", countedNoMore)} stopped counting for a key ceremony while it ran."
                        : tooFew ?? (attempt.Failed.Count > 0
                        ? $"{attempt.Failed.Count} of {validators.Count} validators did not finish the key ceremony with a valid attestation."
                        : "No validator returned a usable key ceremony result.");
                else
                {
                    progressCallback?.Invoke(3, 100);
                    // The places kept for a next attempt are free: nobody waits for the validators to hear it.
                    _ = AbortDkgAttempt(sessionId, leaderAddress, validators.Where(v => attempt.KeepPlaces.Contains(v.ValidatorAddress)), preSignedAuth, finished: true, rekeyOf);
                }
                return attempt;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"DKG attempt error: {ex.Message}", "FrostMPCService.RunDkgAttempt");
                attempt.Error = "The key ceremony failed unexpectedly.";
                if (attempt.Result == null) await AbortDkgAttempt(sessionId, leaderAddress, validators, preSignedAuth, rekeyOf: rekeyOf); // as any attempt that fails
                return attempt;
            }
            finally
            {
                // Given up before the next attempt asks those validators again.
                var givingUp = letGo?.Invoke(attempt.Result != null) ?? Task.CompletedTask;
                if (attempt.Result == null) await givingUp;
                else attempt.HeldPlacesLetGo = givingUp;
            }
        }

        /// <summary>
        /// Gives up a failed attempt's sessions on its participants, so they hold no place there while later attempts
        /// run (each under a new session). Only a leader whose key is on this node signs one; a web wallet's attempt
        /// (pre-signed) is left to give its places back on its own, two minutes after it last went on. Best effort. Of an
        /// attempt that all of them <paramref name="finished"/>, it frees the places they keep for the next one. Told to one of them, whether that one
        /// freed a place (<see cref="KeptDkgPlace.FreedHeader"/>); null where it does not say, or may have before, in an answer that was lost.
        /// </summary>
        internal static async Task<bool?> AbortDkgAttempt(string sessionId, string leaderAddress, IEnumerable<VBTCValidator> validators, PreSignedLeaderAuth? preSignedAuth, bool finished = false, string? rekeyOf = null)
        {
            // A web wallet's attempt is given up by the coordinator key its owner delegated it to; one signed by its owner alone
            // is left to give its places back on its own.
            if (preSignedAuth != null && preSignedAuth.Coordinator == null) return null;
            bool? freed = null;
            try
            {
                var timestamp = TimeUtil.GetTime();
                FrostDKGAbortRequest? Signed(string? finishedAt)
                {
                    var message = FrostDKGAbortRequest.Message(sessionId, leaderAddress, timestamp, finishedAt);
                    var signature = preSignedAuth?.Coordinator != null ? preSignedAuth.Coordinator.Sign(message)
                        : VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, message);
                    return string.IsNullOrEmpty(signature) || signature == "F" ? null
                        : new FrostDKGAbortRequest
                        {
                            SessionId = sessionId, LeaderAddress = leaderAddress, Timestamp = timestamp, LeaderSignature = signature, Finished = finishedAt != null,
                            OwnerSignature = preSignedAuth?.StartSignature, OwnerTimestamp = preSignedAuth?.StartTimestamp, RekeyOf = rekeyOf,
                        };
                }
                var givesUp = finished ? null : Signed(null);
                if (!finished && givesUp == null) return null;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await Task.WhenAll(validators.Where(v => InputValidationHelper.ValidateValidatorIPAddress(v.IPAddress, out _)).Select(async v =>
                {
                    if (finished) await Task.Yield(); // signed for each validator, and the caller goes on meanwhile
                    var request = givesUp ?? Signed(v.ValidatorAddress);
                    if (request == null) return;
                    // Asked again on a reset or a "busy" answer, within the same ten seconds.
                    var way = new AnswersLost();
                    try
                    {
                        using var answer = await SendRetryingBusy(_httpClient, () => way.Next($"http://{v.IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/abort", JsonContent.Create(request)), cancel: cts.Token, busy: way.Answered);
                        if (answer.Headers.TryGetValues(KeptDkgPlace.FreedHeader, out var said)) freed = said.Contains("1") ? true : way.OneWasLost ? null : false;
                    }
                    catch { }
                }));
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[FROST MPC] Could not give up DKG session {sessionId}: {ex.Message}", "FrostMPCService.AbortDkgAttempt");
            }
            return freed;
        }

        /// <summary>
        /// Broadcast the DKG start to every participant; each one that does not accept it is added to
        /// <paramref name="failed"/> (FROST DKG needs all of them).
        /// </summary>
        internal static async Task BroadcastDKGStart(
            string sessionId,
            string contractUid,
            string leaderAddress,
            List<VBTCValidator> validators,
            int threshold,
            PreSignedLeaderAuth? preSignedAuth,
            Dictionary<string, string> failed,
            string? rekeyOf = null,
            HashSet<string>? busy = null,
            DkgAttempt? attempt = null,
            VBTCValidator? onlyTo = null,
            CancellationToken cancel = default)
        {
            // Sign with leader's key using deterministic message format
            // Any VFX wallet owner can be the leader — not just validators
            // When preSignedAuth is provided (web wallet flow), use the pre-signed signature
            // instead of calling AddressSignature() which requires a local private key.
            long timestamp;
            string leaderSignature;

            if (preSignedAuth != null && !string.IsNullOrEmpty(preSignedAuth.StartSignature))
            {
                timestamp = preSignedAuth.StartTimestamp;
                leaderSignature = preSignedAuth.StartSignature;
                LogUtility.Log($"[FROST MPC] Using pre-signed leader auth for DKG start (web wallet flow)",
                    "FrostMPCService.BroadcastDKGStart");
            }
            else
            {
                timestamp = TimeUtil.GetTime();
                var leaderMessage = $"{sessionId}.{leaderAddress}.{timestamp}";
                leaderSignature = VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, leaderMessage);
            }

            var startRequest = new FrostDKGStartRequest
            {
                SessionId = sessionId,
                SmartContractUID = contractUid, // NEW-26: the contract UID the validators attest and store their key under
                LeaderAddress = leaderAddress,
                Timestamp = timestamp,
                LeaderSignature = leaderSignature,
                ParticipantAddresses = validators.Select(v => v.ValidatorAddress).ToList(),
                RequiredThreshold = threshold,
                RekeyOf = rekeyOf,
            };
            // From Globals.CeremonyStartSignedHeight the start names its network, and a web wallet's start names the
            // coordinator key its owner delegated to (TM-K1); both are in the hash the start is signed over. Below the height a
            // web wallet's start delegated to a coordinator does the same (only when every participant takes one).
            if (FrostDkgLeaderAuth.StartSignedActive((Globals.LastBlock?.Height ?? 0) + 1) || preSignedAuth?.Coordinator != null)
            {
                startRequest.Network = VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName;
                if (preSignedAuth?.Coordinator != null)
                {
                    startRequest.CoordinatorAddress = preSignedAuth.Coordinator.Address;
                    startRequest.DelegationSignature = preSignedAuth.DelegationSignature;
                    // From CeremonyLivenessHeight the coordinator times each attempt itself (and signs it with the whole start);
                    // the owner's time travels beside it, for the owner's signature over the session. Aged on the owner's time,
                    // a few validators stalling one attempt after another used up every attempt the owner signed for.
                    if ((Globals.LastBlock?.Height ?? 0) + 1 >= Globals.CeremonyLivenessHeight)
                    {
                        startRequest.OwnerTimestamp = startRequest.Timestamp;
                        startRequest.Timestamp = TimeUtil.GetTime();
                    }
                }
            }
            // A leader whose key is here signs the whole start, and a web wallet's delegated coordinator does in its owner's
            // place; its Round 2 set and share batch are then signed too, and validators take that session's content from
            // it only. (A web wallet's start not delegated, below the height, is signed by nothing more.)
            if (preSignedAuth == null)
                startRequest.BodySignature = VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(startRequest)));
            else if (startRequest.CoordinatorAddress != null)
                startRequest.BodySignature = preSignedAuth.Coordinator!.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(startRequest)));
            if (attempt != null) attempt.StartBodyHash = FrostDkgLeaderAuth.StartBodyHash(startRequest);

            var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
            var noRoom = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
            var refused = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
            var keepPlaces = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(); // whether it took the start
            var feeThatWins = new System.Collections.Concurrent.ConcurrentDictionary<string, decimal>();
            var atItsMost = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
            var unanswered = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(); // it was sent there: it may have been taken
            var tasks = (onlyTo == null ? validators : new List<VBTCValidator> { onlyTo }).Select(async validator =>
            {
                var (saidBusy, way) = (false, new AnswersLost());
                try
                {
                    // FIND-007 Fix: Defensive IP validation before HTTP call (last resort)
                    if (!InputValidationHelper.ValidateValidatorIPAddress(validator.IPAddress, out string ipError))
                    {
                        ErrorLogUtility.LogError($"FIND-007 Security (HTTP Client): Blocked HTTP call to invalid validator IP. Address: {validator.ValidatorAddress}, IP: {validator.IPAddress}, Error: {ipError}",
                            "FrostMPCService.BroadcastDKGStart");
                        failures[validator.ValidatorAddress] = "invalid IP address";
                        return;
                    }

                    var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/start";
                    // Asked again on a reset or a "busy" answer: the same start is answered the same way twice. No attempt waits for one
                    // whose place is only held (HoldPlaces): it is asked for nearly as long as a refused start may still be taken.
                    var response = await SendRetryingBusy(_httpClient, () => way.Next(url, JsonContent.Create(startRequest)),
                        tries: onlyTo == null ? 3 : 12, cancel: cancel, busy: () => { saidBusy = true; way.Answered(); }); // busy: not taken
                    if (response.Headers.Contains(KeptDkgPlace.Header)) keepPlaces[validator.ValidatorAddress] = response.IsSuccessStatusCode;
                    if (!response.IsSuccessStatusCode)
                    {
                        var errorBody = await response.Content.ReadAsStringAsync();
                        LogUtility.Log($"[FROST MPC] DKG Start REJECTED by {validator.ValidatorAddress}: HTTP {(int)response.StatusCode} — {errorBody}",
                            "FrostMPCService.BroadcastDKGStart");
                        // Its places full and this leader not paying for one: answered by the owner's priority fee, if held
                        // (CoordinateDKGCeremony), not by leaving the validator out.
                        if (way.OneWasLost) unanswered[validator.ValidatorAddress] = true;    // it may have taken the start before it had no room for it
                        failures[validator.ValidatorAddress] = errorBody.Contains(VerifiedXCore.Bitcoin.FROST.DkgPriorityFee.Marker, StringComparison.Ordinal)
                            ? PriorityFeeNeededFailure : $"refused the DKG start (HTTP {(int)response.StatusCode})";
                        if (HadNoRoom(response.StatusCode, started: false))
                        {
                            noRoom[validator.ValidatorAddress] = false;
                            if (FeeThatWinsIn(errorBody) is { } wins) feeThatWins[validator.ValidatorAddress] = wins;
                            if (VerifiedXCore.Bitcoin.FROST.Models.FrostSessionStorage.ItsNetworkHasAsManyAsItMay(errorBody)) atItsMost[validator.ValidatorAddress] = true;
                        }
                        else refused[validator.ValidatorAddress] = FrostDkgAttestation.RefusesWhoTakesPart(errorBody);
                    }
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[FROST MPC] Failed to contact validator {validator.ValidatorAddress}: {ex.Message}",
                        "FrostMPCService.BroadcastDKGStart");
                    failures[validator.ValidatorAddress] = "did not answer the DKG start";
                    if (way.LastWasSent || way.OneWasLost) unanswered[validator.ValidatorAddress] = true;
                    if (saidBusy) noRoom[validator.ValidatorAddress] = false; // busy, or without room, to the end of its time
                }
            });
            await Task.WhenAll(tasks);

            foreach (var (address, reason) in failures) failed[address] = reason;
            NoteNoRoom(noRoom, busy, null);
            if (attempt != null) attempt.SomeTookTheStart = failures.Count < validators.Count || !unanswered.IsEmpty;
            attempt?.Unanswered.UnionWith(unanswered.Keys);
            attempt?.RefusedStart.UnionWith(refused.Keys);
            attempt?.OthersCount.UnionWith(refused.Where(r => r.Value).Select(r => r.Key));
            attempt?.AtItsMost.UnionWith(atItsMost.Keys);
            attempt?.KeepPlaces.UnionWith(keepPlaces.Keys);
            attempt?.TookPlace.UnionWith(keepPlaces.Where(k => k.Value).Select(k => k.Key));
            if (attempt != null)
                foreach (var (address, wins) in feeThatWins) attempt.FeeThatWins[address] = wins;
            if (onlyTo == null) LogUtility.Log($"[FROST MPC] DKG Start broadcast: {validators.Count - failures.Count}/{validators.Count} joined",
                "FrostMPCService.BroadcastDKGStart");
        }

        /// <summary>How long after a validator had no room, or did not answer, it is asked again to hold a place. Settable for tests only.</summary>
        internal static TimeSpan HoldPlacesAgainAfter = TimeSpan.FromSeconds(20);
        /// <summary>
        /// The time such a validator has to answer though the attempt is over: one refused at its start is over in seconds. And after one that
        /// gave the key, which nobody waits for: one that has just taken its place is told so only when its answer is here.
        /// </summary>
        private static readonly TimeSpan HoldPlacesAtLeast = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Takes a place for the creation, or re-key, at each of <paramref name="holdPlaceAt"/>, which sit this attempt out: a start of its own, under the
        /// attempt's session, that names it beside the attempt's participants. None of its rounds follows, so the attempt neither waits for
        /// them nor fails by them; a validator that keeps places (<see cref="KeptDkgPlace"/>) has one for the creation when it is needed.
        /// Called once the attempt's participants have answered its own start: before, one of these could send its start on to them.
        /// What is returned gives those starts up, or, told that the creation has its key, the places. Whoever took one is among
        /// <see cref="DkgAttempt.TookPlace"/> and <see cref="DkgAttempt.HadRoom"/> of <paramref name="attempt"/> before that is done.
        /// </summary>
        internal static Func<bool, Task> HoldPlaces(string sessionId, string contractUid, string leaderAddress, List<VBTCValidator> validators, List<VBTCValidator> holdPlaceAt, int threshold, PreSignedLeaderAuth? preSignedAuth, DkgAttempt attempt, string? rekeyOf = null)
        {
            var (over, answers, since) = (new CancellationTokenSource(), new object(), System.Diagnostics.Stopwatch.StartNew());
            var asked = Task.WhenAll(holdPlaceAt.Select(async v =>
            {
                // Asked while the attempt runs, until it takes the start or refuses it for good: a place not renewed in one slow attempt
                // may not be kept any more in the next (FrostSessionStorage.DKG_PLACE_KEPT_SECONDS). One that has no place free takes it
                // within half a minute or not in this attempt (FrostSessionStorage.DKG_FEE_ASKED_SECONDS); one that was not reached, or was
                // too busy to look at the start, at any time.
                for (var again = true; again; )
                {
                    var answer = new DkgAttempt();
                    await BroadcastDKGStart(sessionId, contractUid, leaderAddress, validators.Append(v).ToList(), threshold, preSignedAuth, answer.Failed, rekeyOf, attempt: answer, onlyTo: v, cancel: over.Token);
                    lock (answers)
                    {
                        attempt.TookPlace.UnionWith(answer.TookPlace);
                        attempt.Unanswered.UnionWith(answer.Unanswered);
                        if (answer.Failed.Count == 0) attempt.HadRoom.Add(v.ValidatorAddress);
                    }
                    again = answer.Failed.Count > answer.RefusedStart.Count;
                    if (again) await Task.Delay(HoldPlacesAgainAfter, over.Token);
                }
            }));
            return async finished =>
            {
                var wait = finished ? HoldPlacesAtLeast : HoldPlacesAtLeast - since.Elapsed;
                if (wait > TimeSpan.Zero) await Task.WhenAny(asked, Task.Delay(wait));
                over.Cancel();
                try { await asked; } catch { }
                // Only one that says that it took the start is told so of it: one that refused it, or whose answer was lost, is told of the starts it may
                // have taken in their order, once each (CoordinateDKGCeremony). Told of this one here too, it freed the place of another creation.
                await Task.WhenAll(holdPlaceAt.GroupBy(v => finished && attempt.TookPlace.Contains(v.ValidatorAddress))
                    .Select(some => AbortDkgAttempt(sessionId, leaderAddress, some, preSignedAuth, finished: some.Key, rekeyOf)));
            };
        }

        /// <summary>The part of a key ceremony's Round 2 time a manifest exchange gets before the whole set is posted instead.</summary>
        internal static TimeSpan ManifestShareOfDkgRound2 = TimeSpan.FromSeconds(20); // with the whole set's 90 s, under the session's 120 s without progress

        /// <summary>A Round 2 answer: a few fields, the shares one text as long as a dealer's entry may be.</summary>
        private static readonly VerifiedXCore.Utilities.JsonShape Round2AnswerShape = new(MaxDepth: 4, MaxItems: 64, MaxContainers: 8,
            MaxStringBytes: FrostDkgBlame.MaxDealerEntryLength, ObjectRoot: true);

        /// <summary>Whether a Round 2 answer carries a dealer's shares (what the whole set's answer is judged by below).</summary>
        internal static bool CarriesRound2Shares(string answer)
        {
            try
            {
                var json = VerifiedXCore.Utilities.BoundedJson.Parse(answer, Round2AnswerShape);
                return json["Success"]?.Type == JTokenType.Boolean && json["Success"]!.Value<bool>()
                    && !string.IsNullOrEmpty(VerifiedXCore.Utilities.BoundedJson.TextOf(json["GeneratedShares"], FrostDkgBlame.MaxDealerEntryLength));
            }
            catch { return false; }
        }

        /// <summary>
        /// The members a participant's answer to a manifest names as needed (FrostRound2Delivery.NeedField), of those in
        /// <paramref name="set"/>; empty when it names none or the answer is not read.
        /// </summary>
        internal static List<string> NeededOf(string answer, IReadOnlyDictionary<string, string> set)
        {
            try
            {
                var json = VerifiedXCore.Utilities.BoundedJson.Parse(answer, VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.AnswerShape);
                return json[VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.NeedField] is JArray need
                    ? need.Where(t => t.Type == JTokenType.String).Select(t => t.Value<string>()!).Where(set.ContainsKey).Distinct(StringComparer.Ordinal).ToList()
                    : new List<string>();
            }
            catch { return new List<string>(); }
        }

        /// <summary>
        /// Collect Round 1 commitments from all validators in parallel. Each validator's own commitment is taken only from
        /// that validator: a validator answering with a commitment under another participant's address is ignored (it
        /// could otherwise substitute an honest participant's commitment and make that participant appear to fail).
        /// </summary>
        private static async Task<Dictionary<string, string>> CollectDKGRound1Commitments(
            string sessionId,
            List<VBTCValidator> validators,
            (string Caller, Func<string, string?> Sign)? reader = null,
            HashSet<string>? pullsRound2 = null,
            HashSet<string>? busy = null,
            HashSet<string>? lostPlace = null)
        {
            var commitments = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var noRoom = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            var pulls = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            try
            {
                LogUtility.Log($"[FROST MPC] Collecting Round 1 commitments from {validators.Count} validators (parallel)...",
                    "FrostMPCService.CollectDKGRound1Commitments");

                // Allow time for validators to complete Round 1 generation
                await Task.Delay(2000);

                var tasks = validators.Select(async validator =>
                {
                    var saidBusy = false;
                    try
                    {
                        var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/round1/{sessionId}";
                        var response = await SendRetryingBusy(_httpClient, () => SignedRead(url, VerifiedXCore.Bitcoin.FROST.FrostReadAuth.DkgRound1, sessionId, reader, validator.ValidatorAddress), busy: () => saidBusy = true);
                        if (!response.IsSuccessStatusCode)
                        {
                            if (HadNoRoom(response.StatusCode, started: true)) noRoom[validator.ValidatorAddress] = LostItsPlace(response.StatusCode);
                            return;
                        }

                        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                        if (json["Success"]?.Value<bool>() == true
                            && json["SessionId"]?.Value<string>() == sessionId
                            && json["Commitments"] is JObject commitmentsObj
                            && commitmentsObj[validator.ValidatorAddress]?.Type == JTokenType.String)
                        {
                            var own = commitmentsObj[validator.ValidatorAddress]!.Value<string>();
                            if (!string.IsNullOrEmpty(own))
                            {
                                commitments[validator.ValidatorAddress] = own;
                                // It takes its Round 2 set as a manifest, and serves its own commitment to the others.
                                if (json[VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.CapabilityField]?.Type == JTokenType.Boolean
                                    && json[VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.CapabilityField]!.Value<bool>())
                                    pulls[validator.ValidatorAddress] = true;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogUtility.Log($"[FROST MPC] Failed to collect commitment from {validator.ValidatorAddress}: {ex.Message}",
                            "FrostMPCService.CollectDKGRound1Commitments");
                        if (saidBusy) noRoom[validator.ValidatorAddress] = false;
                    }
                });
                await Task.WhenAll(tasks);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Round 1 collection error: {ex.Message}", "FrostMPCService.CollectDKGRound1Commitments");
            }

            LogUtility.Log($"[FROST MPC] Collected {commitments.Count}/{validators.Count} commitments",
                "FrostMPCService.CollectDKGRound1Commitments");
            if (pullsRound2 != null) foreach (var address in pulls.Keys) pullsRound2.Add(address);
            NoteNoRoom(noRoom, busy, lostPlace);
            return commitments.ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
        }

        /// <summary>
        /// The most a DKG attempt's Round 2 may add to the leader's upload for participants that do not take their set as a
        /// manifest (each is sent the whole set, and its commitment is carried in every other participant's manifest).
        /// </summary>
        internal static long MaxRound2WholeSetUploadBytes = 64L * 1024 * 1024;

        /// <summary>
        /// The participants that do not take their Round 2 set as a manifest beyond what <see cref="MaxRound2WholeSetUploadBytes"/>
        /// holds, in address order. None when no participant takes a manifest (a network on earlier builds, where every one is
        /// sent the whole set as before manifests) or every one does.
        /// </summary>
        internal static List<string> OverRound2UploadBudget(IReadOnlyDictionary<string, string> commitments, IReadOnlySet<string> pullsRound2)
        {
            var notPulling = commitments.Keys.Where(a => !pullsRound2.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var pulling = commitments.Count - notPulling.Count;
            if (notPulling.Count == 0 || pulling == 0) return new List<string>();
            // As sent: each commitment a JSON string under its address (escapes included), in UTF-8.
            static long Sent(string? text) => Encoding.UTF8.GetByteCount(JsonConvert.ToString(text ?? ""));
            long wholeSet = 0;
            foreach (var (address, commitment) in commitments) wholeSet += Sent(address) + Sent(commitment) + 2;
            var over = new List<string>();
            long used = 0;
            foreach (var address in notPulling)
            {
                var cost = wholeSet + (Sent(address) + Sent(commitments[address]) + 2) * pulling;
                if (used + cost <= MaxRound2WholeSetUploadBytes) used += cost;
                else over.Add(address);
            }
            return over;
        }

        /// <summary>
        /// The participants an attempt leaves out for the Round 2 upload budget: those <see cref="OverRound2UploadBudget"/> names,
        /// in its order, but no more than the participation floor can spare (<see cref="SpareForTheFloor"/>), so the budget never
        /// makes a ceremony fail that the whole-set push would complete. The rest are sent the whole set beyond the budget.
        /// </summary>
        internal static List<string> LeftOutForTheUploadBudget(IReadOnlyDictionary<string, string> commitments, IReadOnlySet<string> pullsRound2,
            Func<int, string?>? participantShortfall)
        {
            var over = OverRound2UploadBudget(commitments, pullsRound2);
            return over.Count == 0 ? over : over.Take(SpareForTheFloor(commitments.Count, participantShortfall)).ToList();
        }

        /// <summary>
        /// The participants an attempt leaves out for the Round 2 upload budget (<see cref="LeftOutForTheUploadBudget"/>): none
        /// once the ceremony has brought those back to meet the floor (<paramref name="sendWholeSet"/>), so nobody is left out again.
        /// </summary>
        internal static List<string> LeftOutThisAttempt(IReadOnlyDictionary<string, string> commitments, IReadOnlySet<string> pullsRound2,
            Func<int, string?>? participantShortfall, bool sendWholeSet) =>
            sendWholeSet ? new List<string>() : LeftOutForTheUploadBudget(commitments, pullsRound2, participantShortfall);

        /// <summary>
        /// Those of <paramref name="participants"/> that count for a key ceremony at this node's tip, of the class they were chosen in, as the
        /// others judge it when they are sent a start (<see cref="FrostDkgAttestation.EligibleAtTip"/>). Null when it cannot tell: its chain cannot be
        /// read, or none of them counts there.
        /// </summary>
        private static HashSet<string>? CountingAtTip(List<VBTCValidator> participants)
        {
            try
            {
                var eligible = FrostDkgAttestation.EligibleAtTip().Where(v => v.IsActive).Select(v => (v.ValidatorAddress, v.IsS3C)).ToHashSet();
                var counting = participants.Where(v => eligible.Contains((v.ValidatorAddress, v.IsS3C))).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                return counting.Count > 0 ? counting : null;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[FROST MPC] Who counts for a key ceremony could not be read: {ex.Message}", "FrostMPCService.CountingAtTip");
                return null;
            }
        }

        /// <summary>
        /// How many of <paramref name="count"/> participants can be left out with the rest still meeting the participation floor:
        /// the ceremony's minimum (<see cref="FrostDkgAttestation.MinParticipants"/>) and its own floor, as each attempt is judged.
        /// </summary>
        internal static int SpareForTheFloor(int count, Func<int, string?>? participantShortfall)
        {
            bool Meets(int n) => n >= FrostDkgAttestation.MinParticipants && participantShortfall?.Invoke(n) == null;
            var spare = 0;
            while (spare < count && Meets(count - spare - 1)) spare++;
            return spare;
        }

        /// <summary>
        /// Round 2: each validator generates its shares from all Round 1 commitments, and each recipient is sent the shares
        /// addressed to it. Validators that produce no shares or do not accept theirs are added to <paramref name="failed"/>;
        /// recipients' signed reports of a share that would not open or did not match its sender's commitment are settled by
        /// the share itself (FrostDkgBlame.DisputedShareIsGood; older validators' unsigned reports drop nobody).
        /// </summary>
        internal static async Task CoordinateShareDistribution(
            string sessionId,
            List<VBTCValidator> validators,
            Dictionary<string, string> commitments,
            string leaderAddress,
            PreSignedLeaderAuth? preSignedAuth,
            Dictionary<string, string> failed,
            string? startBodyHash = null,
            IReadOnlyDictionary<string, string>? participantKeys = null,
            HashSet<string>? proven = null,
            IReadOnlySet<string>? pullsRound2 = null,
            HashSet<string>? busy = null,
            (string Caller, Func<string, string?> Sign)? reader = null,
            HashSet<string>? lostPlace = null)
        {
            LogUtility.Log($"[FROST MPC] Coordinating share distribution for {validators.Count} validators (parallel)...",
                "FrostMPCService.CoordinateShareDistribution");

            // Step 1: Send all Round 1 commitments to each validator in parallel and collect their generated Round 2 shares.
            // Uses _ceremonyHttpClient (90s timeout) because FROST crypto with many participants is computationally heavy.
            var commitmentPayload = JsonConvert.SerializeObject(commitments);
            // The leader's key here, or the coordinator a web wallet's owner delegated to (TM-K1), signs each round message.
            string? SignContent(string message) => preSignedAuth == null
                ? VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, message)
                : preSignedAuth.Coordinator?.Sign(message); // a delegated web wallet's ceremony, at any height
            var round2Signature = SignContent(FrostDkgLeaderAuth.ContentMessage("ROUND2", sessionId, commitmentPayload));
            // To participants that take one, a manifest (FrostRound2Delivery): the commitments of members that serve none
            // themselves are carried in it, every other one is pulled from its origin. Made and signed once, when needed.
            var carriedByLeader = commitments.Keys.Where(a => pullsRound2 == null || !pullsRound2.Contains(a)).ToList();
            var sharedManifest = new Lazy<(string Body, string? Signature)>(() =>
            {
                var manifest = VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.Build(commitments, carriedByLeader);
                return (manifest, SignContent(FrostDkgLeaderAuth.ContentMessage(VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.ManifestTag, sessionId, manifest)));
            }, LazyThreadSafetyMode.ExecutionAndPublication);
            var allGeneratedShares = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var generationFailures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var noRoom = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

            var round2Tasks = validators.Select(async validator =>
            {
                var saidBusy = false;
                try
                {
                    var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/round2/{sessionId}";
                    HttpRequestMessage Make(string body, string? signature, bool manifest)
                    {
                        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                        if (signature != null) request.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.ContentSignatureHeader, signature);
                        if (manifest) request.Headers.TryAddWithoutValidation(VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.FormHeader, VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.ManifestForm);
                        // A large set is signed for this validator in headers too, signed afresh for each try, so it is found
                        // signed before it is read (FrostCeremonyPostAuth).
                        VerifiedXCore.Bitcoin.FROST.FrostCeremonyPostAuth.Add(request, VerifiedXCore.Bitcoin.FROST.FrostCeremonyPostAuth.Round2Step, sessionId,
                            validator.ValidatorAddress, Encoding.UTF8.GetByteCount(body), SignContent);
                        return request;
                    }
                    HttpResponseMessage? response = null;
                    string? responseBody = null;
                    if (pullsRound2 != null && pullsRound2.Contains(validator.ValidatorAddress))
                    {
                        // A manifest: the hashes, with only the commitments of members that serve none themselves; then,
                        // once, also those this participant could not get from their origins. Within its own part of the
                        // time. Unless it ends in shares, the whole set is posted below, as before manifests: a participant
                        // is judged only by its answer to the whole set, never by how the manifest exchange went (its
                        // origins, a refusal, an error, the time running out). One that made its shares from the manifest
                        // meanwhile answers the whole set with them (Round 2 is made once).
                        try
                        {
                            using var manifestBudget = new CancellationTokenSource(ManifestShareOfDkgRound2);
                            var (manifest, manifestSignature) = sharedManifest.Value;
                            response = await SendRetryingBusy(_ceremonyHttpClient, () => Make(manifest, manifestSignature, true), cancel: manifestBudget.Token);
                            if (response.StatusCode == System.Net.HttpStatusCode.Conflict
                                && NeededOf(await response.Content.ReadAsStringAsync(manifestBudget.Token), commitments) is { Count: > 0 } needed)
                            {
                                var again = VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.Build(commitments, carriedByLeader.Concat(needed));
                                var againSignature = SignContent(FrostDkgLeaderAuth.ContentMessage(VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.ManifestTag, sessionId, again));
                                response = await SendRetryingBusy(_ceremonyHttpClient, () => Make(again, againSignature, true), cancel: manifestBudget.Token);
                            }
                            responseBody = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(manifestBudget.Token) : null;
                        }
                        catch (OperationCanceledException) { responseBody = null; }
                        catch (HttpRequestException) { responseBody = null; }
                        if (responseBody == null || !CarriesRound2Shares(responseBody)) response = null;
                    }
                    if (response == null)
                    {
                        // Asked again on a reset or a "busy" answer (its memory budget, or the session's lock, held a moment).
                        response = await SendRetryingBusy(_ceremonyHttpClient, () => Make(commitmentPayload, round2Signature, false), busy: () => saidBusy = true);
                        responseBody = await response.Content.ReadAsStringAsync();
                    }
                    responseBody ??= await response.Content.ReadAsStringAsync();
                    if (!response.IsSuccessStatusCode)
                    {
                        LogUtility.Log($"[FROST MPC] DKG Round 2 REJECTED by {validator.ValidatorAddress}: HTTP {(int)response.StatusCode} — {responseBody}",
                            "FrostMPCService.CoordinateShareDistribution");
                        generationFailures[validator.ValidatorAddress] = $"did not generate Round 2 shares (HTTP {(int)response.StatusCode})";
                        if (HadNoRoom(response.StatusCode, started: true)) noRoom[validator.ValidatorAddress] = LostItsPlace(response.StatusCode);
                        return;
                    }
                    var json = JObject.Parse(responseBody);
                    // A dealer's shares are one text; a list sent in their place is written out no further than an entry
                    // a recipient opens, and is refused by each recipient as longer than that.
                    var sharesData = json["Success"]?.Value<bool>() == true ? VerifiedXCore.Utilities.BoundedJson.TextOf(json["GeneratedShares"], FrostDkgBlame.MaxDealerEntryLength) : null;
                    if (string.IsNullOrEmpty(sharesData))
                    {
                        generationFailures[validator.ValidatorAddress] = "did not generate Round 2 shares";
                        return;
                    }
                    allGeneratedShares[validator.ValidatorAddress] = sharesData;
                    LogUtility.Log($"[FROST MPC] Collected Round 2 shares from {validator.ValidatorAddress}",
                        "FrostMPCService.CoordinateShareDistribution");
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[FROST MPC] Failed to collect Round 2 shares from {validator.ValidatorAddress}: {ex.Message}",
                        "FrostMPCService.CoordinateShareDistribution");
                    generationFailures[validator.ValidatorAddress] = "did not answer Round 2";
                    if (ex is HttpRequestException && await HoldsItNoMore(sessionId, validator, reader)) noRoom[validator.ValidatorAddress] = true;
                    else if (saidBusy) noRoom[validator.ValidatorAddress] = false; // busy to the end of its time: its session held by others' requests
                }
            });
            await Task.WhenAll(round2Tasks);

            // Each dealer's output in the form every recipient takes: one sealed package per other participant, each
            // within the recipient's size limit. One that is not failed every recipient's batch with no report, and the
            // recipients were dropped instead of the dealer (fifth review, round 13).
            var participantIds = FrostStartup.BuildAddressToIdentifierMap(validators.Select(v => v.ValidatorAddress).ToList());
            foreach (var (dealer, shares) in allGeneratedShares)
            {
                var others = participantIds.Where(kv => kv.Key != dealer).Select(kv => kv.Value).ToList();
                var refusal = Round2OutputRefusal(shares, others);
                if (refusal != null) { generationFailures[dealer] = refusal; proven?.Add(dealer); }
            }

            if (!generationFailures.IsEmpty)
            {
                foreach (var (address, reason) in generationFailures) failed[address] = reason;
                NoteNoRoom(noRoom, busy, lostPlace);
                return;
            }
            LogUtility.Log($"[FROST MPC] Collected Round 2 shares from {allGeneratedShares.Count}/{validators.Count} validators. Redistributing...",
                "FrostMPCService.CoordinateShareDistribution");

            // Step 2: deliver to each validator the shares addressed to it.
            // Use the same leaderAddress that was used in the DKG start so validators accept the request
            // (they check leaderAddr == session.LeaderAddress). When preSignedAuth is provided (web wallet flow),
            // use the pre-signed signature.
            long timestamp;
            string leaderSignature;
            if (preSignedAuth != null && !string.IsNullOrEmpty(preSignedAuth.ShareDistributionSignature) && preSignedAuth.ShareDistributionTimestamp.HasValue)
            {
                timestamp = preSignedAuth.ShareDistributionTimestamp.Value;
                leaderSignature = preSignedAuth.ShareDistributionSignature;
                LogUtility.Log($"[FROST MPC] Using pre-signed leader auth for share distribution (web wallet flow)",
                    "FrostMPCService.CoordinateShareDistribution");
            }
            else
            {
                timestamp = TimeUtil.GetTime();
                var leaderMessage = $"{sessionId}.{leaderAddress}.{timestamp}";
                leaderSignature = VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, leaderMessage);
            }

            // Each validator gets only the shares addressed to it. Sending every validator all n×(n-1) shares made the
            // upload grow with n³: ~10 MB per validator and ~1.6 GB in total at 162 validators, so every request hit
            // the 90 s timeout and mainnet DKG never got past Round 2.
            var sharesByRecipient = SharesForEachRecipient(validators.Select(v => v.ValidatorAddress).ToList(), allGeneratedShares);

            var participantSet = validators.Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var deliveryFailures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var accusations = new System.Collections.Concurrent.ConcurrentBag<(string Accuser, string Accused, string? Signature)>();
            var distributeTasks = validators.Select(async validator =>
            {
                var saidBusy = false;
                try
                {
                    var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/shares/{sessionId}";
                    var redistributePayload = JsonConvert.SerializeObject(new
                    {
                        LeaderAddress = leaderAddress,
                        Timestamp = timestamp,
                        LeaderSignature = leaderSignature,
                        // Named in the signed body: a participant replayed its own batch to others, who reported every
                        // dealer and refused the leader's real batch (fifth review, round 15).
                        Recipient = validator.ValidatorAddress,
                        AllGeneratedShares = sharesByRecipient[validator.ValidatorAddress]
                    });
                    var sharesSignature = SignContent(FrostDkgLeaderAuth.ContentMessage("SHARES", sessionId, redistributePayload));
                    var response = await SendRetryingBusy(_ceremonyHttpClient, () =>
                    {
                        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(redistributePayload, Encoding.UTF8, "application/json") };
                        if (sharesSignature != null) request.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.ContentSignatureHeader, sharesSignature);
                        VerifiedXCore.Bitcoin.FROST.FrostCeremonyPostAuth.Add(request, VerifiedXCore.Bitcoin.FROST.FrostCeremonyPostAuth.SharesStep, sessionId,
                            validator.ValidatorAddress, Encoding.UTF8.GetByteCount(redistributePayload), SignContent);
                        return request;
                    }, busy: () => saidBusy = true);
                    if (!response.IsSuccessStatusCode)
                    {
                        deliveryFailures[validator.ValidatorAddress] = $"did not accept its Round 2 shares (HTTP {(int)response.StatusCode})";
                        if (HadNoRoom(response.StatusCode, started: true)) noRoom[validator.ValidatorAddress] = LostItsPlace(response.StatusCode);
                        return;
                    }
                    try
                    {
                        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                        var signatures = json["AccusationSignatures"] as JObject;
                        if (json["Accusations"] is JObject reported)
                            foreach (var p in reported.Properties())
                                if (participantSet.Contains(p.Name))
                                {
                                    var signature = signatures?[p.Name]?.Type == JTokenType.String ? (string?)signatures[p.Name] : null;
                                    accusations.Add((validator.ValidatorAddress, p.Name, signature));
                                    LogUtility.Log($"[FROST MPC] {validator.ValidatorAddress} reports the share from {p.Name}: {VerifiedXCore.Utilities.BoundedJson.TextOf(p.Value, VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.ReferenceBytes)}",
                                        "FrostMPCService.CoordinateShareDistribution");
                                }
                    }
                    catch { /* an older validator's answer: no reports */ }
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[FROST MPC] Failed to distribute shares to {validator.ValidatorAddress}: {ex.Message}",
                        "FrostMPCService.CoordinateShareDistribution");
                    deliveryFailures[validator.ValidatorAddress] = "did not answer the share delivery";
                    if (ex is HttpRequestException && await HoldsItNoMore(sessionId, validator, reader)) noRoom[validator.ValidatorAddress] = true;
                    else if (saidBusy) noRoom[validator.ValidatorAddress] = false; // busy to the end of its time: its session held by others' requests
                }
            });
            await Task.WhenAll(distributeTasks);

            LogUtility.Log($"[FROST MPC] Share redistribution complete: {validators.Count - deliveryFailures.Count}/{validators.Count} validators received shares" +
                (accusations.IsEmpty ? "" : $", {accusations.Count} share report(s)"), "FrostMPCService.CoordinateShareDistribution");

            foreach (var (address, reason) in deliveryFailures) failed[address] = reason;
            NoteNoRoom(noRoom, busy, lostPlace);

            // Each signed report is settled by the share itself (FrostDkgBlame.DisputedShareIsGood): its dealer reveals the
            // key it sealed it with, and whoever was wrong is dropped. A report without a valid signature drops nobody
            // (its sender then simply does not finish). Weighing reports by count let two colluding validators name one
            // honest validator and have only it dropped, attempt after attempt (fourth review, round 9).
            var idByAddress = FrostStartup.BuildAddressToIdentifierMap(validators.Select(v => v.ValidatorAddress).ToList());
            var byAddress = validators.ToDictionary(v => v.ValidatorAddress, StringComparer.Ordinal);
            var disputes = accusations
                .Where(a => !string.IsNullOrEmpty(a.Signature) && a.Accuser != a.Accused
                    && VerifiedXCore.Services.SignatureService.VerifySignature(a.Accuser, FrostDkgBlame.AccusationMessage(sessionId, startBodyHash, a.Accuser, a.Accused,
                        commitments.TryGetValue(a.Accuser, out var accuserCommitment) ? accuserCommitment : null,
                        commitments.TryGetValue(a.Accused, out var accusedCommitment) ? accusedCommitment : null), a.Signature!))
                .GroupBy(a => (a.Accuser, a.Accused)).Select(g => g.First()).ToList();
            foreach (var unsigned in accusations.Where(a => !disputes.Any(d => d.Accuser == a.Accuser && d.Accused == a.Accused)))
                LogUtility.Log($"[FROST MPC] Report by {unsigned.Accuser} against {unsigned.Accused} carries no valid signature; nobody is dropped for it.", "FrostMPCService.CoordinateShareDistribution");
            var verdicts = await Task.WhenAll(disputes.Select(async d =>
            {
                var good = false;
                try
                {
                    string? sealedShare = null;
                    if (sharesByRecipient.TryGetValue(d.Accuser, out var batch) && batch.TryGetValue(d.Accused, out var dealerMap) && idByAddress.TryGetValue(d.Accuser, out var accuserId)
                        && dealerMap.Length <= FrostDkgBlame.MaxDealerEntryLength) // a recipient refuses a longer entry unopened: the dealer's doing (round 12)
                    {
                        try { sealedShare = VerifiedXCore.Utilities.BoundedJson.TextOf(JObject.Parse(dealerMap)[accuserId], dealerMap.Length); } catch { }
                        var url = $"http://{byAddress[d.Accused].IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/reveal/{sessionId}";
                        var body = JsonConvert.SerializeObject(new { Accuser = d.Accuser, Signature = d.Signature });
                        string? ephemeral = null;
                        try
                        {
                            // Asked again on a reset or a "busy" answer: one lost request settled the report against the dealer.
                            var response = await SendRetryingBusy(_ceremonyHttpClient, () => new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
                            ephemeral = response.IsSuccessStatusCode ? VerifiedXCore.Utilities.BoundedJson.TextOf(JObject.Parse(await response.Content.ReadAsStringAsync())["EphemeralKey"], VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.ReferenceBytes) : null;
                        }
                        catch (Exception ex) { LogUtility.Log($"[FROST MPC] {d.Accused} did not reveal for the report by {d.Accuser}: {ex.Message}", "FrostMPCService.CoordinateShareDistribution"); }
                        if (ephemeral == null) return (d.Accuser, d.Accused, Good: false, Settled: false);
                        commitments.TryGetValue(d.Accused, out var dealerCommitment);
                        good = FrostDkgBlame.DisputedShareIsGood(sealedShare, ephemeral, (participantKeys != null && participantKeys.TryGetValue(d.Accuser, out var accuserKey) ? accuserKey : FrostShareCrypto.VerifiedPublicKey(d.Accuser)), sessionId, accuserId, dealerCommitment);
                    }
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[FROST MPC] Settling the report by {d.Accuser} against {d.Accused}: {ex.Message}", "FrostMPCService.CoordinateShareDistribution");
                }
                return (d.Accuser, d.Accused, Good: good, Settled: true);
            }));
            ApplyDisputeVerdicts(verdicts, failed, proven);
        }

        /// <summary>
        /// The verdicts on a ceremony's share reports. A report settled by the share drops the side the share shows at
        /// fault, and that fault is proven (remembered across ceremonies). One the dealer gave no key for, after being
        /// asked again, is not settled: the dealer sits out this attempt and is not remembered (one lost request used to
        /// remember an honest dealer for six hours), and the reporter stays.
        /// </summary>
        internal static void ApplyDisputeVerdicts(IEnumerable<(string Accuser, string Accused, bool Good, bool Settled)> verdicts, Dictionary<string, string> failed, HashSet<string>? proven)
        {
            foreach (var (accuser, accused, good, settled) in verdicts)
            {
                if (!settled)
                {
                    // Only the dealer that gave no key sits out the attempt (not remembered): a dealer sending bad shares to
                    // many honest recipients and withholding every key would otherwise take each of them out with it.
                    failed.TryAdd(accused, $"did not reveal its share for the report by {accuser} (not settled)");
                    continue;
                }
                var shown = good ? accuser : accused;
                failed.TryAdd(shown, good ? $"reported a good share from {accused} as bad (shown by the share)"
                    : $"sent {accuser} a share that would not open or did not match its commitment (shown by the share)");
                proven?.Add(shown);
            }
        }

        /// <summary>
        /// The Round 2 share batch for each participant: per sender, only the one package addressed to that participant
        /// ({ sender: "{ identifier: sealedPackage }" }), in the shape the validators' /frost/dkg/shares handler already
        /// reads (it parses each sender's map and looks up its own identifier), so validators need no upgrade.
        /// Identifiers come from the sorted participant list, as the validators derive them. A sender whose map cannot be
        /// read, or lacks the participant's identifier, is passed through whole (the previous behaviour).
        /// </summary>
        internal static Dictionary<string, Dictionary<string, string>> SharesForEachRecipient(
            List<string> participantAddresses, IReadOnlyDictionary<string, string> generatedSharesBySender)
        {
            var idByAddress = FrostStartup.BuildAddressToIdentifierMap(participantAddresses);
            var parsed = new Dictionary<string, JObject?>();
            foreach (var (sender, shares) in generatedSharesBySender)
            {
                try { parsed[sender] = JObject.Parse(shares); }
                catch { parsed[sender] = null; }
            }

            var result = new Dictionary<string, Dictionary<string, string>>();
            foreach (var recipient in participantAddresses)
            {
                var batch = new Dictionary<string, string>();
                idByAddress.TryGetValue(recipient, out var recipientId);
                foreach (var (sender, shares) in generatedSharesBySender)
                {
                    if (sender == recipient)
                        continue;
                    var token = recipientId == null ? null : parsed[sender]?[recipientId];
                    batch[sender] = token == null
                        ? shares
                        : new JObject { [recipientId!] = token }.ToString(Formatting.None);
                }
                result[recipient] = batch;
            }
            return result;
        }

        /// <summary>
        /// Collect each participant's DKG result. The result needs every participant to have finished with the same group
        /// key and to have returned a valid attestation (NEW-26 consensus); participants that did not finish, report a
        /// different key than the majority, or attest invalidly are added to <paramref name="failed"/> and no result is
        /// returned. The Taproot address must be the group key's (FrostDkgAttestation.DeriveTaprootAddress).
        ///
        /// Where the vault's creation must show that its participants hold the key (<paramref name="requirePossession"/>:
        /// FrostDkgAttestation.PossessionRequiredAtTip), each participant's possession proof is checked as it is collected,
        /// the way block validation will check it: a participant that returned none, one that does not verify for this
        /// vault, or one for another constant term than its own Round 1 commitment's is added to
        /// <paramref name="failed"/>. Stored unchecked, one such proof failed the vault's creation with nobody named.
        /// </summary>
        internal static async Task<FrostDKGResult?> AggregateDKGResult(
            string sessionId,
            string contractUid,
            List<VBTCValidator> validators,
            int threshold,
            string leaderAddress,
            Dictionary<string, string> failed,
            string? rekeyOf = null,
            bool requirePossession = false,
            IReadOnlyDictionary<string, string>? round1Commitments = null,
            (string Caller, Func<string, string?> Sign)? reader = null,
            HashSet<string>? proven = null,
            HashSet<string>? busy = null,
            HashSet<string>? lostPlace = null)
        {
            LogUtility.Log($"[FROST MPC] Collecting DKG results from {validators.Count} validators...", "FrostMPCService.AggregateDKGResult");

            var results = new System.Collections.Concurrent.ConcurrentDictionary<string, (string Gpk, string Address, FrostDkgAttestation.Attestation? Attestation, string? KeyPackageHash)>(StringComparer.Ordinal);
            var possession = new System.Collections.Concurrent.ConcurrentDictionary<string, FrostDkgAttestation.Round1Proof>(StringComparer.Ordinal);
            var noRoom = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            var resultTasks = validators.Select(async validator =>
            {
                var saidBusy = false;
                try
                {
                    var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/dkg/result/{sessionId}";
                    var asReader = reader ?? ReadSigner(leaderAddress, null);
                    var response = await SendRetryingBusy(_httpClient, () => SignedRead(url, VerifiedXCore.Bitcoin.FROST.FrostReadAuth.DkgResult, sessionId, asReader, validator.ValidatorAddress), busy: () => saidBusy = true);
                    if (!response.IsSuccessStatusCode)
                    {
                        if (HadNoRoom(response.StatusCode, started: true)) noRoom[validator.ValidatorAddress] = LostItsPlace(response.StatusCode);
                        return;
                    }
                    var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                    if (json["Success"]?.Value<bool>() != true || json["IsCompleted"]?.Value<bool>() != true)
                        return;
                    var gpk = json["GroupPublicKey"]?.Value<string>();
                    var addr = json["TaprootAddress"]?.Value<string>();
                    FrostDkgAttestation.Attestation? attestation = null;
                    try { attestation = json["Attestation"]?.Type == JTokenType.Object ? json["Attestation"]!.ToObject<FrostDkgAttestation.Attestation>() : null; } catch { }
                    var keyPackageHash = json["PublicKeyPackageHash"]?.Type == JTokenType.String ? json["PublicKeyPackageHash"]!.Value<string>() : null;
                    if (!string.IsNullOrEmpty(gpk) && !string.IsNullOrEmpty(addr))
                        results[validator.ValidatorAddress] = (gpk, addr, attestation, keyPackageHash);
                    try
                    {
                        if (json["Possession"]?.Type == JTokenType.Object && json["Possession"]!.ToObject<FrostDkgAttestation.Round1Proof>() is { } held)
                            possession[validator.ValidatorAddress] = held;
                    }
                    catch { }
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"[FROST MPC] Failed to collect DKG result from {validator.ValidatorAddress}: {ex.Message}",
                        "FrostMPCService.AggregateDKGResult");
                    if (saidBusy) noRoom[validator.ValidatorAddress] = false;
                }
            });
            await Task.WhenAll(resultTasks);

            foreach (var v in validators.Where(v => !results.ContainsKey(v.ValidatorAddress)))
                failed[v.ValidatorAddress] = "did not finish the key ceremony";
            NoteNoRoom(noRoom, busy, lostPlace);
            if (results.IsEmpty)
                return null;

            // The key the majority finished with, and the public key package: a participant reporting another key, or
            // another package (it was given other commitments than the rest), is dropped. Every attestation signs the
            // package's hash, so a proof only stands if all participants finished with the same one.
            var majority = results.GroupBy(r => (r.Value.Gpk, r.Value.Address, r.Value.KeyPackageHash)).OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key.KeyPackageHash ?? "", StringComparer.Ordinal).First();
            var groupPublicKey = majority.Key.Gpk;
            var taprootAddress = majority.Key.Address;
            var keyPackageHashOfAll = majority.Key.KeyPackageHash;
            foreach (var r in results.Where(r => r.Value.Gpk != groupPublicKey || r.Value.Address != taprootAddress))
            {
                failed[r.Key] = "reported a different group key";
                proven?.Add(r.Key);
            }
            foreach (var r in results.Where(r => !failed.ContainsKey(r.Key) && r.Value.KeyPackageHash != keyPackageHashOfAll))
                failed[r.Key] = "finished with a different public key package (it was given other commitments)";

            // A possession proof is judged per participant, against the key the majority finished with. Where the
            // creation needs none, a proof that does not hold is left out, as a missing one is.
            foreach (var v in validators.Where(v => !failed.ContainsKey(v.ValidatorAddress)))
            {
                var refusal = PossessionProofRefusal(possession.TryGetValue(v.ValidatorAddress, out var held) ? held : null, contractUid, leaderAddress, groupPublicKey,
                    round1Commitments != null && round1Commitments.TryGetValue(v.ValidatorAddress, out var commitment) ? commitment : null);
                if (refusal == null) continue;
                possession.TryRemove(v.ValidatorAddress, out _);
                if (requirePossession) { failed[v.ValidatorAddress] = refusal; proven?.Add(v.ValidatorAddress); }
            }

            // NEW-26: the address must be the group key's Taproot address (consensus derives it the same way).
            try
            {
                if (VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(taprootAddress, Globals.BTCNetwork) is not TaprootAddress
                    || FrostDkgAttestation.DeriveTaprootAddress(groupPublicKey, FrostDkgAttestation.ConsensusNetwork) != taprootAddress)
                {
                    ErrorLogUtility.LogError($"FROST DKG: address {taprootAddress} is not the Taproot address of the group key", "FrostMPCService.AggregateDKGResult");
                    return null;
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"FROST DKG: Invalid Taproot address '{taprootAddress}': {ex.Message}", "FrostMPCService.AggregateDKGResult");
                return null;
            }

            // NEW-26 (follow-up): participants, threshold and owner are the ceremony's own (the validators sign them from
            // their sessions); consensus requires one valid attestation from every participant, by that participant.
            var participants = FrostDkgAttestation.Canonical(validators.Select(v => v.ValidatorAddress));
            var signingThreshold = FrostDkgAttestation.CeremonyThreshold(participants.Count, threshold, rekeyOf);
            var attestations = new List<FrostDkgAttestation.Attestation>();
            foreach (var r in results.Where(r => !failed.ContainsKey(r.Key)))
            {
                var a = r.Value.Attestation;
                if (a != null && a.ValidatorAddress == r.Key
                    && FrostDkgAttestation.Verify(a, contractUid, groupPublicKey, taprootAddress, leaderAddress, signingThreshold, participants, rekeyOf, keyPackageHashOfAll))
                    attestations.Add(a);
                else
                {
                    failed[r.Key] = "did not return a valid attestation";
                    if (a != null) proven?.Add(r.Key); // one it signed that does not hold; none at all may be a lost answer
                }
            }
            LogUtility.Log($"[FROST MPC] DKG attested by {attestations.Count}/{validators.Count} validators for contract {contractUid}",
                "FrostMPCService.AggregateDKGResult");
            if (failed.Count > 0)
                return null;

            // A creation's proof carries each participant's Round 1 constant term signed for this vault: that its
            // participants hold the key (consensus asks it of an S3C vault; rounds 11-12), and so does an S3C vault's move.
            // A public re-key's proof carries none.
            var round1Proofs = (rekeyOf == null || requirePossession) && participants.All(p => possession.ContainsKey(p))
                ? participants.ToDictionary(p => p, p => possession[p], StringComparer.Ordinal) : null;
            // Every proof holds on its own; together they must be the group key's, as block validation will ask.
            if (requirePossession && FrostDkgAttestation.KeyPossessionRefusal(new FrostDkgAttestation.Proof { Round1Proofs = round1Proofs }, participants, groupPublicKey, contractUid, leaderAddress) is { } possessionRefusal)
            {
                ErrorLogUtility.LogError($"FROST DKG: the participants' possession proofs for {contractUid} do not stand together: {possessionRefusal}", "FrostMPCService.AggregateDKGResult");
                return null;
            }
            var dkgProof = FrostDkgAttestation.BuildProof(contractUid, groupPublicKey, taprootAddress, leaderAddress, signingThreshold, participants, attestations, keyPackageHashOfAll, round1Proofs);
            LogUtility.Log($"[FROST MPC] DKG aggregation complete. GroupPubKey: {groupPublicKey.Substring(0, 16)}..., Address: {taprootAddress}",
                "FrostMPCService.AggregateDKGResult");

            return new FrostDKGResult
            {
                SessionId = sessionId,
                SmartContractUID = contractUid,
                GroupPublicKey = groupPublicKey,
                TaprootAddress = taprootAddress,
                DKGProof = dkgProof ?? string.Empty,
                CompletionTimestamp = TimeUtil.GetTime(),
                ParticipantAddresses = validators.Select(v => v.ValidatorAddress).ToList(),
                Threshold = threshold
            };
        }

        /// <summary>
        /// Why one participant's possession proof does not stand for this vault, or null: it is there, its signature is its
        /// constant term's over this vault's possession message, and the term is the first coefficient of the Round 1
        /// commitment the participant gave this ceremony (when the coordinator holds it).
        /// </summary>
        internal static string? PossessionProofRefusal(FrostDkgAttestation.Round1Proof? proof, string contractUid, string owner, string groupPublicKey, string? round1Commitment)
        {
            if (proof == null)
                return "returned no proof that it holds its part of the key";
            if (!FrostDkgAttestation.PossessionProofHolds(proof, contractUid, owner, groupPublicKey))
                return "returned a proof of holding its part of the key that does not verify for this vault";
            if (round1Commitment == null) return null;
            string? term = null;
            // The commitment is a participant's own text: read within the bounds a package is held to.
            try { term = (VerifiedXCore.Utilities.BoundedJson.Parse(round1Commitment, FrostRequestBodyLimits.PackageShape)["commitment"] as JArray)?[0]?.Value<string>(); } catch { }
            return string.Equals(term, proof.ConstantTerm, StringComparison.OrdinalIgnoreCase) ? null
                : "returned a proof of holding a key part that is not the one its Round 1 commitment names";
        }

        #endregion

        #region Signing Ceremony - Withdrawal Transaction Signing

        /// <summary>
        /// Coordinate a FROST 2-round signing ceremony for a Bitcoin withdrawal transaction
        /// Returns the aggregated Schnorr signature
        /// </summary>
        /// <param name="messageHash">Bitcoin transaction sighash (BIP 341)</param>
        /// <param name="scUID">Smart contract UID</param>
        /// <param name="validators">List of active validators to participate</param>
        /// <param name="threshold">Required threshold percentage</param>
        /// <param name="inputIndex">Which transaction input this ceremony signs (multi-input withdrawals run one ceremony per input)</param>
        /// <returns>A FrostCeremonyOutcome — Result is set on success; on failure FailureCode/Detail/counts identify the exact cause</returns>
        public static async Task<FrostCeremonyOutcome> CoordinateSigningCeremony(
            string messageHash,
            string scUID,
            List<VBTCValidator> validators,
            int threshold,
            string? ceremonyId = null,
            string? coordinatorAddress = null,
            string? withdrawalRequestHash = null,
            PreSignedLeaderAuth? preSignedAuth = null,
            int inputIndex = 0,
            FrostSigningTxContext? txContext = null)
        {
            var slow = new List<string>();
            var unreadable = new List<string>();
            var late = new System.Collections.Concurrent.ConcurrentBag<string>();
            var outcome = await CoordinateSigningCeremony(messageHash, scUID, validators, threshold, ceremonyId, coordinatorAddress, withdrawalRequestHash, preSignedAuth, inputIndex, txContext, slow, unreadable, late);
            outcome.SlowHolders = slow.Distinct(StringComparer.Ordinal).ToList();
            outcome.LateHolders = late.Distinct(StringComparer.Ordinal).Where(a => !outcome.SlowHolders.Contains(a)).ToList();
            outcome.UnreadableCommitmentHolders = unreadable.Distinct(StringComparer.Ordinal).ToList();
            return outcome;
        }

        /// <summary>Where a holder ranks for Round 2 in a session: by the session id and its address, the same on every look.</summary>
        internal static string SigningRank(string sessionId, string address) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sessionId + "|" + address)));

        /// <summary>
        /// How many holders' answers let a phase go on without waiting for the rest. For a key the chain holds a row
        /// for: the ceremony's count, and never fewer than the key signs with (a share set smaller than that cannot be
        /// aggregated). For any other key every holder asked is waited for, as before.
        /// </summary>
        internal static int EnoughToGoOn(string scUID, int asked, int requiredCount)
        {
            var key = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID);
            return key == null ? asked : Math.Min(asked, Math.Max(requiredCount, VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MinSigners(key)));
        }

        /// <summary>
        /// How many holders a ceremony needs in every phase. For a key the chain holds a row for: as many as the key
        /// signs with, whatever share of the holders asked the ceremony was given (fewer cannot sign, and the others
        /// are not needed). For any other key, and for a row that names no such number, the given share of the holders
        /// asked, as before.
        /// </summary>
        internal static int RequiredCount(string scUID, int asked, int threshold)
        {
            var key = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID);
            var signsWith = key == null ? 0 : VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MinSigners(key);
            return signsWith > 0 ? signsWith : GetRequiredValidatorCount(asked, threshold);
        }

        private static async Task<FrostCeremonyOutcome> CoordinateSigningCeremony(
            string messageHash,
            string scUID,
            List<VBTCValidator> validators,
            int threshold,
            string? ceremonyId,
            string? coordinatorAddress,
            string? withdrawalRequestHash,
            PreSignedLeaderAuth? preSignedAuth,
            int inputIndex,
            FrostSigningTxContext? txContext,
            List<string> slow,
            List<string> unreadableSoFar,
            System.Collections.Concurrent.ConcurrentBag<string>? late = null)
        {
            if (!FrostLibraryGate.Ready)
                return new FrostCeremonyOutcome { FailureCode = FrostCeremonyFailureCode.LibraryUnavailable, Detail = FrostLibraryGate.Unavailable, InputIndex = inputIndex };

            // Reuse the pre-signed session ID if provided (web wallet flow), otherwise generate a new one.
            // The pre-signed signatures embed this session ID in the message, so it MUST match.
            var sessionId = !string.IsNullOrEmpty(preSignedAuth?.SessionId) ? preSignedAuth.SessionId : Guid.NewGuid().ToString();
            long abortTimestamp = 0;
            string abortSignature = string.Empty;
            string abortLeader = string.Empty;
            bool startBroadcast = false;

            // Fire-and-forget abort so validators drop the dead session and start their retry
            // cooldown instead of leaving state dangling until TTLs expire.
            void AbortCeremony()
            {
                if (startBroadcast && !string.IsNullOrEmpty(abortSignature))
                    _ = BroadcastSigningAbort(sessionId, abortLeader, abortTimestamp, abortSignature, validators);
            }

            try
            {
                // Use provided coordinator address, fall back to validator address, then the address this node holds
                // the key's share under (a holder that has stopped validating has no validator address), then first validator
                // Note: Globals.ValidatorAddress is "" (not null) for non-validators, so ?? won't fall through
                var leaderAddress = !string.IsNullOrEmpty(coordinatorAddress) ? coordinatorAddress
                    : !string.IsNullOrEmpty(Globals.ValidatorAddress) ? Globals.ValidatorAddress
                    : FrostHolderIdentity.For(scUID, FrostDkgGuard.ResolveOnChainGroupPublicKey(scUID)) ?? validators.First().ValidatorAddress;

                var requiredCount = RequiredCount(scUID, validators.Count, threshold);

                // Fewer holders than the key signs with cannot sign, whatever share of them the ceremony was given:
                // nothing is sent, so no holder opens a session or makes a nonce for a ceremony that cannot end.
                if (validators.Count < requiredCount)
                {
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=start — not started: {validators.Count} holder(s) to ask, {requiredCount} required", "FrostMPCService.CoordinateSigningCeremony");
                    return FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.StartInsufficientResponses, sessionId,
                        "fewer holders can be asked than the key signs with", 0, requiredCount, validators.Count, null, inputIndex);
                }

                LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=start — starting ceremony. Validators: {validators.Count}, required: {requiredCount}, PreSignedSession: {preSignedAuth?.SessionId != null}", "FrostMPCService.CoordinateSigningCeremony");

                // Phase 1: Broadcast signing start
                var cancel = RunDeadline.Value;
                var enough = EnoughToGoOn(scUID, validators.Count, requiredCount);
                var (startCount, startFailures, startTimestamp, startSignature, started) = await BroadcastSigningStart(sessionId, messageHash, scUID, leaderAddress, validators, threshold, ceremonyId, withdrawalRequestHash, preSignedAuth, inputIndex, txContext, enough, cancel, late);
                abortTimestamp = startTimestamp;
                abortSignature = startSignature;
                abortLeader = leaderAddress;
                startBroadcast = startCount > 0;

                // A holder handed back this very input signed (an earlier leader's run): it is used, and the session ends.
                if (txContext != null && FrostSignatureStore.TryGet(txContext.GroupKey, messageHash, out var handed)
                    && FrostKeptSignatures.Rebuild(txContext.UnsignedTxHex, txContext.Prevouts) is { } built
                    && FrostKeptSignatures.Signs(built.Tx, built.Spent, inputIndex, handed))
                {
                    AbortCeremony();
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=start — signed before, handed back by a holder", "FrostMPCService.CoordinateSigningCeremony");
                    return FrostCeremonyOutcome.Ok(new FrostSigningResult
                    {
                        SessionId = sessionId, MessageHash = messageHash, SchnorrSignature = handed, SignatureValid = true,
                        CompletionTimestamp = TimeUtil.GetTime(), SignerAddresses = new List<string>(), Threshold = threshold,
                    }, sessionId, inputIndex);
                }

                // The holders that had not answered when enough others had: the ceremony goes on without them. They may
                // still open the session when the request reaches them, so they are told it is over for them.
                var unanswered = validators.Where(v => !started.Contains(v.ValidatorAddress) && startFailures.All(f => f.ValidatorAddress != v.ValidatorAddress)).ToList();
                if (unanswered.Count > 0)
                {
                    slow.AddRange(unanswered.Select(v => v.ValidatorAddress));
                    if (!string.IsNullOrEmpty(startSignature)) _ = BroadcastSigningAbort(sessionId, leaderAddress, startTimestamp, startSignature, unanswered);
                }
                // A holder that refused the start is named like one that had not answered: the inputs still to sign,
                // and the next attempt after a failed one, leave it out while the rest are as many as the key signs with.
                slow.AddRange(startFailures.Select(f => f.ValidatorAddress));
                var asked = validators.Where(v => started.Contains(v.ValidatorAddress)).ToList();

                if (startCount < requiredCount)
                {
                    // Distinguish "validators actively rejected us" (409 dedup / 403 bad signature — the
                    // rejection bodies say why) from "not enough validators reachable".
                    var code = startFailures.Any(f => f.HttpStatus > 0)
                        ? FrostCeremonyFailureCode.StartRejectedByValidators
                        : FrostCeremonyFailureCode.StartInsufficientResponses;
                    var outcome = FrostCeremonyOutcome.Fail(code, sessionId,
                        "signing start did not reach threshold", startCount, requiredCount, validators.Count, startFailures, inputIndex);
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=start ok={startCount}/{requiredCount}/{validators.Count} code={code} — {outcome.Describe()}", "FrostMPCService.CoordinateSigningCeremony");
                    AbortCeremony();
                    return outcome;
                }

                // Phase 2: Signing Round 1 - Nonce commitments
                var pullsRound2 = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
                var (round1Nonces, withoutNonce, unreadable) = await CollectSigningRound1Nonces(sessionId, asked, Math.Min(enough, asked.Count), cancel, ReadSigner(leaderAddress, preSignedAuth), pullsRound2, late);
                slow.AddRange(withoutNonce);
                // A holder that answered with something that is not a commitment is named, and left out of what is signed
                // next as a slow one is: unnamed, it was asked again every attempt and every attempt failed with nobody named.
                slow.AddRange(unreadable);
                unreadableSoFar.AddRange(unreadable);
                if (unreadable.Count > 0)
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=r1 not-a-commitment=[{string.Join(",", unreadable)}]", "FrostMPCService.CoordinateSigningCeremony");
                if (round1Nonces == null || round1Nonces.Count < requiredCount)
                {
                    var got = round1Nonces?.Count ?? 0;
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=r1 ok={got}/{requiredCount}/{validators.Count} code={FrostCeremonyFailureCode.Round1InsufficientNonces}", "FrostMPCService.CoordinateSigningCeremony");
                    AbortCeremony();
                    return FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, sessionId,
                        unreadable.Count > 0 ? $"insufficient nonce commitments; not a commitment from: {string.Join(", ", unreadable)}" : "insufficient nonce commitments",
                        got, requiredCount, validators.Count, null, inputIndex);
                }

                // Phase 3: Signing Round 2 - Signature shares
                // For a key the chain records, exactly as many as it signs with go on to Round 2: every share is made over
                // the whole commitment set, so each holder past that number only adds a way for the session to fail (and
                // the commitments each is sent grow with the square of the set). They are ranked by the session id, new for
                // every attempt, so which holders sign rotates and answering first buys no place. The rest are told the
                // session is over below.
                if (VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID) is { } signingKey
                    && VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MinSigners(signingKey) is var signsWith && signsWith > 0
                    && round1Nonces.Count > signsWith)
                {
                    var chosen = round1Nonces.Keys.OrderBy(a => SigningRank(sessionId, a), StringComparer.Ordinal).Take(signsWith).ToHashSet(StringComparer.Ordinal);
                    round1Nonces = round1Nonces.Where(kv => chosen.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                }
                var committed = asked.Where(v => round1Nonces.ContainsKey(v.ValidatorAddress)).ToList();
                // A holder that took the start and is not in the commitment set is sent no Round 2: it is told the session
                // is over, or the session it opened would keep one of this leader's places there until it lapsed.
                var leftOut = asked.Where(v => !round1Nonces.ContainsKey(v.ValidatorAddress)).ToList();
                if (leftOut.Count > 0 && !string.IsNullOrEmpty(startSignature)) _ = BroadcastSigningAbort(sessionId, leaderAddress, startTimestamp, startSignature, leftOut);
                var unavailable = new System.Collections.Concurrent.ConcurrentBag<string>();
                var round2Shares = await CollectSigningRound2Shares(sessionId, committed, round1Nonces, leaderAddress, startTimestamp, startSignature, cancel, pullsRound2.Keys.ToHashSet(StringComparer.Ordinal), late, unavailable);
                // Only the holders in the commitment set sign this session: a share from one whose commitment was not
                // taken has nothing to aggregate against, and is not counted.
                round2Shares = round2Shares?.Where(kv => round1Nonces.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

                // Every share is made over the whole commitment set, so a holder that committed in Round 1 and gave no
                // share makes the set impossible to aggregate, attempt after attempt. Named, a new session leaves it out.
                var withheld = round2Shares == null ? new List<string>()
                    : round1Nonces.Keys.Where(a => !round2Shares.ContainsKey(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
                if (withheld.Count > 0)
                {
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=r2 withheld=[{string.Join(",", withheld)}] code={FrostCeremonyFailureCode.Round2SharesWithheld}", "FrostMPCService.CoordinateSigningCeremony");
                    AbortCeremony();
                    var withheldOutcome = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2SharesWithheld, sessionId,
                        $"{withheld.Count} holder(s) committed in Round 1 and gave no share: {string.Join(", ", withheld)}",
                        round2Shares!.Count, round1Nonces.Count, validators.Count, null, inputIndex);
                    withheldOutcome.Withholders = withheld;
                    withheldOutcome.UnavailableHolders = withheld.Where(unavailable.Contains).ToList();
                    return withheldOutcome;
                }
                if (round2Shares == null || round2Shares.Count < requiredCount)
                {
                    var got = round2Shares?.Count ?? 0;
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=r2 ok={got}/{requiredCount}/{validators.Count} code={FrostCeremonyFailureCode.Round2InsufficientShares}", "FrostMPCService.CoordinateSigningCeremony");
                    AbortCeremony();
                    return FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2InsufficientShares, sessionId,
                        "insufficient signature shares", got, requiredCount, validators.Count, null, inputIndex);
                }

                // Phase 4: Aggregate signature
                // FIND-026 Fix: Pass scUID and ordered signer addresses for correct pubkey package lookup
                // and FROST Identifier remapping
                var signerAddresses = validators.Select(v => v.ValidatorAddress).ToList();
                var (signingResult, aggCode, aggDetail, invalidShareHolders) = await AggregateSignature(sessionId, messageHash, scUID, signerAddresses, asked, threshold, round2Shares, round1Nonces, ceremonyId); // a package this node lacks is asked of every holder that took the start (it is public, and the more asked the likelier an answer)
                if (signingResult != null)
                {
                    LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=agg — ceremony completed successfully", "FrostMPCService.CoordinateSigningCeremony");
                    return FrostCeremonyOutcome.Ok(signingResult, sessionId, inputIndex);
                }

                // Previously this path returned null with NO log at this level — an aggregation
                // failure was indistinguishable from every other cause. Note: validators that
                // generated shares stay Signed after the abort; the idempotent same-sighash rule
                // makes the retry work regardless.
                LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} phase=agg code={aggCode} — {aggDetail}", "FrostMPCService.CoordinateSigningCeremony");
                AbortCeremony();
                var aggOutcome = FrostCeremonyOutcome.Fail(aggCode, sessionId, aggDetail,
                    round2Shares.Count, requiredCount, validators.Count, null, inputIndex);
                aggOutcome.InvalidShareHolders = invalidShareHolders;
                return aggOutcome;
            }
            catch (OperationCanceledException) when (RunDeadline.Value.IsCancellationRequested)
            {
                LogUtility.Log($"[FROST MPC] sid={sessionId} input={inputIndex} wrh={Shorten(withdrawalRequestHash)} — given up: the run's deadline passed", "FrostMPCService.CoordinateSigningCeremony");
                AbortCeremony();
                return FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.CoordinatorException, sessionId, "the signing run's deadline passed", inputIndex: inputIndex);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Signing ceremony error. sid={sessionId} input={inputIndex}: {ex}", "FrostMPCService.CoordinateSigningCeremony");
                AbortCeremony();
                return FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.CoordinatorException, sessionId, ApiErrorText.For(ex), inputIndex: inputIndex);
            }
        }

        /// <summary>
        /// Fire-and-forget: tell all validators to drop a dead signing session. Authenticated by
        /// replaying the original start signature (see /frost/sign/abort). Failures are ignored —
        /// validator-side TTLs and staleness rules remain the backstop.
        /// </summary>
        private static async Task BroadcastSigningAbort(string sessionId, string leaderAddress, long timestamp, string leaderSignature, List<VBTCValidator> validators)
        {
            try
            {
                var abortRequest = new FrostSigningAbortRequest
                {
                    SessionId = sessionId,
                    LeaderAddress = leaderAddress,
                    Timestamp = timestamp,
                    LeaderSignature = leaderSignature,
                    ContentSignature = LocalLeaderSignature(leaderAddress, FrostDkgLeaderAuth.SigningAbortMessage(sessionId)),
                };

                var tasks = validators.Select(async validator =>
                {
                    try
                    {
                        var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/sign/abort";
                        await _httpClient.PostAsJsonAsync(url, abortRequest);
                    }
                    catch { /* best effort */ }
                });

                await Task.WhenAll(tasks);
                LogUtility.Log($"[FROST MPC] sid={sessionId} abort broadcast to {validators.Count} validator(s)", "FrostMPCService.BroadcastSigningAbort");
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[FROST MPC] sid={sessionId} abort broadcast error (ignored): {ex.Message}", "FrostMPCService.BroadcastSigningAbort");
            }
        }

        /// <summary>
        /// First 16 chars of a hash for compact log lines.
        /// </summary>
        /// <summary>
        /// Round messages prove leadership by replaying the session's start signature
        /// (validators check it against the session they created at sign/start).
        /// </summary>
        /// <summary>The leader's signature over a message when its key is on this node (a validator leading); null otherwise.</summary>
        /// <summary>
        /// How this node signs its reads of a session's round data (TM-K2): as the coordinator a web wallet's owner delegated
        /// to, else as the leader whose key is here. With neither key it signs nothing, and a node past the signed-start
        /// height answers no read.
        /// </summary>
        internal static (string Caller, Func<string, string?> Sign) ReadSigner(string leaderAddress, PreSignedLeaderAuth? auth) =>
            auth?.Coordinator is { } coordinator ? (coordinator.Address, coordinator.Sign) : (leaderAddress, m => LocalLeaderSignature(leaderAddress, m));

        /// <summary>A read of a session's round data, signed by <paramref name="reader"/>, and for <paramref name="receiver"/> when it is named.</summary>
        private static HttpRequestMessage SignedRead(string url, string op, string sessionId, (string Caller, Func<string, string?> Sign)? reader, string? receiver = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (reader is { } r) VerifiedXCore.Bitcoin.FROST.FrostReadAuth.Sign(request, op, sessionId, r.Caller, r.Sign, receiver);
            return request;
        }

        private static string? LocalLeaderSignature(string leaderAddress, string message)
        {
            try
            {
                var signature = VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, message);
                return string.IsNullOrEmpty(signature) || signature == "F" || signature == "ERROR" ? null : signature;
            }
            catch { return null; }
        }

        private static void AddLeaderAuthHeaders(HttpRequestMessage req, string leaderAddress, long startTimestamp, string startSignature)
        {
            req.Headers.TryAddWithoutValidation("X-Frost-Leader", leaderAddress);
            req.Headers.TryAddWithoutValidation("X-Frost-Timestamp", startTimestamp.ToString());
            req.Headers.TryAddWithoutValidation("X-Frost-Signature", startSignature);
        }

        private static string Shorten(string? hash)
        {
            if (string.IsNullOrEmpty(hash)) return "-";
            return hash.Length <= 16 ? hash : hash.Substring(0, 16);
        }

        /// <summary>
        /// Broadcast signing ceremony start to all validators.
        /// Returns the success count plus each rejecting validator's HTTP status and response body —
        /// the body carries the validator's actual refusal reason (tracker dedup, bad leader
        /// signature, session collision), which is the single most useful diagnostic in a failed
        /// ceremony.
        /// </summary>
        private static async Task<(int SuccessCount, List<FrostValidatorFailure> Failures, long Timestamp, string LeaderSignature, HashSet<string> Started)> BroadcastSigningStart(
            string sessionId,
            string messageHash,
            string scUID,
            string leaderAddress,
            List<VBTCValidator> validators,
            int threshold,
            string? ceremonyId,
            string? withdrawalRequestHash,
            PreSignedLeaderAuth? preSignedAuth,
            int inputIndex,
            FrostSigningTxContext? txContext,
            int enough,
            CancellationToken cancel,
            System.Collections.Concurrent.ConcurrentBag<string>? late = null)
        {
            // Sign with leader's key using deterministic message format
            // Any VFX wallet owner can be the leader — not just validators
            // When preSignedAuth is provided (web wallet flow), use the pre-signed signature.
            long timestamp;
            string signingLeaderSignature;

            if (preSignedAuth != null && !string.IsNullOrEmpty(preSignedAuth.StartSignature))
            {
                timestamp = preSignedAuth.StartTimestamp;
                signingLeaderSignature = preSignedAuth.StartSignature;
                LogUtility.Log($"[FROST MPC] Using pre-signed leader auth for signing start (web wallet flow)",
                    "FrostMPCService.BroadcastSigningStart");
            }
            else
            {
                timestamp = TimeUtil.GetTime();
                var signingLeaderMessage = $"{sessionId}.{leaderAddress}.{timestamp}";
                signingLeaderSignature = VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, signingLeaderMessage);
            }

            try
            {
                var startRequest = new FrostSigningStartRequest
                {
                    SessionId = sessionId,
                    MessageHash = messageHash,
                    SmartContractUID = scUID,
                    CeremonyId = ceremonyId,
                    LeaderAddress = leaderAddress,
                    Timestamp = timestamp,
                    LeaderSignature = signingLeaderSignature,
                    SignerAddresses = validators.Select(v => v.ValidatorAddress).ToList(),
                    RequiredThreshold = threshold,
                    WithdrawalRequestHash = withdrawalRequestHash,  // FIND-028: For validator-side dedup
                    InputIndex = inputIndex,
                    InputCount = txContext?.InputCount ?? 1,
                    AllInputSighashes = txContext?.AllInputSighashes,
                    TxInputOutpoints = txContext?.TxInputOutpoints,
                    BtcTxId = txContext?.BtcTxId,
                    UnsignedTxHex = txContext?.UnsignedTxHex,
                    Prevouts = txContext?.Prevouts,
                    // The inputs this node holds signed, for the holders to keep for any later leader (FrostKeptSignatures).
                    KeptSignatures = txContext == null ? null : FrostKeptSignatures.Held(txContext.GroupKey, txContext.UnsignedTxHex, txContext.Prevouts),
                };
                // One answer per holder, kept apart: each holder's signature for an input is tried until one signs it.
                var handedBack = new System.Collections.Concurrent.ConcurrentBag<List<KeptInputSignature>>();
                // The whole start, signed on the leader's node (required for a vault the chain watches; round 17).
                if (preSignedAuth == null || string.IsNullOrEmpty(preSignedAuth.StartSignature))
                    startRequest.ContentSignature = VerifiedXCore.Services.SignatureService.AddressSignature(leaderAddress, FrostDkgLeaderAuth.SigningStartMessage(startRequest));

                // Enough holders taking the start lets the ceremony go on: the rest get a short grace, and a holder that
                // takes the request and never answers it no longer holds the ceremony for the client's whole timeout.
                var lateHere = new System.Collections.Concurrent.ConcurrentBag<VBTCValidator>();
                var answers = await VerifiedXCore.Utilities.PeerAsk.AskAsync<VBTCValidator, (bool Success, FrostValidatorFailure? Failure)>(validators, async (validator, ct) =>
                {
                    try
                    {
                        var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/sign/start";
                        LogUtility.Log($"[FROST MPC] Signing start → contacting {validator.ValidatorAddress} at {url}", "FrostMPCService.BroadcastSigningStart");
                        // Asked again when busy (a body count with no room now), and with the leader's signature in its
                        // headers, so the validator can count the start as its leader's before reading it.
                        var response = await SendRetryingBusy(_httpClient, () =>
                        {
                            var send = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(startRequest) };
                            VerifiedXCore.Bitcoin.FROST.FrostSigningPreAuth.Add(send, startRequest);
                            return send;
                        }, cancel: ct);
                        if (!response.IsSuccessStatusCode)
                        {
                            var errorBody = await response.Content.ReadAsStringAsync();
                            LogUtility.Log($"[FROST MPC] Signing start REJECTED by {validator.ValidatorAddress} ({validator.IPAddress}): HTTP {(int)response.StatusCode} — {errorBody}",
                                "FrostMPCService.BroadcastSigningStart");
                            return (Success: false, Failure: new FrostValidatorFailure
                            {
                                ValidatorAddress = validator.ValidatorAddress,
                                HttpStatus = (int)response.StatusCode,
                                Message = errorBody.Length > 300 ? errorBody.Substring(0, 300) : errorBody
                            });
                        }
                        // The inputs this holder holds signed (from an earlier leader): kept below once checked.
                        try
                        {
                            var answer = VerifiedXCore.Utilities.BoundedJson.Parse(await response.Content.ReadAsStringAsync(ct), FrostKeptSignatures.StartAnswerShape);
                            if (answer["KeptSignatures"] is JArray pairs)
                            {
                                var fromHolder = new List<KeptInputSignature>();
                                foreach (var pair in pairs.OfType<JObject>().Take(txContext?.InputCount ?? 0))
                                    if (pair["InputIndex"]?.Type == JTokenType.Integer && pair["Signature"]?.Type == JTokenType.String)
                                        fromHolder.Add(new KeptInputSignature { InputIndex = pair["InputIndex"]!.Value<int>(), Signature = pair["Signature"]!.Value<string>()! });
                                if (fromHolder.Count > 0) handedBack.Add(fromHolder);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { } // an answer not read hands back nothing
                        return (Success: true, Failure: (FrostValidatorFailure?)null);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // cut off: no answer
                    catch (Exception ex)
                    {
                        LogUtility.Log($"[FROST MPC] Signing start EXCEPTION contacting {validator.ValidatorAddress} ({validator.IPAddress}): {ex.Message}",
                            "FrostMPCService.BroadcastSigningStart");
                        return (Success: false, Failure: new FrostValidatorFailure
                        {
                            ValidatorAddress = validator.ValidatorAddress,
                            HttpStatus = 0,
                            Message = ex.Message
                        });
                    }
                }, r => r.Success, enough, SigningPeerDeadline, SigningGrace, cancel, lateHere);
                foreach (var v in lateHere) late?.Add(v.ValidatorAddress);

                if (txContext != null && !handedBack.IsEmpty)
                    FrostKeptSignatures.TakeValidFromEach(txContext.GroupKey, txContext.UnsignedTxHex, txContext.Prevouts, handedBack);
                var results = answers.Values.ToList();
                var successCount = results.Count(r => r.Success);
                var failures = results.Where(r => r.Failure != null).Select(r => r.Failure!).ToList();
                var started = answers.Where(a => a.Value.Success).Select(a => a.Key.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
                var requiredCount = GetRequiredValidatorCount(validators.Count, threshold);

                LogUtility.Log($"[FROST MPC] Signing start: {successCount}/{validators.Count} responded (required: {requiredCount})", "FrostMPCService.BroadcastSigningStart");
                return (successCount, failures, timestamp, signingLeaderSignature, started);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Signing start error: {ex.Message}", "FrostMPCService.BroadcastSigningStart");
                return (0, new List<FrostValidatorFailure> { new FrostValidatorFailure { ValidatorAddress = "coordinator", HttpStatus = 0, Message = ApiErrorText.For(ex) } }, timestamp, signingLeaderSignature, new HashSet<string>(StringComparer.Ordinal));
            }
        }

        /// <summary>
        /// Collect Round 1 nonce commitments from validators
        /// </summary>
        /// <summary>
        /// A Round 1 signing commitment in the form the FROST library writes one: its header for this ciphersuite and
        /// nothing else besides "hiding" and "binding", each a compressed secp256k1 point in lowercase hex.
        /// </summary>
        internal static bool IsSigningCommitment(string? json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > VerifiedXCore.Bitcoin.FROST.Models.SigningSession.MaxCommitmentChars) return false;
            // A commitment is sent on to every signer as a text inside the commitment set, and a signer takes a set no
            // longer than its entries may be: one that grows past an entry's length when written there (it can be padded
            // with characters that are escaped) is no commitment.
            if (JsonConvert.ToString(json).Length > VerifiedXCore.Bitcoin.FROST.Models.SigningSession.MaxCommitmentChars) return false;
            try
            {
                if (JToken.Parse(json) is not JObject o || o.Count != 3) return false;
                if (o["header"] is not JObject h || h.Count != 2
                    || h["version"]?.Type != JTokenType.Integer || (long)h["version"]! != 0
                    || h["ciphersuite"]?.Type != JTokenType.String || (string?)h["ciphersuite"] != "FROST-secp256k1-SHA256-TR-v1")
                    return false;
                foreach (var name in new[] { "hiding", "binding" })
                {
                    if (o[name]?.Type != JTokenType.String) return false;
                    var hex = (string)o[name]!;
                    if (hex.Length != 66 || hex.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f'))) return false;
                    if (!NBitcoin.PubKey.TryCreatePubKey(Convert.FromHexString(hex), out var point) || !point.IsCompressed) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// A Round 2 signature share in the form the FROST library writes one: its header for this ciphersuite and nothing
        /// else besides "share", a scalar below the curve's order in 64 lowercase hex digits. A share in any other form
        /// failed aggregation with nobody named; it is now no share, and its holder is named as withholding one.
        /// </summary>
        internal static bool IsSignatureShare(string? json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > 256) return false;
            try
            {
                // A peer's text: read within the bounds a package is held to.
                if (VerifiedXCore.Utilities.BoundedJson.Parse(json, FrostRequestBodyLimits.PackageShape) is not JObject o || o.Count != 2) return false;
                if (o["header"] is not JObject h || h.Count != 2
                    || h["version"]?.Type != JTokenType.Integer || (long)h["version"]! != 0
                    || h["ciphersuite"]?.Type != JTokenType.String || (string?)h["ciphersuite"] != "FROST-secp256k1-SHA256-TR-v1")
                    return false;
                if (o["share"]?.Type != JTokenType.String) return false;
                var hex = (string)o["share"]!;
                if (hex.Length != 64 || hex.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f'))) return false;
                return string.CompareOrdinal(hex, Secp256k1Order) < 0; // equal-length lowercase hex: text order is number order
            }
            catch { return false; }
        }

        /// <summary>The order of the secp256k1 group, in lowercase hex.</summary>
        private const string Secp256k1Order = "fffffffffffffffffffffffffffffffebaaedce6af48a03bbfd25e8cd0364141";

        private static async Task<(Dictionary<string, string>? Nonces, List<string> Unanswered, List<string> Unreadable)> CollectSigningRound1Nonces(
            string sessionId,
            List<VBTCValidator> validators,
            int enough,
            CancellationToken cancel,
            (string Caller, Func<string, string?> Sign)? reader = null,
            System.Collections.Concurrent.ConcurrentDictionary<string, bool>? pullsRound2 = null,
            System.Collections.Concurrent.ConcurrentBag<string>? late = null)
        {
            try
            {
                
                LogUtility.Log($"[FROST MPC] Collecting Round 1 nonces from {validators.Count} validators (parallel)...", "FrostMPCService.CollectSigningRound1Nonces");
                await Task.Delay(1500, cancel);

                // FIND-015 Fix: Use actual server response format
                // Server GET /frost/sign/round1/{sessionId} returns {Success, SessionId, Nonces: {addr:data}, ...}
                // The commitment set is the holders that answer in time: once enough have, the rest get a short grace.
                var lateNonces = new System.Collections.Concurrent.ConcurrentBag<VBTCValidator>();
                var answers = await VerifiedXCore.Utilities.PeerAsk.AskAsync<VBTCValidator, (string? Commitment, bool Unreadable)>(validators, async (validator, ct) =>
                {
                    try
                    {
                        var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/sign/round1/{sessionId}";
                        using var request = SignedRead(url, VerifiedXCore.Bitcoin.FROST.FrostReadAuth.SignRound1, sessionId, reader);
                        var response = await _httpClient.SendAsync(request, ct);
                        
                        if (response.IsSuccessStatusCode)
                        {
                            var responseBody = await response.Content.ReadAsStringAsync();
                            var json = JObject.Parse(responseBody);
                            
                            if (json["Success"]?.Value<bool>() == true
                                && json["SessionId"]?.Value<string>() == sessionId
                                && json["Nonces"] is JObject noncesObj)
                            {
                                // Each validator answers for its own commitment only: one that sent another holder's
                                // entry could put a commitment that holder never made into the set, so that holder
                                // refuses Round 2 and is taken for one that withheld its share.
                                // One the library cannot read is no commitment: sent on, every other holder had to
                                // refuse the set and was named for withholding its share.
                                if (noncesObj.TryGetValue(validator.ValidatorAddress, out var own))
                                {
                                    var data = own.Type == JTokenType.String ? own.Value<string>() : null;
                                    if (IsSigningCommitment(data))
                                    {
                                        // It takes its Round 2 set as a manifest, and serves its own nonce to the others.
                                        if (pullsRound2 != null && json[VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.CapabilityField]?.Type == JTokenType.Boolean
                                            && json[VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.CapabilityField]!.Value<bool>())
                                            pullsRound2[validator.ValidatorAddress] = true;
                                        return (data, false);
                                    }
                                    // It answered for itself with anything else (another type, JSON null included): that
                                    // holder is named, not taken for slow.
                                    return (null, true);
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } // cut off: no answer
                    catch (Exception ex)
                    {
                        LogUtility.Log($"[FROST MPC] Failed to collect nonce from {validator.ValidatorAddress}: {ex.Message}", "FrostMPCService.CollectSigningRound1Nonces");
                    }
                    return (null, false);
                }, answer => answer.Commitment != null, enough, SigningPeerDeadline, SigningGrace, cancel, lateNonces);
                foreach (var v in lateNonces) late?.Add(v.ValidatorAddress);

                var nonceResult = answers.Where(a => a.Value.Commitment != null).ToDictionary(a => a.Key.ValidatorAddress, a => a.Value.Commitment!);
                // A holder that answered without a commitment of its own (an error status, a reply that does not read, no entry
                // for itself) is named with those that did not answer: unnamed, it was asked again every attempt.
                var unanswered = validators.Where(v => !answers.TryGetValue(v, out var a) || (a.Commitment == null && !a.Unreadable))
                    .Select(v => v.ValidatorAddress).ToList();
                var unreadable = answers.Where(a => a.Value.Unreadable).Select(a => a.Key.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToList();
                LogUtility.Log($"[FROST MPC] Collected {nonceResult.Count}/{validators.Count} nonces", "FrostMPCService.CollectSigningRound1Nonces");
                return (nonceResult.Count > 0 ? nonceResult : null, unanswered, unreadable);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Nonce collection error: {ex.Message}", "FrostMPCService.CollectSigningRound1Nonces");
                return (null, new List<string>(), new List<string>());
            }
        }

        /// <summary>
        /// Collect Round 2 signature shares from validators
        /// </summary>
        private static async Task<Dictionary<string, string>?> CollectSigningRound2Shares(
            string sessionId,
            List<VBTCValidator> validators,
            Dictionary<string, string> nonces,
            string leaderAddress,
            long startTimestamp,
            string startSignature,
            CancellationToken cancel = default,
            IReadOnlySet<string>? pullsRound2 = null,
            System.Collections.Concurrent.ConcurrentBag<string>? late = null,
            System.Collections.Concurrent.ConcurrentBag<string>? unavailable = null)
        {
            try
            {
                // Whichever of the round's messages a holder answers so: the next may be answered another way, its nonce being used up.
                void NoteUnavailable(string holder, HttpResponseMessage? answer)
                {
                    if (answer?.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable) unavailable?.Add(holder);
                }
                var shares = new Dictionary<string, string>();
                // When each share came, and when half the signers had given theirs: a share more than SigningGrace after
                // that is late (PeerAsk's measure for this round's own wait).
                var sharedAt = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
                TimeSpan? halfAt = null;
                
                LogUtility.Log($"[FROST MPC] Broadcasting nonces and collecting signature shares...", "FrostMPCService.CollectSigningRound2Shares");
                
                // Broadcast aggregated nonces to all validators, extract signature shares
                // directly from POST responses (the endpoint returns the share inline)
                var noncePayload = JsonConvert.SerializeObject(nonces);
                var round2BodySignature = LocalLeaderSignature(leaderAddress, FrostDkgLeaderAuth.SigningRound2Message(sessionId, noncePayload));
                // A set large enough that posting it to every signer costs more than a pull's round trip goes as a manifest
                // to the signers that take one (FrostRound2Delivery): only the nonces of signers that serve none are carried.
                var byManifest = pullsRound2 != null && pullsRound2.Count > 0
                    && (long)noncePayload.Length * validators.Count > VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.SigningManifestThresholdBytes;
                var carriedByLeader = nonces.Keys.Where(a => pullsRound2 == null || !pullsRound2.Contains(a)).ToList();
                var manifestPayload = byManifest ? VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.Build(nonces, carriedByLeader) : null;
                var manifestSignature = manifestPayload == null ? null : LocalLeaderSignature(leaderAddress, FrostDkgLeaderAuth.SigningRound2ManifestMessage(sessionId, manifestPayload));
                var postSuccessCount = 0;
                // One window for the whole round, shortened once half of the signers have given their shares.
                var began = System.Diagnostics.Stopwatch.StartNew();
                using var round2 = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                round2.CancelAfter(SigningRound2Window);
                // The manifest exchanges' part of the round: at most half its window, and once the round is cut to its grace,
                // half of that (never longer). However the round runs, the whole set has at least the rest to be posted in.
                using var manifestPhase = CancellationTokenSource.CreateLinkedTokenSource(round2.Token);
                manifestPhase.CancelAfter(SigningRound2Window / 2);
                var half = (validators.Count + 1) / 2;
                // A signer's own delay in the round, and only its own, measured by where its share actually came from.
                // Each manifest exchange it is sent (the first, or the manifest again) may take as long as its pulls may
                // (SigningPullBudget): what it took beyond that, however the exchange ended (its share, a shortfall answered
                // late, an answer without its share, an error, cut off), is its own delay, added up across the round. A
                // share that came as the answer to its manifest is charged that and nothing more. Any other share (from the
                // whole set's answer, or from a poll) is charged as well its time after the last thing it was asked (the
                // whole set sent, or else its last manifest exchange ending), or after half the set's answers if later. A
                // signer sent no manifest is measured as before manifests: from half the set's answers. Late when its own
                // delay passes the grace: what the leader took before sending it what it answers is never counted, and a
                // signer that stalls its manifest exchanges, or answers them without its share, is.
                var manifestDelay = new System.Collections.Concurrent.ConcurrentDictionary<string, TimeSpan>(StringComparer.Ordinal);
                var manifestEndedAt = new System.Collections.Concurrent.ConcurrentDictionary<string, TimeSpan>(StringComparer.Ordinal);
                var wholeSentAt = new System.Collections.Concurrent.ConcurrentDictionary<string, TimeSpan>(StringComparer.Ordinal);
                var answeredInManifest = new HashSet<string>(StringComparer.Ordinal); // under the lock on shares
                void NoteManifestExchange(string holder, TimeSpan sentAt)
                {
                    // Until the exchange ended, or the signer's share came (a poll may collect it while its post still waits).
                    var ended = began.Elapsed;
                    lock (shares) if (sharedAt.TryGetValue(holder, out var shared) && shared < ended) ended = shared;
                    var took = ended > sentAt ? ended - sentAt : TimeSpan.Zero;
                    var beyond = took - VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.SigningPullBudget;
                    manifestDelay.AddOrUpdate(holder, beyond > TimeSpan.Zero ? beyond : TimeSpan.Zero, (_, sum) => sum + (beyond > TimeSpan.Zero ? beyond : TimeSpan.Zero));
                    manifestEndedAt.AddOrUpdate(holder, ended, (_, before) => ended > before ? ended : before);
                }
                void NameLate()
                {
                    if (late == null || halfAt is not { } halfway) return;
                    lock (shares)
                        foreach (var (holder, at) in sharedAt)
                        {
                            var own = manifestDelay.TryGetValue(holder, out var inManifests) ? inManifests : TimeSpan.Zero;
                            var after = TimeSpan.Zero; // a share that answered its manifest: its time there is counted above
                            if (!answeredInManifest.Contains(holder))
                            {
                                var asked = wholeSentAt.TryGetValue(holder, out var sent) ? sent
                                    : manifestEndedAt.TryGetValue(holder, out var ended) ? ended
                                    : TimeSpan.Zero;
                                after = at - (asked > halfway ? asked : halfway);
                            }
                            if (own + (after > TimeSpan.Zero ? after : TimeSpan.Zero) > SigningGrace) late.Add(holder);
                        }
                }
                // This signer's own share in an answer to Round 2, or null when the answer carries none.
                static string? ShareIn(string answer)
                {
                    try
                    {
                        var json = VerifiedXCore.Utilities.BoundedJson.Parse(answer, Round2ShareAnswerShape);
                        if (json["Success"]?.Type != JTokenType.Boolean || json["Success"]!.Value<bool>() != true
                            || json["ShareGenerated"]?.Type != JTokenType.Boolean || json["ShareGenerated"]!.Value<bool>() != true) return null;
                        var share = json["SignatureShare"]?.Type == JTokenType.String ? json["SignatureShare"]!.Value<string>() : null;
                        return IsSignatureShare(share) ? share : null;
                    }
                    catch (Exception) { return null; }
                }
                bool HasShare(string holder) { lock (shares) return shares.ContainsKey(holder); }
                var graceRuns = false;
                void ShareTaken() // called holding the lock on shares
                {
                    foreach (var holder in shares.Keys.Where(h => !sharedAt.ContainsKey(h)).ToList()) sharedAt[holder] = began.Elapsed;
                    if (halfAt == null && shares.Count >= half) halfAt = began.Elapsed;
                    if (graceRuns || shares.Count < half || shares.Count >= validators.Count) return;
                    graceRuns = true;
                    if (SigningRound2Window - began.Elapsed <= SigningRound2Grace) return; // the window ends sooner
                    try { round2.CancelAfter(SigningRound2Grace); } catch (ObjectDisposedException) { }
                    // Only ever shortened: the phase never runs past half the window.
                    try { if (!manifestPhase.IsCancellationRequested && began.Elapsed + SigningRound2Grace / 2 < SigningRound2Window / 2) manifestPhase.CancelAfter(SigningRound2Grace / 2); } catch (ObjectDisposedException) { }
                }
                var postTasks = validators.Select(async validator =>
                {
                    try
                    {
                        var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/sign/round2/{sessionId}";
                        HttpRequestMessage Make(string body, string? bodySignature, bool manifest)
                        {
                            var made = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                            AddLeaderAuthHeaders(made, leaderAddress, startTimestamp, startSignature);
                            // A watched vault's session takes Round 2 on the leader's signature over the nonce set (round 18).
                            if (bodySignature != null) made.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.SigningContentHeader, bodySignature);
                            if (manifest) made.Headers.TryAddWithoutValidation(VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.FormHeader, VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.ManifestForm);
                            return made;
                        }
                        var asManifest = manifestPayload != null && pullsRound2!.Contains(validator.ValidatorAddress);
                        using var postDeadline = CancellationTokenSource.CreateLinkedTokenSource(round2.Token);
                        postDeadline.CancelAfter(SigningPeerDeadline);
                        HttpResponseMessage? response = null;
                        if (asManifest)
                        {
                            // The manifest gets part of the round's window. However it does not end in this signer's share (a
                            // refusal, a second shortfall, an answer without its share, an error, its time running out), the
                            // whole set goes with the time left, as before manifests: no signer is named for how the manifest
                            // exchange went, only for its own time in it. A signer that made its share from the manifest
                            // meanwhile answers the whole set with that same share (made once).
                            string? manifestShare = null;
                            try
                            {
                                using var manifestDeadline = CancellationTokenSource.CreateLinkedTokenSource(postDeadline.Token, manifestPhase.Token);
                                manifestDeadline.CancelAfter(ManifestShareOfRound2);
                                using var manifestReq = Make(manifestPayload!, manifestSignature, true);
                                var firstSent = began.Elapsed;
                                try
                                {
                                    response = await _httpClient.SendAsync(manifestReq, manifestDeadline.Token);
                                    if (response.StatusCode == System.Net.HttpStatusCode.Conflict) await response.Content.LoadIntoBufferAsync();
                                }
                                finally { NoteManifestExchange(validator.ValidatorAddress, firstSent); }
                                NoteUnavailable(validator.ValidatorAddress, response);
                                // Once, the manifest again carrying what this signer could not get from the others.
                                if (response.StatusCode == System.Net.HttpStatusCode.Conflict
                                    && NeededOf(await response.Content.ReadAsStringAsync(manifestDeadline.Token), nonces) is { Count: > 0 } needed)
                                {
                                    var again = VerifiedXCore.Bitcoin.FROST.FrostRound2Delivery.Build(nonces, carriedByLeader.Concat(needed));
                                    using var againReq = Make(again, LocalLeaderSignature(leaderAddress, FrostDkgLeaderAuth.SigningRound2ManifestMessage(sessionId, again)), true);
                                    var againSent = began.Elapsed;
                                    try { response = await _httpClient.SendAsync(againReq, manifestDeadline.Token); }
                                    finally { NoteManifestExchange(validator.ValidatorAddress, againSent); }
                                    NoteUnavailable(validator.ValidatorAddress, response);
                                }
                                if (response is { IsSuccessStatusCode: true })
                                    manifestShare = ShareIn(await response.Content.ReadAsStringAsync(manifestDeadline.Token));
                            }
                            catch (OperationCanceledException) when (!postDeadline.IsCancellationRequested) { manifestShare = null; }
                            catch (HttpRequestException) { manifestShare = null; }
                            if (manifestShare != null)
                            {
                                Interlocked.Increment(ref postSuccessCount);
                                lock (shares)
                                {
                                    if (!shares.ContainsKey(validator.ValidatorAddress))
                                    {
                                        shares[validator.ValidatorAddress] = manifestShare;
                                        answeredInManifest.Add(validator.ValidatorAddress);
                                        ShareTaken();
                                    }
                                }
                                return true;
                            }
                            // Its share already came by a poll while the manifest waited: nothing more to send it.
                            if (HasShare(validator.ValidatorAddress)) return true;
                            response = null;
                        }
                        if (response == null)
                        {
                            using var wholeReq = Make(noncePayload, round2BodySignature, false);
                            wholeSentAt[validator.ValidatorAddress] = began.Elapsed;
                            response = await _httpClient.SendAsync(wholeReq, postDeadline.Token);
                            NoteUnavailable(validator.ValidatorAddress, response);
                        }
                        
                        if (response.IsSuccessStatusCode)
                        {
                            Interlocked.Increment(ref postSuccessCount);
                            
                            // Extract the signature share directly from the POST response
                            // instead of relying solely on a later GET poll.
                            // POST /frost/sign/round2/{sessionId} returns:
                            //   { Success: true, SignatureShare: "...", SessionId: "..." }
                            if (ShareIn(await response.Content.ReadAsStringAsync()) is { } share)
                            {
                                lock (shares)
                                {
                                    if (!shares.ContainsKey(validator.ValidatorAddress))
                                    {
                                        shares[validator.ValidatorAddress] = share;
                                        ShareTaken();
                                        LogUtility.Log($"[FROST MPC] Extracted signature share from POST response for {validator.ValidatorAddress}",
                                            "FrostMPCService.CollectSigningRound2Shares");
                                    }
                                }
                            }
                            
                            return true;
                        }
                        else
                        {
                            var errorBody = await response.Content.ReadAsStringAsync();
                            LogUtility.Log($"[FROST MPC] Sign Round 2 POST REJECTED by {validator.ValidatorAddress} ({validator.IPAddress}): HTTP {(int)response.StatusCode} — {errorBody}",
                                "FrostMPCService.CollectSigningRound2Shares");
                            return false;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogUtility.Log($"[FROST MPC] Sign Round 2 POST EXCEPTION contacting {validator.ValidatorAddress} ({validator.IPAddress}): {ex.Message}",
                            "FrostMPCService.CollectSigningRound2Shares");
                        return false;
                    }
                });
                // A holder whose answer to Round 2 does not arrive may have made its share all the same: the answers are
                // waited for only until the first request for missing shares is due, and holders are then asked for their
                // shares while their answers are still awaited, within the same window.
                var posted = Task.WhenAll(postTasks);
                await Task.WhenAny(posted, Task.Delay(2000));

                LogUtility.Log($"[FROST MPC] Sign Round 2 broadcast: {postSuccessCount}/{validators.Count} accepted, {shares.Count} shares extracted from POST responses",
                    "FrostMPCService.CollectSigningRound2Shares");

                // If we already have all shares from POST responses, skip polling entirely
                if (shares.Count >= validators.Count)
                {
                    LogUtility.Log($"[FROST MPC] All {shares.Count} signature shares collected from POST responses — skipping GET polling",
                        "FrostMPCService.CollectSigningRound2Shares");
                    await posted;
                    NameLate();
                    return shares;
                }

                // Retry polling with backoff: poll up to 5 times with increasing delays
                // instead of a single fixed 2-second wait. This accommodates network latency
                // and FROST native crypto processing time on remote validators.
                var requiredCount = validators.Count; // ideally collect all shares
                var maxAttempts = 5;
                var pollDelaysMs = new[] { 2000, 2000, 3000, 3000, 5000 }; // total up to 15 seconds

                for (int attempt = 0; attempt < maxAttempts; attempt++)
                {
                    // When the round's window ends, the holders still without a share are not asked again.
                    try { await Task.Delay(pollDelaysMs[attempt], round2.Token); }
                    catch (OperationCanceledException) { break; }

                    // FIND-015 Fix: Collect signature shares using actual server response format
                    // Server GET /frost/sign/share/{sessionId} returns {Success, SessionId, Shares: {addr:data}, ...}
                    cancel.ThrowIfCancellationRequested();
                    List<VBTCValidator> missing;
                    lock (shares) missing = validators.Where(v => !shares.ContainsKey(v.ValidatorAddress)).ToList();
                    var pollTasks = missing.Select(async validator =>
                    {
                        try
                        {
                            var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/sign/share/{sessionId}";
                            using var shareReq = new HttpRequestMessage(HttpMethod.Get, url);
                            AddLeaderAuthHeaders(shareReq, leaderAddress, startTimestamp, startSignature);
                            using var pollDeadline = CancellationTokenSource.CreateLinkedTokenSource(round2.Token);
                            pollDeadline.CancelAfter(SharePollDeadline);
                            var response = await _httpClient.SendAsync(shareReq, pollDeadline.Token);
                            
                            if (response.IsSuccessStatusCode)
                            {
                                var responseBody = await response.Content.ReadAsStringAsync();
                                var json = JObject.Parse(responseBody);
                                
                                if (json["Success"]?.Value<bool>() == true 
                                    && json["SessionId"]?.Value<string>() == sessionId
                                    && json["Shares"] is JObject sharesObj)
                                {
                                    lock (shares)
                                    {
                                        // Its own share only, as for the commitments.
                                        var data = sharesObj[validator.ValidatorAddress]?.Value<string>();
                                        if (IsSignatureShare(data) && !shares.ContainsKey(validator.ValidatorAddress))
                                        {
                                            shares[validator.ValidatorAddress] = data;
                                            ShareTaken();
                                        }
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            LogUtility.Log($"[FROST MPC] Failed to collect share from {validator.ValidatorAddress} (attempt {attempt + 1}): {ex.Message}", "FrostMPCService.CollectSigningRound2Shares");
                        }
                    });

                    await Task.WhenAll(pollTasks);

                    LogUtility.Log($"[FROST MPC] Collected {shares.Count}/{validators.Count} signature shares (attempt {attempt + 1}/{maxAttempts})", "FrostMPCService.CollectSigningRound2Shares");

                    // If we have all shares, no need to keep polling
                    if (shares.Count >= requiredCount)
                        break;
                }

                // The round is over: an answer still awaited is given up.
                round2.Cancel();
                await posted;
                // The run's own deadline is not this round's: when it passes, nobody is judged by what had come so far.
                cancel.ThrowIfCancellationRequested();
                LogUtility.Log($"[FROST MPC] Final signature share collection: {shares.Count}/{validators.Count}", "FrostMPCService.CollectSigningRound2Shares");
                NameLate();
                // None at all is an answer too: every holder in the set withheld its share, and is named for it (null was
                // read as nothing to judge, and nobody was named).
                return shares;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Share collection error: {ex.Message}", "FrostMPCService.CollectSigningRound2Shares");
                return null;
            }
        }

        internal static void CacheInitialPublicPackage(string scUID, string pubkeyPackage)
        {
            try
            {
                var localContract = VBTCContractV2.GetContract(scUID);
                if (localContract != null)
                {
                    VBTCService.BeforeRecordWriteForTests?.Invoke(scUID);
                    localContract.FrostPubkeyPackage = pubkeyPackage;
                    VBTCContractV2.SavePublicPackage(localContract);
                    LogUtility.Log($"[FROST MPC] Cached pubkey package to local VBTCContractV2", "FrostMPCService.AggregateSignature");
                }
            }
            catch (Exception cacheEx)
            {
                LogUtility.Log($"[FROST MPC] Warning: Failed to cache pubkey package locally: {cacheEx.Message}", "FrostMPCService.AggregateSignature");
            }
        }

        /// <summary>
        /// FIND-026 Fix: Aggregate signature shares into final Schnorr signature using FROST native library.
        /// The coordinator collects nonce commitments and signature shares from validators (which were
        /// generated via FrostNative on each validator), then calls FrostNative.SignAggregate to produce
        /// the final 64-byte Schnorr signature. The signature is verified internally by the FROST library
        /// against the group public key before returning. If aggregation or verification fails, returns null
        /// (fail closed - no invalid signatures will be injected into Bitcoin transactions).
        /// 
        /// FIND-026 Fix: Now accepts scUID and signerAddresses to:
        /// 1. Look up the correct pubkey package for this specific contract (not just the first found)
        /// 2. Remap signature shares and nonce commitments from VFX address keys to FROST Identifier keys
        ///    (64-char hex scalars), matching the format the FROST native library expects.
        /// </summary>
        private static async Task<(FrostSigningResult? Result, FrostCeremonyFailureCode Code, string Detail, List<string> InvalidShareHolders)> AggregateSignature(
            string sessionId,
            string messageHash,
            string scUID,
            List<string> signerAddresses,
            List<VBTCValidator> validators,
            int threshold,
            Dictionary<string, string> shares,
            Dictionary<string, string> sentNonces,
            string? ceremonyId = null)
        {
            try
            {
                LogUtility.Log($"[FROST MPC] Aggregating {shares.Count} signature shares via FROST native library for contract {scUID}...", "FrostMPCService.AggregateSignature");

                // The commitments exactly as Round 2 sent them, the set every share was made over. They were fetched again
                // here, and a holder that answered differently the second time made the aggregate fail.
                var nonces = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(sentNonces);

                // 3-tier key lookup for pubkey package:
                // 1. Try SCUID first (works after SignStart auto-updated the record)
                // 2. Try ceremonyId (original DKG session ID)
                // 3. State Trei fallback → decompile contract → get GroupPublicKey → lookup by GPK
                LogUtility.Log($"[FROST MPC] Key lookup for aggregation. scUID: {scUID}, ceremonyId: {ceremonyId ?? "null"}", "FrostMPCService.AggregateSignature");

                string? pubkeyPackage = null;
                // As the holder of the key: a holder that has stopped validating has no validator address, and still
                // holds its record of the key, filed under the address it validated as (FrostHolderIdentity).
                static string HolderOf(string? filedUnder, string? groupKey) => FrostHolderIdentity.For(filedUnder, groupKey) ?? Globals.ValidatorAddress;
                var myAddr = HolderOf(scUID, null);
                FrostValidatorKeyStore? resolvedKeyStore = null;

                // Tier 1: Try SCUID (SignStart may have already updated the record to use the real SCUID)
                if (!string.IsNullOrEmpty(myAddr))
                {
                    resolvedKeyStore = FrostValidatorKeyStore.GetKeyPackage(scUID, myAddr);
                    if (resolvedKeyStore != null && !string.IsNullOrEmpty(resolvedKeyStore.PubkeyPackage))
                    {
                        pubkeyPackage = resolvedKeyStore.PubkeyPackage;
                        LogUtility.Log($"[FROST MPC] Found pubkey package via SCUID lookup: {scUID}", "FrostMPCService.AggregateSignature");
                    }
                }

                // Tier 2: Try ceremonyId (original DKG session GUID)
                if (string.IsNullOrEmpty(pubkeyPackage) && !string.IsNullOrEmpty(ceremonyId) && HolderOf(ceremonyId, null) is { Length: > 0 } filedByCeremony)
                {
                    myAddr = filedByCeremony;
                    resolvedKeyStore = FrostValidatorKeyStore.GetKeyPackage(ceremonyId, myAddr);
                    if (resolvedKeyStore != null && !string.IsNullOrEmpty(resolvedKeyStore.PubkeyPackage))
                    {
                        pubkeyPackage = resolvedKeyStore.PubkeyPackage;
                        LogUtility.Log($"[FROST MPC] Found pubkey package via ceremonyId fallback: {ceremonyId}", "FrostMPCService.AggregateSignature");
                    }
                }

                // Tier 3: State Trei fallback — decompile contract to get FrostGroupPublicKey, then lookup by GPK
                if (string.IsNullOrEmpty(pubkeyPackage))
                {
                    string? resolvedGroupPubKey = null;

                    // Try local DB first
                    var localContract = VBTCContractV2.GetContract(scUID);
                    if (localContract != null && !string.IsNullOrEmpty(localContract.FrostGroupPublicKey))
                    {
                        resolvedGroupPubKey = localContract.FrostGroupPublicKey;
                    }

                    // Fall back to State Trei (works on all nodes including non-owners)
                    if (string.IsNullOrEmpty(resolvedGroupPubKey))
                    {
                        var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                        if (scStateTreiRec != null && !string.IsNullOrEmpty(scStateTreiRec.ContractData))
                        {
                            var scMainDecompile = SmartContractMain.ReadStored(scStateTreiRec);
                            if (scMainDecompile?.Features != null)
                            {
                                var tknzFeature = scMainDecompile.Features
                                    .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                                    .Select(x => x.FeatureFeatures)
                                    .FirstOrDefault();
                                if (tknzFeature is TokenizationV2Feature tknz)
                                {
                                    resolvedGroupPubKey = tknz.FrostGroupPublicKey;
                                    LogUtility.Log($"[FROST MPC] Resolved GroupPublicKey from State Trei: {resolvedGroupPubKey}", "FrostMPCService.AggregateSignature");
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(resolvedGroupPubKey) && HolderOf(null, resolvedGroupPubKey) is { Length: > 0 } filedByGroupKey)
                    {
                        myAddr = filedByGroupKey;
                        resolvedKeyStore = FrostValidatorKeyStore.GetKeyPackageByGroupPublicKey(resolvedGroupPubKey, myAddr);
                        if (resolvedKeyStore != null && !string.IsNullOrEmpty(resolvedKeyStore.PubkeyPackage))
                        {
                            pubkeyPackage = resolvedKeyStore.PubkeyPackage;
                            LogUtility.Log($"[FROST MPC] Found pubkey package via GroupPublicKey fallback: {resolvedGroupPubKey}", "FrostMPCService.AggregateSignature");
                        }
                    }
                }

                // Tier 4: Non-validator fallback — use pubkey package from local VBTCContractV2.
                // Non-validator wallet nodes don't have FrostValidatorKeyStore records (those are validator-only),
                // but the contract owner's local DB stores the FrostPubkeyPackage from DKG.
                if (string.IsNullOrEmpty(pubkeyPackage))
                {
                    var localContract = VBTCContractV2.GetContract(scUID);
                    if (localContract != null && !string.IsNullOrEmpty(localContract.FrostPubkeyPackage))
                    {
                        pubkeyPackage = localContract.FrostPubkeyPackage;
                        LogUtility.Log($"[FROST MPC] Found pubkey package via local VBTCContractV2 fallback (non-validator node)", "FrostMPCService.AggregateSignature");
                    }
                }

                // Tier 5: Fetch pubkey package from a validator via the /frost/key/pubkey endpoint.
                // This is the last resort for non-validator nodes where the local contract doesn't have it.
                if (string.IsNullOrEmpty(pubkeyPackage))
                {
                    LogUtility.Log($"[FROST MPC] Tier 5: Fetching pubkey package from validators...", "FrostMPCService.AggregateSignature");
                    // Every holder is asked at once, each within the share poll's deadline. Asked one after another, each
                    // holder that took the request and did not answer cost the client's whole limit, twice (one lookup by
                    // the vault, one by the ceremony), before the next was asked.
                    // A package is the key's only when it is the one its holders attested (the hash in the key's proof on
                    // chain, or recorded with a later key). Where the chain has that hash, the first package that matches it
                    // ends the wait, and one that does not match is not an answer. Where it has none, every holder is waited
                    // for, the first in the list is taken as before, and it is used for this run only: kept, a wrong one
                    // would be used again on every later run without the holders ever being asked. For a later key recorded
                    // without the hash, a package is an answer only when it carries the key's recorded group key.
                    var attested = AttestedPackageHash(scUID);
                    var laterKey = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID) is { Generation: > 0 } recorded ? recorded : null;
                    bool IsTheKeys(string? given) => !string.IsNullOrEmpty(given)
                        && (attested != null ? FrostDkgAttestation.KeyPackageHash(given) == attested
                            : laterKey == null || FrostDkgGuard.KeyPackageMatchesContract(GroupKeyOf(given), laterKey.GroupKeyHex));
                    var asked = validators.ToList();
                    var packages = await VerifiedXCore.Utilities.PeerAsk.AskAsync(asked, async (validator, ct) =>
                    {
                        try
                        {
                            // Try scUID first, then ceremonyId
                            foreach (var lookupId in new[] { scUID, ceremonyId }.Where(id => !string.IsNullOrEmpty(id)))
                            {
                                var url = $"http://{validator.IPAddress}:{Globals.FrostValidatorPort}/frost/key/pubkey/{lookupId}";
                                using var response = await _httpClient.GetAsync(url, ct);
                                if (!response.IsSuccessStatusCode) continue;
                                var pp = JObject.Parse(await response.Content.ReadAsStringAsync(ct))["PubkeyPackage"]?.Value<string>();
                                if (IsTheKeys(pp)) return pp;
                                if (!string.IsNullOrEmpty(pp))
                                    LogUtility.Log($"[FROST MPC] {validator.ValidatorAddress} gave a pubkey package that is not {(attested != null ? "the one this key's holders attested" : "of this key's group key")}; not used", "FrostMPCService.AggregateSignature");
                            }
                        }
                        catch (Exception fetchEx) when (!ct.IsCancellationRequested)
                        {
                            LogUtility.Log($"[FROST MPC] Failed to fetch pubkey package from {validator.ValidatorAddress}: {fetchEx.Message}", "FrostMPCService.AggregateSignature");
                        }
                        return null;
                    }, pp => !string.IsNullOrEmpty(pp), enough: attested != null ? 1 : asked.Count, perPeer: SharePollDeadline, grace: TimeSpan.Zero, RunDeadline.Value);
                    var from = asked.FirstOrDefault(v => packages.TryGetValue(v, out var given) && !string.IsNullOrEmpty(given));
                    if (from != null)
                    {
                        pubkeyPackage = packages[from];
                        LogUtility.Log($"[FROST MPC] Found pubkey package from validator {from.ValidatorAddress}{(attested != null ? " (the one the key's holders attested)" : laterKey != null ? " (it carries the key's group key; used for this run only)" : " (this key's proof names no package; used for this run only)")}", "FrostMPCService.AggregateSignature");

                        // Cache it locally so we don't need to fetch again. Only the package of the key a vault was created
                        // with is kept in the vault's record: a later key's is asked for again on every run.
                        if (attested != null && laterKey == null)
                            CacheInitialPublicPackage(scUID, pubkeyPackage);
                    }
                }

                if (string.IsNullOrEmpty(pubkeyPackage))
                {
                    // A non-validator coordinator (e.g. a web-wallet user's node that never ran DKG)
                    // skips the keystore tiers entirely and depends on the HTTP fetch from validators —
                    // say so, because that is exactly the owner-vs-non-owner divergence seen in production.
                    var coordinatorContext = string.IsNullOrEmpty(myAddr)
                        ? "coordinator is a non-validator (keystore tiers skipped; depended on validator HTTP fetch)"
                        : "coordinator is a validator (all lookup tiers exhausted)";
                    var detail = $"pubkey package not found (ceremonyId: {ceremonyId ?? "null"}, scUID: {scUID}); {coordinatorContext}";
                    ErrorLogUtility.LogError($"FROST Signing: {detail}", "FrostMPCService.AggregateSignature");
                    return (null, FrostCeremonyFailureCode.PubkeyPackageNotFound, detail, new List<string>());
                }

                // FIND-026 Fix: Remap signature shares and nonce commitments from VFX address keys
                // to FROST Identifier keys (64-char hex scalars). The FROST native library expects
                // BTreeMap<Identifier, SignatureShare> and BTreeMap<Identifier, NonceCommitment>.
                // Use stored participant order from DKG if available, otherwise fall back to sorted order.
                List<string>? storedOrderForAggregate = null;
                if (resolvedKeyStore != null && !string.IsNullOrEmpty(resolvedKeyStore.ParticipantOrderJson))
                {
                    try
                    {
                        storedOrderForAggregate = JsonConvert.DeserializeObject<List<string>>(resolvedKeyStore.ParticipantOrderJson);
                        LogUtility.Log($"[FROST MPC] Using stored participant order for aggregation ({storedOrderForAggregate?.Count ?? 0} entries)", "FrostMPCService.AggregateSignature");
                    }
                    catch (Exception orderEx)
                    {
                        LogUtility.Log($"[FROST MPC] WARNING: Failed to parse stored participant order: {orderEx.Message}. Falling back to sorted order.", "FrostMPCService.AggregateSignature");
                    }
                }
                // A coordinator outside the DKG (Spyglass's node for every web wallet withdrawal) has no stored
                // order. The identifiers were assigned over the DKG participants, so numbering the reachable
                // signers instead shifts every identifier after a missing participant and aggregation fails
                // (native error -4). The contract's validator snapshot is that participant list.
                List<string>? contractParticipants = null;
                if (storedOrderForAggregate == null || storedOrderForAggregate.Count == 0)
                    contractParticipants = GetContractDkgParticipants(scUID);
                var addressListForAggregate = ResolveAggregationOrder(storedOrderForAggregate, contractParticipants, pubkeyPackage, signerAddresses, out var orderSource);
                LogUtility.Log($"[FROST MPC] Aggregation identifier order: {orderSource} ({addressListForAggregate.Count} entries, {signerAddresses.Count} signers)", "FrostMPCService.AggregateSignature");
                var addrToFrostId = BuildAddressToFrostIdentifierMap(addressListForAggregate);

                // Remap shares: VFX address → FROST Identifier
                var remappedShares = new JObject();
                foreach (var kvp in shares)
                {
                    try
                    {
                        var shareToken = JToken.Parse(kvp.Value);
                        if (addrToFrostId.TryGetValue(kvp.Key, out var frostId))
                        {
                            remappedShares[frostId] = shareToken;
                        }
                        else
                        {
                            LogUtility.Log($"[FROST MPC] WARNING: Signer address '{kvp.Key}' not found in signer list for share remapping", "FrostMPCService.AggregateSignature");
                        }
                    }
                    catch (Exception parseEx)
                    {
                        LogUtility.Log($"[FROST MPC] Failed to parse share for '{kvp.Key}': {parseEx.Message}", "FrostMPCService.AggregateSignature");
                    }
                }

                // Remap nonces: VFX address → FROST Identifier
                var remappedNonces = new JObject();
                foreach (var kvp in nonces)
                {
                    try
                    {
                        var nonceToken = JToken.Parse(kvp.Value);
                        if (addrToFrostId.TryGetValue(kvp.Key, out var frostId))
                        {
                            remappedNonces[frostId] = nonceToken;
                        }
                        else
                        {
                            LogUtility.Log($"[FROST MPC] WARNING: Signer address '{kvp.Key}' not found in signer list for nonce remapping", "FrostMPCService.AggregateSignature");
                        }
                    }
                    catch (Exception parseEx)
                    {
                        LogUtility.Log($"[FROST MPC] Failed to parse nonce for '{kvp.Key}': {parseEx.Message}", "FrostMPCService.AggregateSignature");
                    }
                }

                var sharesJson = remappedShares.ToString(Formatting.None);
                var noncesJson = remappedNonces.ToString(Formatting.None);

                LogUtility.Log($"[FROST MPC] Remapped {remappedShares.Count} shares and {remappedNonces.Count} nonces from VFX addresses to FROST Identifiers", 
                    "FrostMPCService.AggregateSignature");

                // Call FROST native library to aggregate signature shares. Every share is checked against its holder's
                // verifying share, and the holders of those that fail are named: a well-formed but wrong share otherwise
                // failed every attempt with nobody named, and the same holder was asked again.
                var (schnorrSignature, errorCode, culpritIds) = FrostNative.SignAggregateIdentify(
                    sharesJson, noncesJson, messageHash, pubkeyPackage);

                if (errorCode == FrostNative.ERROR_INVALID_SIGNATURE_SHARE)
                {
                    var invalid = addrToFrostId.Where(kv => culpritIds.Contains(kv.Value, StringComparer.OrdinalIgnoreCase))
                        .Select(kv => kv.Key).OrderBy(a => a, StringComparer.Ordinal).ToList();
                    ErrorLogUtility.LogError($"FROST signature aggregation refused {culpritIds.Count} share(s) that do not verify, from: {string.Join(", ", invalid)}.",
                        "FrostMPCService.AggregateSignature");
                    return (null, FrostCeremonyFailureCode.Round2InvalidShares,
                        $"{invalid.Count} holder(s) gave a signature share that does not verify: {string.Join(", ", invalid)}", invalid);
                }
                if (errorCode != FrostNative.SUCCESS || string.IsNullOrEmpty(schnorrSignature))
                {
                    ErrorLogUtility.LogError($"FROST signature aggregation failed. Error code: {errorCode}. " +
                        "This is a fail-closed result - no invalid signature will be used.", "FrostMPCService.AggregateSignature");
                    return (null, FrostCeremonyFailureCode.NativeAggregationFailed, $"native SignAggregate returned error code {errorCode}", new List<string>());
                }

                // Validate signature is 64 bytes (128 hex chars) - standard Schnorr signature size
                if (schnorrSignature.Length != 128)
                {
                    ErrorLogUtility.LogError($"FROST: Aggregated signature unexpected length: {schnorrSignature.Length} hex chars (expected 128)",
                        "FrostMPCService.AggregateSignature");
                    return (null, FrostCeremonyFailureCode.InvalidSignatureLength, $"aggregated signature was {schnorrSignature.Length} hex chars (expected 128)", new List<string>());
                }

                LogUtility.Log($"[FROST MPC] Signature aggregation complete. Schnorr sig: {schnorrSignature.Substring(0, 16)}...", 
                    "FrostMPCService.AggregateSignature");

                return (new FrostSigningResult
                {
                    SessionId = sessionId,
                    MessageHash = messageHash,
                    SchnorrSignature = schnorrSignature,
                    SignatureValid = true, // FROST native library verifies internally before returning
                    CompletionTimestamp = TimeUtil.GetTime(),
                    SignerAddresses = signerAddresses,
                    Threshold = threshold
                }, FrostCeremonyFailureCode.None, string.Empty, new List<string>());
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Signature aggregation error: {ex}", "FrostMPCService.AggregateSignature");
                return (null, FrostCeremonyFailureCode.CoordinatorException, $"aggregation exception: {ApiErrorText.For(ex)}", new List<string>());
            }
        }

        #endregion

        #region Helper Methods

        /// <summary>
        /// Calculate required number of validators based on threshold
        /// </summary>
        private static int GetRequiredValidatorCount(int totalValidators, int thresholdPercentage)
        {
            return (int)Math.Ceiling(totalValidators * (thresholdPercentage / 100.0));
        }


        /// <summary>
        /// FIND-026 Fix: Convert a 1-based participant index to a FROST Identifier hex string.
        /// FROST Identifier is a secp256k1 Scalar serialized as 32 bytes big-endian (64 hex chars).
        /// Participant 1 → "0000000000000000000000000000000000000000000000000000000000000001"
        /// Participant 2 → "0000000000000000000000000000000000000000000000000000000000000002"
        /// This must match the identical logic in FrostStartup.BuildAddressToIdentifierMap.
        /// </summary>
        /// <summary>
        /// The address list whose sorted order gives each signer its DKG identifier. Prefers the coordinator's stored
        /// DKG order, then the contract's DKG participants, then the reachable signers (only correct when every DKG
        /// participant is among them). Contract participants, each counted once, are used only when their count matches
        /// the pubkey package's verifying shares, so a snapshot that differs from the DKG set never replaces the old behaviour.
        /// </summary>
        internal static List<string> ResolveAggregationOrder(
            List<string>? storedOrder,
            List<string>? contractParticipants,
            string pubkeyPackage,
            List<string> signerAddresses,
            out string source)
        {
            if (storedOrder != null && storedOrder.Count > 0)
            {
                source = "stored DKG order";
                return storedOrder;
            }

            // A contract's snapshot is checked against its DKG proof as a set (FrostDkgAttestation.Canonical), so it may
            // repeat an address. The participants are that set: each address once.
            if (contractParticipants != null && FrostDkgAttestation.Canonical(contractParticipants) is var distinct && distinct.Count != contractParticipants.Count)
                contractParticipants = distinct;

            if (contractParticipants != null && contractParticipants.Count > 0)
            {
                var shareCount = CountVerifyingShares(pubkeyPackage);
                if (shareCount == contractParticipants.Count)
                {
                    source = "contract DKG participants";
                    return contractParticipants;
                }
                source = $"signer addresses (contract lists {contractParticipants.Count} participants, pubkey package has {shareCount?.ToString() ?? "unreadable"} verifying shares)";
                return signerAddresses;
            }

            source = "signer addresses (no DKG participant list found)";
            return signerAddresses;
        }

        internal static int? CountVerifyingShares(string pubkeyPackage)
        {
            try
            {
                return (JObject.Parse(pubkeyPackage)["verifying_shares"] as JObject)?.Count;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The contract's DKG participants (ValidatorAddressesSnapshot), from the local DB or State Trei.</summary>
        internal static List<string>? GetContractDkgParticipants(string scUID)
        {
            try
            {
                var localContract = VBTCContractV2.GetContract(scUID);
                if (localContract?.ValidatorAddressesSnapshot != null && localContract.ValidatorAddressesSnapshot.Count > 0)
                    return localContract.ValidatorAddressesSnapshot;

                var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                if (scStateTreiRec == null || string.IsNullOrEmpty(scStateTreiRec.ContractData))
                {
                    // A later key of a watched vault (plan 8.8): its holders, as the re-key recorded them.
                    var key = VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyRow(scUID);
                    return key != null && key.Generation > 0 ? VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.Holders(key) : null;
                }

                var scMain = SmartContractMain.ReadStored(scStateTreiRec);
                var tknz = scMain?.Features?
                    .Where(x => x.FeatureName == FeatureName.TokenizationV2)
                    .Select(x => x.FeatureFeatures)
                    .OfType<TokenizationV2Feature>()
                    .FirstOrDefault();
                return tknz?.ValidatorAddressesSnapshot;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"[FROST MPC] Could not read DKG participants for {scUID}: {ex.Message}", "FrostMPCService.GetContractDkgParticipants");
                return null;
            }
        }

        private static string ParticipantIndexToFrostIdentifier(int participantIndex)
        {
            return participantIndex.ToString("x").PadLeft(64, '0');
        }

        /// <summary>
        /// FIND-026 Fix: Build a lookup from VFX address to FROST Identifier hex string
        /// using participant list ordering. The ordering must be identical to how the signing
        /// session was created (i.e., the SignerAddresses list order from BroadcastSigningStart).
        /// </summary>
        /// <summary>
        /// Build a deterministic mapping from signer addresses to FROST Identifiers.
        /// CRITICAL: Addresses are sorted alphabetically (Ordinal) before assigning identifiers
        /// so that the same set of addresses ALWAYS produces the same mapping, regardless of
        /// input order. This must match FrostStartup.BuildAddressToIdentifierMap exactly.
        /// </summary>
        internal static Dictionary<string, string> BuildAddressToFrostIdentifierMap(List<string> signerAddresses)
        {
            var sorted = signerAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var map = new Dictionary<string, string>();
            for (int i = 0; i < sorted.Count; i++)
            {
                map[sorted[i]] = ParticipantIndexToFrostIdentifier(i + 1); // 1-based
            }
            return map;
        }

        #endregion
    }
}
