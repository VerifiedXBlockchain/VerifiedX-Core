using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The seats that count for a public key ceremony though the registry does not list them: no registration or heartbeat of
    /// theirs is in its last <see cref="VBTCValidatorRegistry.SCAN_WINDOW"/> blocks. Which ones blocks carry is up to those who make
    /// the blocks, and the chain judges a ceremony by the seats alone (<see cref="FrostDkgAttestation.EligibleSet"/>): a leader that
    /// asks only the listed ones, and participants that take part with no other, could not make a key the chain takes while enough seats
    /// answer. Each has the key its own signature on chain gives and the address its seat keeps. Only whom this node asks and
    /// takes part with depends on it: the key made is judged by the chain as any other.
    /// </summary>
    public static class UnlistedSeats
    {
        private static readonly IReadOnlyDictionary<string, VBTCValidator> None = new Dictionary<string, VBTCValidator>();
        private sealed record AtTip(CacheTip Tip, IReadOnlyDictionary<string, VBTCValidator> Seats);
        private static volatile AtTip? _atTip;
        private static readonly object Reading = new();

        /// <summary>
        /// Those seats for a ceremony judged in the block after <paramref name="tip"/>, by address, read once a block (and once more when
        /// its state is applied: at a change point the seats are not there before). None below Globals.SeatRolesHeight, where the
        /// registry's validators are the ones that count. The address is empty for a seat that has named none since
        /// Globals.SeatRollCallHeight, from which its row keeps it (<see cref="WithAddresses"/>).
        /// </summary>
        public static IReadOnlyDictionary<string, VBTCValidator> At(long tip)
        {
            if (tip < 0 || tip + 1 < Globals.SeatRolesHeight) return None;
            static IReadOnlyDictionary<string, VBTCValidator>? Kept(CacheTip now) => _atTip is { } kept && kept.Tip.Same(now) ? kept.Seats : null;
            var now = CacheTip.Current();
            if (now.Height != tip || string.IsNullOrEmpty(now.Hash)) return Read(tip);
            if (Kept(now) is { } known) return known;
            lock (Reading)                                                         // the first read finds each seat's key in a block of its own: once is enough
            {
                now = CacheTip.Current();
                if (now.Height == tip && Kept(now) is { } read) return read;
                var seats = Read(tip);
                if (now.Height == tip && CacheTip.Current().Same(now)) _atTip = new AtTip(now, seats);
                return seats;
            }
        }

        private static IReadOnlyDictionary<string, VBTCValidator> Read(long tip)
        {
            if (ValidatorSeats.SetInForceAt(tip + 1)?.Members is not { Count: > 0 } members) return None;
            var listed = VBTCValidatorRegistry.GetActiveValidatorsAt(tip).Select(v => v.ValidatorAddress).ToHashSet(StringComparer.Ordinal);
            var rows = members.Where(a => !listed.Contains(a)).Select(a => ValidatorSeats.Row(a)).Where(r => r is { IsS3C: false }).Select(r => r!).ToList();
            if (rows.Count == 0) return None;
            var keys = BaseSignerSetPolicy.OwnKeysOf(rows);
            var found = rows.Where(r => keys.ContainsKey(r.Address)).Select(r => new VBTCValidator
            {
                ValidatorAddress = r.Address, IPAddress = r.LastIPAddress ?? "", FrostPublicKey = keys[r.Address], LastHeartbeatBlock = r.LastSignOfLifeHeight, IsActive = true,
            });
            return ValidatorBond.CeremonyEligible(found, tip + 1).ToDictionary(v => v.ValidatorAddress, StringComparer.Ordinal);
        }

        /// <summary>The validator the registry lists under <paramref name="address"/>, or such a seat at the tip; null when it is neither, or the node is not synced.</summary>
        public static VBTCValidator? Find(string? address)
        {
            if (string.IsNullOrEmpty(address)) return null;
            return VBTCValidatorRegistry.GetValidator(address)
                ?? (Globals.IsChainSynced && At(Globals.LastBlock?.Height ?? -1).TryGetValue(address, out var seat) ? seat : null);
        }

        /// <summary>
        /// The validators the registry lists, and such seats at the tip, each with the address to ask it at: whom a share of a key, which any of
        /// them may hold, is backed up with. Nobody while the node is not synced.
        /// </summary>
        public static List<VBTCValidator> WithListed()
        {
            var listed = VBTCValidatorRegistry.GetActiveValidators();
            return !Globals.IsChainSynced || WithAddresses(Globals.LastBlock?.Height ?? -1) is not { Count: > 0 } seats ? listed
                : listed.Concat(seats).DistinctBy(v => v.ValidatorAddress, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Those seats at <paramref name="tip"/>, each with the address to ask it at (<see cref="WithAddress"/>, else <see cref="AddressesOnChain"/>).
        /// For whoever asks them, not for a request from outside: the blocks may be searched.
        /// </summary>
        internal static List<VBTCValidator> WithAddresses(long tip)
        {
            var seats = At(tip).Values.Select(WithAddress).ToList();
            var without = seats.Where(v => string.IsNullOrEmpty(v.IPAddress)).Select(v => v.ValidatorAddress).ToList();
            if (without.Count == 0) return seats;
            var named = AddressesOnChain(without, tip);
            return seats.Select(v => named.TryGetValue(v.ValidatorAddress, out var ip) ? Asked(v, ip) : v).ToList();
        }

        /// <summary>
        /// The address the chain has for each of <paramref name="validators"/> with a seat: the one the seat keeps; while seats keep none yet, for
        /// such a seat at <paramref name="tip"/> the one it named last, looked up in the blocks back to it the first time.
        /// </summary>
        internal static Dictionary<string, string> AddressesOnChain(IEnumerable<string> validators, long tip)
        {
            var named = new Dictionary<string, string>(StringComparer.Ordinal);
            var without = new List<ValidatorSeatRow>();
            var seats = At(tip);
            foreach (var row in validators.Distinct(StringComparer.Ordinal).Select(a => ValidatorSeats.Row(a)))
                if (!string.IsNullOrEmpty(row?.LastIPAddress)) named[row.Address] = row.LastIPAddress;
                else if (row != null && seats.ContainsKey(row.Address)) without.Add(row);
            if (without.Count > 0)
                foreach (var (address, ip) in BaseSignerSetPolicy.AddressesOf(without, Math.Max(0, tip - VBTCValidatorRegistry.SCAN_WINDOW), tip)) named[address] = ip;
            return named;
        }

        /// <summary><paramref name="seat"/> with the address to ask it at: its own on chain, or where the chain keeps none the one this node's list of validators has.</summary>
        internal static VBTCValidator WithAddress(VBTCValidator seat) =>
            !string.IsNullOrEmpty(seat.IPAddress) || VreeService.ContactIp(seat) is not { } ip ? seat : Asked(seat, ip);

        private static VBTCValidator Asked(VBTCValidator seat, string ip) =>
            new() { ValidatorAddress = seat.ValidatorAddress, IPAddress = ip, FrostPublicKey = seat.FrostPublicKey, LastHeartbeatBlock = seat.LastHeartbeatBlock, IsActive = seat.IsActive };
    }
}
