using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// The seats that take part in public key ceremonies though the registry does not list them: no registration or heartbeat of
    /// theirs is in its last <see cref="VBTCValidatorRegistry.SCAN_WINDOW"/> blocks, and the seats hear from them all the same
    /// (<see cref="ValidatorSeats.HeardFrom"/>). Which heartbeats blocks carry is up to those who make the blocks, and the chain judges a
    /// ceremony by the seats (<see cref="FrostDkgAttestation.EligibleSet"/>): a leader that asks only the listed ones, and participants that take
    /// part with no other, could not make a key while enough seats answer.
    /// <para>
    /// They are the ones whose share a public key counts (BtcVaultKeys.CheckHealth, BtcVaultKeys.SeatRooms), and so start with it, at
    /// Globals.KeyHoldersBySeatHeight. A key with others is short of holders as it is made: it is due again at once, and the vault moves its
    /// coins, at its owner's cost, each time it is replaced by such another.
    /// </para>
    /// Only whom this node asks and takes part with depends on it: the key made is judged by the chain as any other.
    /// </summary>
    public static class UnlistedSeats
    {
        private static readonly IReadOnlyDictionary<string, VBTCValidator> None = new Dictionary<string, VBTCValidator>();
        private sealed record AtTip(CacheTip Tip, IReadOnlyDictionary<string, VBTCValidator> Seats);
        private static volatile AtTip? _atTip;
        private static readonly object Reading = new();

        /// <summary>
        /// Those seats for a ceremony judged in the block after <paramref name="tip"/>, by address, each with the key its own signature on chain
        /// gives and the address its seat keeps (empty for one that has named none: <see cref="WithAddress"/>). Read once a block, and once more
        /// when its state is applied: at a change point the seats are not there before. None below Globals.KeyHoldersBySeatHeight.
        /// </summary>
        public static IReadOnlyDictionary<string, VBTCValidator> At(long tip)
        {
            if (tip < 0 || tip + 1 < Globals.KeyHoldersBySeatHeight) return None;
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
            if (ValidatorSeats.HeardFrom(tip + 1) is not { Count: > 0 } heard) return None;
            heard.ExceptWith(VBTCValidatorRegistry.GetActiveValidatorsAt(tip).Select(v => v.ValidatorAddress));
            var rows = heard.Select(a => ValidatorSeats.Row(a)).Where(r => r is { IsS3C: false }).Select(r => r!).ToList();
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
            return !Globals.IsChainSynced || At(Globals.LastBlock?.Height ?? -1) is not { Count: > 0 } seats ? listed
                : listed.Concat(seats.Values.Select(WithAddress)).DistinctBy(v => v.ValidatorAddress, StringComparer.Ordinal).ToList();
        }

        /// <summary><paramref name="seat"/> with the address to ask it at: its own on chain, or where the chain keeps none the one this node's list of validators has.</summary>
        internal static VBTCValidator WithAddress(VBTCValidator seat) =>
            !string.IsNullOrEmpty(seat.IPAddress) || VreeService.ContactIp(seat) is not { } ip ? seat
                : new() { ValidatorAddress = seat.ValidatorAddress, IPAddress = ip, FrostPublicKey = seat.FrostPublicKey, LastHeartbeatBlock = seat.LastHeartbeatBlock, IsActive = seat.IsActive };
    }
}
