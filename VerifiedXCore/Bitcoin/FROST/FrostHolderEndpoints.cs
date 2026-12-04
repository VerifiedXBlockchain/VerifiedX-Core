using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The address this node last saw each key holder at, kept in its own database. A holder that has stopped validating
    /// still has to sign for its keys while they hold coins, but it leaves the active set, and the in-memory list of
    /// validators drops it within hours: leaders then had no address to ask it at, and a replaced key whose holders had
    /// mostly exited could not be signed for. Active holders are noted every few minutes and whenever they are asked to
    /// sign; past the cap, holders of keys that hold coins are kept longest. Local to the node:
    /// nothing on chain reads it.
    /// </summary>
    public static class FrostHolderEndpoints
    {
        public const string Collection = "rsrv_frost_holder_endpoints";
        /// <summary>
        /// Entries kept at most. Past it the oldest are dropped: first those of addresses that hold no share of a recorded
        /// key, then those whose keys hold no coins, then the rest.
        /// </summary>
        public static int MaxKept { get; internal set; } = 5_000;

        public sealed class Endpoint
        {
            [BsonId] public string Address { get; set; } = "";
            public string IPAddress { get; set; } = "";
            public DateTime SeenAtUtc { get; set; }
        }

        private static ILiteCollection<Endpoint>? Rows() => DbContext.DB_vBTC?.GetCollection<Endpoint>(Collection);

        /// <summary>
        /// Notes where these validators are now (an active validator's own registered address). A row is written only when
        /// it is new, its address changed, or it was last written an hour ago or more.
        /// </summary>
        public static void Note(IEnumerable<VBTCValidator> seen)
        {
            var rows = Rows();
            if (rows == null) return;
            var now = DateTime.UtcNow;
            foreach (var v in seen)
            {
                if (string.IsNullOrEmpty(v.ValidatorAddress) || string.IsNullOrEmpty(v.IPAddress)) continue;
                var known = rows.FindById(v.ValidatorAddress);
                if (known != null && known.IPAddress == v.IPAddress && now - known.SeenAtUtc < TimeSpan.FromHours(1)) continue;
                rows.Upsert(new Endpoint { Address = v.ValidatorAddress, IPAddress = v.IPAddress, SeenAtUtc = now });
            }
            var over = rows.Count() - MaxKept;
            if (over <= 0) return;
            // Kept first: holders of a key that still holds coins, then holders of any recorded key; the oldest go first
            // within each. The table never stays above the cap.
            var live = FrostHolderIdentity.LiveHolders();
            var holders = FrostHolderIdentity.RecordedHolders();
            foreach (var stale in rows.FindAll().OrderBy(e => live.Contains(e.Address) ? 2 : holders.Contains(e.Address) ? 1 : 0).ThenBy(e => e.SeenAtUtc).Take(over).ToList())
                rows.Delete(stale.Address);
        }

        private static DateTime _notedActiveAt = DateTime.MinValue;
        /// <summary>How often <see cref="NoteActiveHolders"/> reads the active set.</summary>
        internal static TimeSpan NoteActiveEvery = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Notes every active validator that holds a share of a recorded vault key, at most once per
        /// <see cref="NoteActiveEvery"/>: a holder's address is known before it exits, whether or not anything was signed
        /// with its key while it was active. Called by the signer loop of every validator and holder.
        /// </summary>
        public static void NoteActiveHolders()
        {
            if (DateTime.UtcNow - _notedActiveAt < NoteActiveEvery) return;
            _notedActiveAt = DateTime.UtcNow;
            var holders = FrostHolderIdentity.RecordedHolders();
            if (holders.Count == 0) return;
            Note(VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators().Where(v => holders.Contains(v.ValidatorAddress)));
        }

        /// <summary>Tests only.</summary>
        internal static void ForgetNotedAtForTests() => _notedActiveAt = DateTime.MinValue;

        /// <summary>
        /// Where to ask each of <paramref name="holders"/> that is not in <paramref name="active"/>: the address the
        /// in-memory validator list still has for it, otherwise the one last noted here.
        /// </summary>
        public static List<VBTCValidator> OfInactive(IEnumerable<string> holders, IReadOnlyCollection<VBTCValidator> active)
        {
            var found = new List<VBTCValidator>();
            var rows = Rows();
            foreach (var holder in holders.Where(a => active.All(r => r.ValidatorAddress != a)).OrderBy(a => a, StringComparer.Ordinal))
            {
                var ip = Globals.NetworkValidators.TryGetValue(holder, out var known) && !string.IsNullOrEmpty(known.IPAddress)
                    ? known.IPAddress
                    : rows?.FindById(holder)?.IPAddress;
                if (!string.IsNullOrEmpty(ip))
                    found.Add(new VBTCValidator { ValidatorAddress = holder, IPAddress = ip, IsActive = true });
            }
            return found;
        }
    }
}
