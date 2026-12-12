using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From the seats' roles height a public key's holders are the seats, so the holders' room is theirs: it is sized by the
    /// seats in force and a key's holder leads there only if it is a seat. It read the registry's active set, which pushed a
    /// key-holding seat the registry had aged out into its vault's requester places and kept a room for validators that
    /// hold no key. Below the height nothing changes.
    /// </summary>
    public partial class SigningRoomTests
    {
        /// <summary>Puts a seat set in force for the next block, from the seats' roles height.</summary>
        private static void SeatsFromNextBlock(IEnumerable<string> members)
        {
            Globals.SeatPopulationHeight = Tip;
            Globals.SeatChangePointBlocks = 1_000_000;
            Globals.SeatRolesHeight = Tip + 1;
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = Tip, Members = members.Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList(),
            });
        }

        [Fact]
        public async Task FromTheSeatsRolesHeight_TheHoldersRoomIsTheSeats_NotTheRegistrysActiveSet()
        {
            var priorHeights = (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatRolesHeight);
            try
            {
                var unseated = NewKey();                 // active in the registry, not a seat
                RegisterAt(20, new[] { unseated });
                var seatOnly = NewKey();                 // a seat the registry does not name
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers.Append(unseated).Append(seatOnly));
                await Deposit(vault.Script, coins: 2, sats: 2_000);
                var (request, pinned) = await Withdraw(vault.Uid, 2 * 0.00002M);
                HoldShare(vault.Uid);
                Serve();

                // Below the height: the registry's active validators, as before.
                Assert.True(FrostSigningAuthorization.LeadsInTheHoldersRoom(unseated.Address, vault.Uid));
                Assert.False(FrostSigningAuthorization.LeadsInTheHoldersRoom(seatOnly.Address, vault.Uid));

                var seats = Signers.Select(s => s.Address).Append(seatOnly.Address).ToList();
                SeatsFromNextBlock(seats);

                Assert.False(FrostSigningAuthorization.LeadsInTheHoldersRoom(unseated.Address, vault.Uid));
                Assert.True(FrostSigningAuthorization.LeadsInTheHoldersRoom(seatOnly.Address, vault.Uid));
                Assert.True(FrostSigningAuthorization.LeadsInTheHoldersRoom(Signers[0].Address, vault.Uid));
                int casters;
                lock (Globals.KnownCastersLock) casters = Globals.KnownCasters.Count;
                Assert.Equal(FrostSessionStorage.SigningRoomForValidators(seats.Count + casters + Globals.BootstrapCasterAddresses.Count),
                    FrostSessionStorage.HoldersRoomNow());

                // Through the signing route: the registry's validator that holds no seat takes one of the vault's requester
                // places, the seat the registry does not name one of the holders' room.
                var byUnseated = await Taken(StartOf(vault.Uid, vault.Script, request.Hash, pinned, unseated, 0));
                var bySeat = await Taken(StartOf(vault.Uid, vault.Script, request.Hash, pinned, seatOnly, 1));
                Assert.True(FrostSessionStorage.SigningSessions[byUnseated.SessionId].LedByRequester);
                Assert.False(FrostSessionStorage.SigningSessions[bySeat.SessionId].LedByRequester);
            }
            finally
            {
                (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatRolesHeight) = priorHeights;
            }
        }
    }
}
