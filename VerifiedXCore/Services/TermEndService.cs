using System.Collections.Concurrent;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>What a validator answers when it is asked to sign the end of the committee's term.</summary>
    public class TermEndSignatureAnswer
    {
        public string SignerAddress { get; set; } = "";
        public string Signature { get; set; } = "";
        /// <summary>It holds an order that ends the term already: asked for (GetTermEnd), not signed again.</summary>
        public bool OrderStands { get; set; }
        public string Refusal { get; set; } = "";
    }

    /// <summary>
    /// The early end of a committee's term: the network side of <see cref="TermEnd"/>. Electors that hold the proof collect the others'
    /// signatures and send the order to every elector and to the committee. Every node, wallets too, asks a few seats for
    /// one now and then, and more often while finality stands still, blocks come slowly or are dated far back, goes back to the end of the term when its chain is past it, and waits there for the block
    /// that carries the election. Nothing here decides what a block means.
    /// </summary>
    public static class TermEndService
    {
        private const int TickMs = 5_000;
        internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(4);
        /// <summary>The most bytes of an order: a signature for every seat a list may name.</summary>
        internal const int MaxOrderBytes = 1024 * 1024;
        /// <summary>The most bytes of a height.</summary>
        private const int MaxHeightBytes = 64;
        /// <summary>How often a node asks for orders while there may be one, and how many seats, drawn at random.</summary>
        internal const long PullSeconds = 30;
        /// <summary>
        /// How often while nothing says so: that a committee leaves a reserve's call out of blocks only validators see (<see cref="ReserveCallsLeftOut"/>).
        /// A node the order did not reach is then a few blocks past the end of the term, not on the old committee's branch for good.
        /// </summary>
        internal const long QuietPullSeconds = 120;
        internal const int PullFrom = 3;
        /// <summary>The electors collect in turn by their rank at the checkpoint: this many at once, the next ones this much later.</summary>
        internal const int CollectorsAtOnce = 5;
        internal const long CollectorsTurnSeconds = 30;
        private const long CollectAgainSeconds = 15;
        private const long RewindAgainSeconds = 60;
        /// <summary>How long a seat may take to say which blocks lie below the elected one on another branch. Another seat is asked at the next turn.</summary>
        internal const int BranchSeconds = 60;
        /// <summary>
        /// How long one seat may be the only one this node takes blocks from. Then its other sources are back, and the next seat goes on from
        /// the height reached. One seat, its way down counted, so leaves a node more than <see cref="VreeElection.ElectSeconds"/> of
        /// <see cref="BackAgainSeconds"/> to stand still and elect; several in a row may leave it less. (Tests lower it.)
        /// </summary>
        internal static long HeldSeconds = 120;

        private static long _nextPull, _nextQuietPull, _nextCollect, _nextRewind, _provenSince = -1, _slowThrough = -1;
        private static volatile Mine? _mine;
        /// <summary>The last time this node was taken back for a branch (<see cref="TakeBranchBelowAsync"/>): the block below the elected one there, how far back, and when.</summary>
        private sealed record WentBack(string For, long Height, long At);
        private static volatile WentBack? _wentBack;
        /// <summary>How long it is not taken back again after that: twice the stall in which electors sign an election.</summary>
        internal const long BackAgainSeconds = 2 * VreeElection.ElectSeconds;
        private sealed record Mine(string Address, string Text, string Signature);

        internal static void ResetForTests()
        {
            TermEnd.ResetForTests();
            _nextPull = _nextQuietPull = _nextCollect = _nextRewind = 0;
            ReserveCallsLeftOut.ResetForTests();
            _provenSince = _slowThrough = -1;
            _mine = null;
            _wentBack = null;
        }

        /// <summary>The loop of every node.</summary>
        public static Task RunAsync() => PausableLoop.RunAsync(TickAsync, TickMs, "TermEndService.RunAsync");

        internal static async Task TickAsync()
        {
            if (!Globals.IsChainSynced || Globals.IsResyncing || Globals.LastBlock is not { } tip || !TermEnd.Active(TermEnd.EndsAtFor(tip.Height))) return;
            using var unit = DbBackgroundWork.Enter(); // closing the stores waits for it
            if (!unit.Entered) return;
            await AtTheEndAsync();
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress)) await ReserveCallsLeftOut.PassOnAsync();
            await PullAsync();
            if (!DbBackgroundWork.CloseRequested) await CollectAsync();
        }

        private static async Task<string?> GetAsync(string ip, string path, int maxBytes)
        {
            if (!InputValidationHelper.IsPeerIPAddress(ip)) return null;
            try { return await NodeHttp.GetForShortReplyAsync($"http://{ip}:{Globals.ValAPIPort}/valapi/validator/{path}", timeout: ReplyTimeout, maxBytes: maxBytes); }
            catch { return null; }
        }

        private static T? Parsed<T>(string? body) where T : class
        {
            if (string.IsNullOrEmpty(body) || body == "0") return null;
            try { return BoundedJson.Parse(body, BoundedJson.ValidatorApi, typeof(T)).ToObject<T>(); }
            catch { return null; }
        }

        /// <summary>A block as a seat serves it, held to the bounds of a block posted to this node before any of it is built.</summary>
        private static async Task<Block?> BlockAsync(string ip, long height)
        {
            var body = await GetAsync(ip, $"GetBlock/{height}", NodeHttp.MaxBlockAnswerBytes);
            return string.IsNullOrEmpty(body) || body == "0" || ProofUtility.ServedBlockRefusal(body) != null ? null : BlockFrom(body);
        }

        /// <summary>A block from the text a node serves it as, or null.</summary>
        internal static Block? BlockFrom(string text)
        {
            try { return JsonConvert.DeserializeObject<Block>(text, JsonSecurityHelper.PeerObjectSettings); }
            catch { return null; }
        }

        // ── Signing and collecting ──────────────────────────────────────────────────────────────

        /// <summary>GetTermEndSignature: this validator's signature on the end of the term at a checkpoint, or why not. A read: what it signs is the same for every asker.</summary>
        public static TermEndSignatureAnswer AnswerSignature(long checkpoint)
        {
            var (self, key, publicKey) = VreeService.LocalKey();
            if (string.IsNullOrEmpty(self) || key == null) return new TermEndSignatureAnswer { Refusal = "this node has no validator key" };
            if (TermEnd.SignRefusal(checkpoint, self, out _) is { } refusal)
                return new TermEndSignatureAnswer { SignerAddress = self, Refusal = refusal, OrderStands = TermEnd.Standing() != null };
            var text = TermEnd.Text(checkpoint, BlockchainData.GetBlockHashByHeight(checkpoint)!);
            if (_mine is { } mine && mine.Address == self && mine.Text == text) return new TermEndSignatureAnswer { SignerAddress = self, Signature = mine.Signature };
            var signature = SignatureService.CreateSignature(text, key, publicKey);
            if (signature == "ERROR") return new TermEndSignatureAnswer { SignerAddress = self, Refusal = "signing failed" };
            _mine = new Mine(self, text, signature);
            CasterLogUtility.Log($"TERM-END: signed the end of this committee's term before block {TermEnd.EndsAtFor(checkpoint)}: {TermEnd.ProofAgainst(Globals.LastBlock.Height)}.", "VREE");
            return new TermEndSignatureAnswer { SignerAddress = self, Signature = signature };
        }

        /// <summary>
        /// An elector that would sign asks the others. In turn by rank, so that a network that holds the proof is not asked by all of
        /// itself at once, and a few at a time, so that some who only ask and give nobody the order hold nothing up.
        /// </summary>
        internal static async Task CollectAsync()
        {
            var self = VreeService.LocalKey().Address;
            if (string.IsNullOrEmpty(self)) return;
            var checkpoint = FinalityVote.HeightOf(FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height));
            if (TermEnd.SignRefusal(checkpoint, self, out var electors) != null) { _provenSince = -1; return; }
            var now = TermEnd.Seconds();
            if (_provenSince < 0) _provenSince = now;
            if (now < _nextCollect) return;
            var hash = BlockchainData.GetBlockHashByHeight(checkpoint)!;
            var place = VreeElection.Ranked(hash, electors!.Counted).IndexOf(self);
            if (now - _provenSince < place / CollectorsAtOnce * CollectorsTurnSeconds) return;
            _nextCollect = now + CollectAgainSeconds;

            var text = TermEnd.Text(checkpoint, hash);
            var signatures = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            if (AnswerSignature(checkpoint) is { Signature.Length: > 0 } mine) signatures[self] = mine.Signature;
            var holders = new ConcurrentBag<string>();
            await Task.WhenAll(electors.Counted.Where(a => a != self).Select(async address =>
            {
                if (VreeService.ContactIp(electors.Epoch.Electors[address]) is not { } ip) return;
                var answer = Parsed<TermEndSignatureAnswer>(await GetAsync(ip, $"GetTermEndSignature/{checkpoint}", NodeHttp.MaxPeerReplyBytes));
                if (answer == null || answer.SignerAddress != address) return;
                if (answer.OrderStands) holders.Add(ip);
                else if (!string.IsNullOrEmpty(answer.Signature) && SignatureService.VerifySignature(address, text, answer.Signature)) signatures[address] = answer.Signature;
            }));
            // One that holds an order signs no other: the one it holds is what is missing here.
            if (!holders.IsEmpty) await AskAsync(holders.OrderBy(_ => Random.Shared.Next()).Take(PullFrom));
            if (TermEnd.Standing() != null || signatures.Count < electors.Epoch.RatifyNeeded) return;

            var order = new TermEndOrder
            {
                Checkpoint = checkpoint, CheckpointHash = hash, EndsAt = TermEnd.EndsAtFor(checkpoint),
                Signatures = signatures.OrderBy(s => s.Key, StringComparer.Ordinal).Take(electors.Epoch.RatifyNeeded)
                    .Select(s => new RecordSignature { SignerAddress = s.Key, Signature = s.Value }).ToList(),
            };
            if (Take(order) is { } refusal) { CasterLogUtility.Log($"TERM-END: the order collected here is not kept: {refusal}.", "VREE"); return; }
            await AnnounceAsync(order, electors);
        }

        /// <summary>Sends an order to the electors and the committee once. Whoever it does not reach asks for it (<see cref="PullAsync"/>).</summary>
        private static async Task AnnounceAsync(TermEndOrder order, TermEnd.Electors electors)
        {
            var json = JsonConvert.SerializeObject(order);
            var committee = CasterMembershipStore.GetForHeight(Globals.LastBlock.Height + 1)?.Casters.Select(c => c.PeerIP?.Replace("::ffff:", "")) ?? Enumerable.Empty<string?>();
            var ips = electors.Epoch.Electors.Where(e => e.Key != Globals.ValidatorAddress).Select(e => VreeService.ContactIp(e.Value)).Concat(committee)
                .Where(ip => InputValidationHelper.IsPeerIPAddress(ip)).Distinct().ToList();
            await Task.WhenAll(ips.Select(async ip =>
            {
                try { await NodeHttp.PostWithoutReadingAsync($"http://{ip}:{Globals.ValAPIPort}/valapi/validator/AnnounceTermEnd", json, timeout: ReplyTimeout); } catch { }
            }));
        }

        /// <summary>AnnounceTermEnd, and every other way an order comes: keeps it when it holds. Returns why not ("known" for one held already), or null.</summary>
        public static string? Take(TermEndOrder? order)
        {
            if (!TermEnd.Keep(order, out var refusal)) return refusal;
            var note = $"two thirds of the electors ended this committee's term before block {order!.EndsAt} (checkpoint {order.Checkpoint}): it kept finality votes or a reserve account's call out of blocks, made blocks far too slowly, or dated them far back. {(TermEnd.Standing() != null ? "An election follows there." : "This node goes over to the chain with the election once a seat has it.")}";
            CasterLogUtility.Log($"TERM-END: {note}", "VREE");
            ConsoleWriterService.Output($"[Validators] {note}");
            return null;
        }

        /// <summary>GetTermEnd: the order this node follows, or else the newest it kept, that ends a term above a height. None it gave up.</summary>
        public static TermEndOrder? Serve(long above) =>
            TermEnd.Standing() is { } standing && standing.EndsAt > above ? standing
            : TermEnd.Kept().Where(k => !k.GivenUp && k.Order.EndsAt > above).Select(k => k.Order).FirstOrDefault();

        // ── Asking for orders, and for the block that answers one ───────────────────────────────

        private static async Task AskAsync(IEnumerable<string> ips)
        {
            if (Finality.FinalThrough() is not long final) return;
            await Task.WhenAll(ips.Select(async ip =>
            {
                if (Parsed<TermEndOrder>(await GetAsync(ip, $"GetTermEnd/{Math.Max(0, final)}", MaxOrderBytes)) is { } order) Take(order);
            }));
        }

        /// <summary>
        /// Whether the electors may be ending a term because blocks come too slowly or are dated far back: this node waited half as long for the last
        /// ones as one that signs, or took them half as long after their dates, or cannot say, and from then on for as many blocks as an order signed there
        /// leaves the committee. It can make them on time, and date them right, once it knows of the order, and a node that heard of none would go on with it past the end.
        /// </summary>
        private static bool MayBeSlow(long tip)
        {
            if (!(TermEnd.LastBlocksTook(tip) <= TermEnd.SlowSeconds / 2) || TermEnd.LastBlocksDatedBack(tip) > TermEnd.DatedBackSeconds / 2) _slowThrough = TermEnd.EndsAtFor(tip);
            return tip <= _slowThrough;
        }

        /// <summary>
        /// While finality stands still, blocks come slowly or are dated far back, or an order waits for its election, and now and then without any of it
        /// (<see cref="QuietPullSeconds"/>): asks a few seats for the order they hold, and for the
        /// block that carried an election on their chain since the order's checkpoint: at the end of the term, or before it where the
        /// committee stopped earlier. That branch is the chain, whatever this node's peers go on with. Also after this node
        /// gave the order up.
        /// </summary>
        internal static async Task PullAsync()
        {
            var now = TermEnd.Seconds();
            if (now < _nextPull) return;
            _nextPull = now + PullSeconds;
            var tip = Globals.LastBlock.Height;
            var waiting = TermEnd.Unanswered();
            if (!MayBeSlow(tip) && waiting.Count == 0 && !(Finality.LastFinal() is { } final && FinalityVote.EpochOf(tip) - final.Epoch >= Globals.FinalityCensorshipEpochs) && now < _nextQuietPull) return;
            _nextQuietPull = now + QuietPullSeconds;
            var seats = SeatIps(tip + 1);
            await AskAsync(seats);
            if (waiting.Count == 0) return;
            var above = waiting.Min(o => o.Checkpoint);
            foreach (var ip in seats)
            {
                if (DbBackgroundWork.CloseRequested) return;
                if (!long.TryParse(await GetAsync(ip, $"GetElectionAbove/{above}", MaxHeightBytes), out var elected)) continue;
                if (waiting.Find(o => o.Checkpoint < elected && elected <= o.EndsAt) is { } order && await TakeElectedAsync(order, await BlockAsync(ip, elected), ip)) return;
            }
        }

        /// <summary>A few seats drawn at random, at the addresses they announced on chain, or at those this node's directory has.</summary>
        private static List<string> SeatIps(long height)
        {
            var set = ValidatorSeats.SetInForceAt(height);
            if (set == null) return new List<string>();
            var kept = set.MemberAddresses;
            return Enumerable.Range(0, set.Members.Count).Where(i => set.Members[i] != Globals.ValidatorAddress).OrderBy(_ => Random.Shared.Next())
                .Select(i => VreeService.ContactIp(new Bitcoin.Models.VBTCValidator { ValidatorAddress = set.Members[i], IPAddress = (kept != null && i < kept.Count ? kept[i] : null) ?? "" }))
                .OfType<string>().Where(InputValidationHelper.IsPeerIPAddress).Distinct().Take(PullFrom).ToList();
        }

        /// <summary>
        /// Takes the block that carries the election after an order: as the next block when this node is there, by a reorg from the seat
        /// that served it when this node's chain went on. Its election and its committee's certificate are judged first, and the
        /// block in full as any other. Also when this node has a block of that hash there: the election is not in the hash, and
        /// it has the block without it. When the seat's branch parts from this node's before that block, the blocks below it come first
        /// (<see cref="TakeBranchBelowAsync"/>). Not while another recovery runs, whose sources these would replace.
        /// </summary>
        internal static async Task<bool> TakeElectedAsync(TermEndOrder order, Block? block, string ip)
        {
            if (block?.MembershipRecord == null || block.Height <= order.Checkpoint || block.Height > order.EndsAt || block.GetBlockHash() != block.Hash) return false;
            if (Globals.LastBlock.Height < block.Height - 1 || BlockchainData.GetBlockHashByHeight(block.Height - 1) != block.PrevHash)
            {
                if (!await TakeBranchBelowAsync(order, block, ip)) return false;
                // Another way may have brought the elected block too meanwhile: this node does not go back for the one it has.
                if (Holds(block.Height, block.Hash) && BlockchainData.GetBlockByHeight(block.Height)?.MembershipRecord?.RecordHash == block.MembershipRecord.RecordHash) return true;
            }
            if (VreeElection.JudgeCarried(block) != VreeElection.CarriedVerdict.Valid || !ConsensusCertificateVerifier.VerifyOrNotRequired(block)) return false;
            if (Globals.LastBlock.Height == block.Height - 1)
            {
                ForkRecoveryUtility.ApproveIfCertified(block); // or a caster holds it against the round it last had here
                return await BlockValidatorService.ValidateBlock(block, false);
            }
            if (ForkRecoveryUtility.IsRecoveryInProgress) return false;
            using var sources = RecoverySourcePolicy.Hold(new[] { ip }, Array.Empty<string>());
            if (sources == null) return false;
            // The blocks above it come from the seat, for as long as it may be the only one: the download would go on while it gives one now and then.
            using var limit = new Timer(_ => BlockDownloadService.RequestAbort(), null, HeldSeconds * 1_000, 1_000);
            return await ForkRecoveryUtility.DeepReorgAsync(block.Height, block.Hash, ip, "TermEnd", block);
        }

        /// <summary>
        /// Goes over to the branch an elected block stands on, up to the block below it. A committee can certify two blocks at one height, and
        /// the electors elect on the one they hold: a node that holds the other cannot judge the election, and its peers may
        /// all be on that branch. Nothing is asked before enough seats are seen to have elected there (<see cref="VreeElection.SignedForItsParent"/>). Then the seat names
        /// the blocks down to the last common one, which lies at the order's checkpoint or above it, each by the hash the one above
        /// it carries, and this node takes them from there, each judged in full. True when it holds the block below the elected one.
        /// Whether the election holds is known only then, so this node is taken back once in <see cref="BackAgainSeconds"/>, whichever branch it is
        /// shown: elections that do not hold would otherwise do so at every turn, and nobody would stand long enough to elect. Further up the
        /// branch it went over to it may go back at any time, as a seat can give it another block there or stop half way. One seat takes
        /// it up for <see cref="HeldSeconds"/> at most, or it could give it another block at each height and keep it from electing meanwhile.
        /// </summary>
        private static async Task<bool> TakeBranchBelowAsync(TermEndOrder order, Block elected, string ip)
        {
            if (ForkRecoveryUtility.IsRecoveryInProgress || RecoverySourcePolicy.IsActive || !VreeElection.SignedForItsParent(elected, order.Checkpoint)) return false;
            if (await BranchDownAsync(elected.Height - 1, elected.PrevHash, order.Checkpoint, ip) is not { } branch) return false;
            WentBack? last = null;
            return await TakeBranchAsync(branch.Select(b => (b.Height, (string?)b.Hash)), ip, "TermEnd",
                height => (last = _wentBack is { } went && TermEnd.Seconds() - went.At < BackAgainSeconds ? went : null) == null || (last.For == elected.PrevHash && height > last.Height),
                height => _wentBack = new WentBack(elected.PrevHash, height, last?.At ?? TermEnd.Seconds())) == BranchTaken.All // the time counts from the first, or one branch would keep the others out
                && Holds(elected.Height - 1, elected.PrevHash);
        }

        private static bool Holds(long height, string hash) => height <= Globals.LastBlock.Height && BlockchainData.GetBlockHashByHeight(height) == hash;

        /// <summary>A seat's block at a height: the one of this hash, or whichever it has there when none is given.</summary>
        internal static async Task<Block?> NamedAsync(string ip, long height, string? hash) =>
            await BlockAsync(ip, height) is { } b && b.Height == height && b.Hash == (hash ?? b.Hash) && b.GetBlockHash() == b.Hash ? b : null;

        /// <summary>
        /// The blocks of a seat's branch from the one after the last this node has too up to <paramref name="hash"/> at <paramref name="height"/>,
        /// the lowest first, each by the hash the one above it carries. Null when the seat does not name them all, or they part at
        /// <paramref name="floor"/> or below it.
        /// </summary>
        internal static async Task<Stack<(long Height, string Hash)>?> BranchDownAsync(long height, string hash, long floor, string ip)
        {
            // Only the hashes are kept on the way down: a branch is up to a hundred blocks.
            var branch = new Stack<(long Height, string Hash)>();
            var since = System.Diagnostics.Stopwatch.StartNew();
            for (; !Holds(height, hash); height--)
            {
                if (height <= floor || since.Elapsed.TotalSeconds > BranchSeconds || DbBackgroundWork.CloseRequested) return null;
                if (await NamedAsync(ip, height, hash) is not { } block) return null;
                branch.Push((height, hash));
                hash = block.PrevHash;
            }
            return branch;
        }

        /// <summary>How far a node came on a branch (<see cref="TakeBranchAsync"/>).</summary>
        internal enum BranchTaken
        {
            All,
            /// <summary>The time was up, or the seat gave no more of a branch whose hashes were not all known: what was taken is good.</summary>
            PartWay,
            /// <summary>A block named was not given, or one given was not valid here.</summary>
            Broken,
        }

        /// <summary>
        /// Goes over to a seat's <paramref name="branch"/> from the last common block on, each block judged in full.
        /// </summary>
        /// <param name="branch">Its heights, the lowest first, with the hashes when they are known (<see cref="BranchDownAsync"/>). Without one, what the seat has there is taken when it follows on this node's block below.</param>
        /// <param name="mayGoBack">Whether this node may be taken back to take the block at a height.</param>
        /// <param name="wentBack">It was.</param>
        internal static async Task<BranchTaken> TakeBranchAsync(IEnumerable<(long Height, string? Hash)> branch, string ip, string caller, Func<long, bool> mayGoBack, Action<long> wentBack)
        {
            // Another recovery may have begun while the seat was asked.
            if (ForkRecoveryUtility.IsRecoveryInProgress) return BranchTaken.Broken;
            using var sources = RecoverySourcePolicy.Hold(new[] { ip }, Array.Empty<string>());
            if (sources == null) return BranchTaken.Broken;
            var began = TermEnd.Seconds();
            var allNamed = true;
            foreach (var (height, named) in branch)
            {
                allNamed &= named != null;
                if (named != null && Holds(height, named)) continue; // came by another way meanwhile
                if (DbBackgroundWork.CloseRequested || TermEnd.Seconds() - began >= HeldSeconds) return BranchTaken.PartWay;
                var given = await NamedAsync(ip, height, named);
                if (given != null && Holds(height, given.Hash)) continue;
                // Looked at before anything is taken back: only a branch that was named from its top is known to follow on this node's chain.
                if (given is not { } block || !Holds(height - 1, block.PrevHash)) return allNamed ? BranchTaken.Broken : BranchTaken.PartWay;
                var hash = block.Hash;
                if (Globals.LastBlock.Height >= height)
                {
                    if (!mayGoBack(height)) return BranchTaken.Broken;
                    var times = StateData.TimesTakenBack;
                    await ForkRecoveryUtility.DeepReorgAsync(height, hash, ip, caller, block, download: false); // each block above it is asked for here
                    if (StateData.TimesTakenBack != times) wentBack(height);
                }
                else
                {
                    ForkRecoveryUtility.ApproveIfCertified(block);
                    await BlockValidatorService.ValidateBlock(block, false);
                }
                if (!Holds(height, hash)) return BranchTaken.Broken;
            }
            return BranchTaken.All;
        }

        // ── At the end of a term ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Past the end of a term: goes back to it, and waits there for the election (<see cref="TermEnd.StillWaits"/>). A node that
        /// cannot go back that far waits where it is, and follows the chain again like any other when none came.
        /// </summary>
        internal static async Task AtTheEndAsync()
        {
            if (!TermEnd.StillWaits(CannotElect() ? WaitsInVainSeconds : TermEnd.WaitsSeconds) || TermEnd.Standing() is not { } order) return;
            var now = TermEnd.Seconds();
            if (Globals.LastBlock.Height < order.EndsAt || now < _nextRewind) return;
            _nextRewind = now + RewindAgainSeconds;
            await ForkRecoveryUtility.RewindToTermEndAsync(order);
        }

        /// <summary>How long an elector waits at the end of a term when it sees that no election can come there: as long as the first one takes, twice over.</summary>
        internal const long WaitsInVainSeconds = 2 * VreeElection.ElectSeconds;

        /// <summary>
        /// Whether no election can come at the end of the term where this elector waits: by its fresh survey more electors are past the end than one can do
        /// without. They learnt of the order too late to go back (TermEnd.Keep). If the committee stops as well, nobody makes a block until both are
        /// at the same tip again.
        /// </summary>
        private static bool CannotElect() =>
            TermEnd.Standing() is { } order && VreeService.CurrentView() is { } view && VreeService.SurveyedTips(view) is { } tips
            && view.Epoch.Electors.Values.Count(e => ElectorTurns.TipOf(e, tips)?.Height >= order.EndsAt) > view.Epoch.Electors.Count - view.Epoch.RatifyNeeded;
    }
}
