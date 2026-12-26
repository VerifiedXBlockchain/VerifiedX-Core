using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The seats' roll call (from <see cref="Globals.SeatRollCallHeight"/>). Who is online was read from what blocks carried:
    /// a seat with no heartbeat or finality vote in them was suspended, whether it was away or the block committee had left its
    /// messages out. Now the seats say it themselves. A seat that has not heard from another names it in its own heartbeat in
    /// the <see cref="WindowBlocks"/> before a change point, and a seat is suspended there only when more than half of the
    /// reference named it, on top of the condition on chain (ValidatorSeats.Step).
    ///
    /// <list type="bullet">
    /// <item><b>A roll call</b> is a field of the heartbeat (<see cref="HeartbeatField"/>): the change point it is for, and two
    /// lists of members of the set in force there, each a bitmap in hex over the set's order: those not heard from at all, and
    /// those not heard voting. A heartbeat that names nobody carries no field.</item>
    /// <item><b>The last heartbeat counts.</b> A later one before the same change point replaces what an earlier one said, also
    /// when it names nobody. A field that does not have the shape names nobody; a heartbeat is never refused for it.</item>
    /// <item><b>More than half of the reference,</b> not of the seats in force: the reference keeps counting the seats that are
    /// suspended (but for one past its exit clock, <see cref="SeatSetRow.Reference"/>), so a group that has some seats
    /// suspended is no nearer to suspending the rest.</item>
    /// <item>Leaving roll calls out of blocks can only keep a seat in P, or keep it named by those that did not hear from it
    /// earlier in the same window: nobody is named whom more than half of the reference did not miss.</item>
    /// <item><b>For the keys it holds</b> (from <see cref="Globals.KeyHoldersBySeatHeight"/>) a seat named as not heard from at all is gone
    /// long before it could be suspended, and back at its next sign of life, not when a later roll call no longer names it
    /// (<see cref="ValidatorSeats.HeardFrom"/>).</item>
    /// </list>
    /// </summary>
    public static class SeatRollCall
    {
        /// <summary>The heartbeat field a roll call is carried in.</summary>
        public const string HeartbeatField = "RollCall";

        /// <summary>The most blocks before a change point whose heartbeats speak for it: at least two of each validator's regular ones.</summary>
        public const long LongestWindowBlocks = 1_000;

        /// <summary>The blocks before a change point whose heartbeats speak for it: never more than half the way back to the one before.</summary>
        public static long WindowBlocks => Math.Min(LongestWindowBlocks, Globals.SeatChangePointBlocks / 2);

        public static bool Active(long height) => height >= Globals.SeatRollCallHeight;

        /// <summary>What one seat says of the others: bitmaps in hex over the order of the set in force at the change point; null for nobody.</summary>
        public sealed record Statement(long ChangePoint, string? Silent, string? NotVoting);

        /// <summary>The addresses named by more than half of the reference, and those named silent by more than a third of it (ValidatorSeats.SilentForTheirKeys).</summary>
        public sealed record Named(HashSet<string> Silent, HashSet<string> NotVoting, HashSet<string> SilentToMoreThanAThird);

        /// <summary>The change point a heartbeat mined at <paramref name="height"/> speaks for, or null outside every window.</summary>
        public static long? ChangePointJudged(long height)
        {
            if (!Active(height) || !ValidatorSeats.Active(height) || Globals.SeatChangePointBlocks <= 0) return null;
            var next = ValidatorSeats.ChangePointAtOrBelow(height) + Globals.SeatChangePointBlocks;
            return next - height <= WindowBlocks ? next : null;
        }

        /// <summary>The field as a heartbeat carries it.</summary>
        public static JObject ToField(Statement statement)
        {
            var field = new JObject { ["ChangePoint"] = statement.ChangePoint };
            if (statement.Silent != null) field["Silent"] = statement.Silent;
            if (statement.NotVoting != null) field["NotVoting"] = statement.NotVoting;
            return field;
        }

        /// <summary>The members of <paramref name="members"/> in <paramref name="named"/> as a bitmap in lowercase hex, the first member the lowest bit; null for nobody.</summary>
        public static string? Encode(IReadOnlyList<string> members, IReadOnlySet<string> named)
        {
            var bits = new byte[(members.Count + 7) / 8];
            for (var i = 0; i < members.Count; i++)
                if (named.Contains(members[i])) bits[i / 8] |= (byte)(1 << (i % 8));
            return bits.All(b => b == 0) ? null : Convert.ToHexString(bits).ToLowerInvariant();
        }

        /// <summary>The members of <paramref name="members"/> a list of <see cref="Encode"/> names: nobody for null, or a list over another set.</summary>
        public static HashSet<string> Decode(IReadOnlyList<string> members, string? hex)
        {
            var named = new int[members.Count];
            Count(hex, named);
            return members.Where((_, i) => named[i] > 0).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>
        /// What a registration or heartbeat of <paramref name="address"/> mined at <paramref name="height"/> says of the other
        /// seats, or null when it names nobody: it is outside every window, its sender is not in the set in force at the change
        /// point, or the field is absent or not exactly of the shape. Read from the transaction and the seat sets alone.
        /// </summary>
        public static Statement? Read(string? address, string? data, long height, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(data) || ChangePointJudged(height) is not long changePoint) return null;
            Statement said;
            try
            {
                if (ConsensusData.ParseObjectNoDates(data, height)[HeartbeatField] is not JObject field) return null;
                if (field["ChangePoint"] is not { Type: JTokenType.Integer } at || at.Value<long>() != changePoint) return null;
                if (!Text(field["Silent"], out var silent) || !Text(field["NotVoting"], out var notVoting)) return null;
                said = new Statement(changePoint, silent, notVoting);
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or OverflowException or InvalidCastException or FormatException or ArgumentException) { return null; }
            if (said.Silent == null && said.NotVoting == null) return null;
            var members = ValidatorSeats.SetInForceAt(changePoint, db)?.Members;
            if (members == null || members.BinarySearch(address, StringComparer.Ordinal) < 0) return null;
            return IsList(said.Silent, members.Count) && IsList(said.NotVoting, members.Count) ? said : null;
        }

        /// <summary>A field that is text, or absent (null).</summary>
        private static bool Text(JToken? token, out string? text)
        {
            text = token?.Type == JTokenType.String ? token.Value<string>() : null;
            return token == null || text != null;
        }

        /// <summary>Whether <paramref name="hex"/> is a list over <paramref name="members"/> members in its one spelling (or no list).</summary>
        private static bool IsList(string? hex, int members)
        {
            if (hex == null) return true;
            if (hex.Length != (members + 7) / 8 * 2 || !hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
            return members % 8 == 0 || BoundedDecode.Hex(hex, (members + 7) / 8)[^1] >> (members % 8) == 0;
        }

        /// <summary>
        /// Whom the seats' roll calls for <paramref name="changePoint"/> name: the members of the set in force there named by so
        /// many of <paramref name="seats"/> (the rows of the seats that still hold theirs) that they are more than half of its
        /// reference, or more than a third.
        /// </summary>
        public static Named NamedAt(long changePoint, IEnumerable<ValidatorSeatRow> seats, LiteDatabase? db = null)
        {
            var named = new Named(new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
            var set = ValidatorSeats.SetInForceAt(changePoint, db);
            if (set == null) return named;
            var silent = new int[set.Members.Count];
            var notVoting = new int[set.Members.Count];
            foreach (var seat in seats.Where(s => s.RollCallFor == changePoint))
            {
                Count(seat.RollCallSilent, silent);
                Count(seat.RollCallNotVoting, notVoting);
            }
            for (var i = 0; i < set.Members.Count; i++)
            {
                if (silent[i] * 2 > set.Reference) named.Silent.Add(set.Members[i]);
                if (silent[i] * 3 > set.Reference) named.SilentToMoreThanAThird.Add(set.Members[i]);
                if (notVoting[i] * 2 > set.Reference) named.NotVoting.Add(set.Members[i]);
            }
            return named;
        }

        private static void Count(string? hex, int[] counts)
        {
            var bytes = (counts.Length + 7) / 8;
            if (hex?.Length != bytes * 2) return;                                                  // null, or no list over this set
            var bits = BoundedDecode.Hex(hex, bytes);
            for (var i = 0; i < counts.Length; i++)
                if ((bits[i / 8] >> (i % 8) & 1) == 1) counts[i]++;
        }

        /// <summary>
        /// The address a registration or heartbeat announces, read as the registry reads it, or null when it has none a node can
        /// dial. Kept with the seat, so that it stays a candidate for the committee there (VreeElection.BuildEpoch) however long no block carries another.
        /// </summary>
        public static string? AnnouncedAddress(string? data, long height)
        {
            if (string.IsNullOrEmpty(data)) return null;
            try
            {
                var ip = ConsensusData.ParseObjectNoDates(data, height)["IPAddress"]?.ToObject<string>();
                return VreeElection.IsDialable(ip) ? ip : null;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or OverflowException or InvalidCastException or FormatException or ArgumentException) { return null; }
        }
    }
}
