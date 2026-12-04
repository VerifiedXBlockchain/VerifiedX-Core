using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The address this node last saw each key holder at, kept in its own database. A holder that has stopped validating
    /// still has to sign for its keys while they hold coins, but it leaves the active set, and the in-memory list of
    /// validators drops it within hours: leaders then had no address to ask it at, and a replaced key whose holders had
    /// mostly exited could not be signed for. Holders are noted whenever they are seen active, and an entry is kept while
    /// its holder holds a share of a recorded key that still holds coins. Local to the node: nothing on chain reads it.
    /// </summary>
    public static class FrostHolderEndpoints
    {
        public const string Collection = "rsrv_frost_holder_endpoints";
        /// <summary>Entries kept at most; those of holders with no live key are dropped first past it.</summary>
        public const int MaxKept = 5_000;

        public sealed class Endpoint
        {
            [BsonId] public string Address { get; set; } = "";
            public string IPAddress { get; set; } = "";
            public DateTime SeenAtUtc { get; set; }
        }

        private static ILiteCollection<Endpoint>? Rows() => DbContext.DB_vBTC?.GetCollection<Endpoint>(Collection);

        /// <summary>Notes where these validators are now (an active validator's own registered address).</summary>
        public static void Note(IEnumerable<VBTCValidator> seen)
        {
            var rows = Rows();
            if (rows == null) return;
            foreach (var v in seen)
                if (!string.IsNullOrEmpty(v.ValidatorAddress) && !string.IsNullOrEmpty(v.IPAddress))
                    rows.Upsert(new Endpoint { Address = v.ValidatorAddress, IPAddress = v.IPAddress, SeenAtUtc = DateTime.UtcNow });
            if (rows.Count() <= MaxKept) return;
            var live = FrostHolderIdentity.LiveHolders();
            foreach (var stale in rows.FindAll().Where(e => !live.Contains(e.Address)).OrderBy(e => e.SeenAtUtc).Take(rows.Count() - MaxKept).ToList())
                rows.Delete(stale.Address);
        }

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
