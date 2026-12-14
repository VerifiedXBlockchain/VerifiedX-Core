using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SlashBurnHeight a slashed holder's key share counts as gone from the block after its slash, before the change
    /// point that ejects it from P: under the healthy-holder rule (its bond holds nothing) and under the rooms rule (a seat in
    /// force, but gone), so its keys fall due at the next health check. N, b, f and the spare stay those of the set in force
    /// until the change point. The re-key it causes neither picks it as a participant nor counts it in the participation
    /// needed. Driven through BtcVaultKeys.CheckHealth, the step block application runs every HealthCheckBlocks.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BtcVaultKeysSlashedHolderTests : IDisposable
    {
        private const long At = 20_000;
        private const long Gate = 19_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly (long, long, long, long, long, long) _priorSeats = (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks,
            Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.PairMoveLastBlocks);
        private readonly (long, long, long) _priorGates = (Globals.ValidatorBondHeight, Globals.SlashBurnHeight, Globals.VbtcV2DkgAttestationHeight);

        public BtcVaultKeysSlashedHolderTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"slashedholder_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.SeatPopulationHeight = 0;
            Globals.SeatChangePointBlocks = 100;
            Globals.SeatRolesHeight = 100;
            Globals.SeatWatchBlocks = 500;
            Globals.RekeyBudgetBlocks = 200;
            Globals.PairMoveLastBlocks = 1_000_000;
            Globals.SlashBurnHeight = Gate;
        }

        public void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatRolesHeight, Globals.SeatChangePointBlocks, Globals.SeatWatchBlocks, Globals.RekeyBudgetBlocks, Globals.PairMoveLastBlocks) = _priorSeats;
            (Globals.ValidatorBondHeight, Globals.SlashBurnHeight, Globals.VbtcV2DkgAttestationHeight) = _priorGates;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>
        /// <paramref name="n"/> seats in force around <see cref="At"/>: registered in the chain, funded, with a recent sign of
        /// life, each with a bond funded long enough to be aged for a ceremony; with <paramref name="bonds"/> the bonds' rules
        /// are in force.
        /// </summary>
        private static List<string> Seats(int n, bool bonds)
        {
            Globals.ValidatorBondHeight = bonds ? 1 : long.MaxValue;
            var seats = Enumerable.Range(0, n).Select(i => $"xSeat{i:D3}").ToList();
            BlockchainData.GetBlocks().InsertSafe(new Block
            {
                Height = At - 50, Hash = $"h{At - 50}",
                Transactions = seats.Select((a, i) => new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = a, ToAddress = a, Hash = "r" + i,
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = a, IPAddress = "10.0.0.1", FrostPublicKey = "", IsS3C = false }),
                }).ToList(),
            });
            foreach (var a in seats)
            {
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = a, Balance = 5_010M, Nonce = 0 });
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = a, BondedAtHeight = 4_000, FundedSinceHeight = 5_000 });
                DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection)
                    .Upsert(new ValidatorSeatRow { Address = a, State = SeatState.Seat, LastSignOfLifeHeight = At - 50 });
            }
            for (var cp = At - 100; cp <= At + 200; cp += 100)
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = cp, Members = seats.OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = n });
            return seats;
        }

        private static void Slash(string address, long at)
        {
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            var row = bonds.FindById(address);
            row.SlashedAtHeight = at;
            bonds.Upsert(row);
        }

        private static void Key(string uid, string script, List<string> holders, int threshold)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = "xMinter", OwnerAddress = "xMinter",
                ContractData = VbtcTestContracts.VaultContractData(uid, "xMinter", "bc1q" + script, isS3C: false, snapshot: holders),
            });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = uid, DepositAddress = "bc1q" + script, Generation = 0, KeyUID = uid,
                Holders = holders, MinSigners = threshold, CreatedAtVfxHeight = 500,
            });
        }

        private static VaultDepositScriptRow Script(string script) => BtcAttestStore.ScriptRow(script)!;

        /// <summary>
        /// Ten seats (too few for the rooms): a key of four that signs with three can spare one. A holder slashed below the
        /// check's block no longer counts there; one slashed in the check's own block counts until the next check.
        /// </summary>
        [Fact]
        public void UnderTheHealthyHolderRule_ASlashedHoldersShare_IsGoneFromTheBlockAfterItsSlash()
        {
            var seats = Seats(10, bonds: true);
            Key("k:1", "aa", seats.Take(4).ToList(), 3);
            Key("k:2", "bb", seats.Skip(4).Take(4).ToList(), 3);
            Slash(seats[0], At - 10);
            Slash(seats[4], At);

            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(3, Script("aa").HealthyHolders);
            Assert.Equal(At, Script("aa").RekeyDueSinceVfxHeight);
            Assert.Equal(4, Script("bb").HealthyHolders);
            Assert.Equal(0, Script("bb").RekeyDueSinceVfxHeight);

            BtcVaultKeys.CheckHealth(At + 100);
            Assert.Equal(3, Script("bb").HealthyHolders);
            Assert.Equal(At + 100, Script("bb").RekeyDueSinceVfxHeight);
        }

        /// <summary>
        /// Sixty seats: b = 19, f = 20, a spare of 3. A key of 55 at the pair's threshold (31) has a signing room of 4; one
        /// holder slashed takes it to 3, at the spare, so the key is due, while the slashed seat is still in the set in force.
        /// Below the gate the mark is not read.
        /// </summary>
        [Fact]
        public void UnderTheRooms_ASlashedSeat_IsGone_BeforeTheChangePointEjectsIt()
        {
            var seats = Seats(60, bonds: false);
            var t = FrostDkgAttestation.PairThreshold(55);
            Key("r:1", "cc", seats.Take(55).ToList(), t);
            Key("r:2", "dd", seats.Skip(5).ToList(), t);
            Slash(seats[0], At - 10);
            Slash(seats[5], At);

            Globals.SlashBurnHeight = long.MaxValue;
            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(0, Script("cc").RekeyDueSinceVfxHeight);

            Globals.SlashBurnHeight = Gate;
            var rooms = BtcVaultKeys.SeatRooms.For(At, null)!;
            Assert.Equal((60, 19, 20, 3), (rooms.N, rooms.B, rooms.F, rooms.Spare));   // P in force, the slashed seat in it
            Assert.Equal(1, rooms.Gone(seats.Take(55)));
            BtcVaultKeys.CheckHealth(At);
            Assert.Equal(At, Script("cc").RekeyDueSinceVfxHeight);
            Assert.Equal(0, Script("dd").RekeyDueSinceVfxHeight);    // slashed by the check's own block: still counts

            BtcVaultKeys.CheckHealth(At + 100);
            Assert.Equal(At + 100, Script("dd").RekeyDueSinceVfxHeight);
        }

        /// <summary>
        /// The re-key an ejection causes: the leader picks its participants from CeremonyEligible and checks first that enough
        /// are reachable (PreCeremonyShortfall), both against the seats that are not slashed, as the contract check counts them
        /// (NEW26_DkgAttestationTests). Twelve seats, two slashed: ten reachable are enough for 90% of ten, not of twelve.
        /// </summary>
        [Fact]
        public void TheReKeyLeader_NeitherPicksNorCountsASlashedSeat()
        {
            var seats = Seats(12, bonds: true);
            Globals.VbtcV2DkgAttestationHeight = 1;
            Globals.LastBlock = new Block { Height = At };
            Slash(seats[0], At - 10);
            Slash(seats[1], At - 10);
            var active = VBTCValidatorRegistry.GetActiveValidatorsAt(At);

            var picked = ValidatorBond.CeremonyEligible(active, At + 1).Select(v => v.ValidatorAddress).ToList();
            Assert.Equal(seats.Skip(2).OrderBy(a => a, StringComparer.Ordinal), picked.OrderBy(a => a, StringComparer.Ordinal));
            Assert.Null(FrostDkgAttestation.PreCeremonyShortfall(10, false, 0));

            Globals.SlashBurnHeight = long.MaxValue;
            Assert.Equal(12, ValidatorBond.CeremonyEligible(active, At + 1).Count);
            Assert.Contains("at least 11 of the 12 eligible validators", FrostDkgAttestation.PreCeremonyShortfall(10, false, 0));
        }
    }
}
