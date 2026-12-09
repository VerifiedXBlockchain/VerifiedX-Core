using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// The figures a reader needs to judge what secures vBTC (trust model of 3 December 2026, section 7, "Published
    /// figures"): the bonded stake, the Bitcoin locked for vBTC.b, and every public vault address with the Bitcoin at it,
    /// its threshold and its holders. Read from chain state alone (the bond rows, the bridge locks, the vault keys and
    /// coins the chain has attested), never from this node's wallet, so every node shows the same figures at the same
    /// height. Read-only: nothing here changes what a block means.
    /// </summary>
    public static partial class SecurityFigures
    {
        public sealed class VaultAddress
        {
            public string SmartContractUID { get; set; } = "";
            public string DepositAddress { get; set; } = "";
            public int Generation { get; set; }
            public bool Retired { get; set; }
            public int Holders { get; set; }
            public int Threshold { get; set; }
            /// <summary>Bitcoin the chain holds as unspent or pinned at this address, in sats.</summary>
            public long BitcoinSats { get; set; }
            /// <summary>How many of the key's holders are seats in force (null before the seats are kept).</summary>
            public int? HoldersInP { get; set; }
        }

        /// <summary>One seat, or one address waiting to join or leave.</summary>
        public sealed class SeatEntry
        {
            public string Address { get; set; } = "";
            /// <summary>Blocks its bond has been funded for (null when it holds no funded bond).</summary>
            public long? AgeBlocks { get; set; }
            public long AgedAtHeight { get; set; }
            /// <summary>Its place in the queue it is in, from 1 (null for a seat, and for a suspended seat's leave, which is not paced).</summary>
            public int? Place { get; set; }
            /// <summary>A suspended seat's request to leave: served at the next change point, ahead of the paced requests and outside their limit.</summary>
            public bool? LeavesAtNextChangePoint { get; set; }
            /// <summary>For a request to leave: the block that mined it, and whether it is a declaration of S3C.</summary>
            public long? LeaveRequestedAtHeight { get; set; }
            public bool? LeaveToS3C { get; set; }
        }

        /// <summary>The seats (ValidatorSeats), from SeatPopulationHeight: who is in P, who waits, and the ceremony stop.</summary>
        public sealed class SeatFigures
        {
            /// <summary>The change point whose set is in force for the next block.</summary>
            public long ChangePointHeight { get; set; }
            public int N { get; set; }
            public int Reference { get; set; }
            public bool CeremoniesStopped { get; set; }
            /// <summary>Bonded VFX that is not a seat's: S3C validators, suspended seats, aged bonds still queued, young bonds.</summary>
            public decimal BondedVfxOutsideP { get; set; }
            public List<SeatEntry> Seats { get; set; } = new();
            public List<SeatEntry> JoinQueue { get; set; } = new();
            public List<SeatEntry> LeaveQueue { get; set; } = new();
            public List<SeatEntry> Suspended { get; set; } = new();
        }

        public sealed class Figures
        {
            public long AsOfHeight { get; set; }
            /// <summary>The operators the seats declared (null before the seats are kept): see <see cref="OperatorFigures"/>.</summary>
            public OperatorFigures? Operators { get; set; }
            /// <summary>Validator bonds that hold their stake for the next block.</summary>
            public int Bonds { get; set; }
            public decimal BondedVfx { get; set; }
            /// <summary>The Bitcoin locked for vBTC.b: every lock not unlocked, less what has been drawn from it.</summary>
            public long BridgeLockedSats { get; set; }
            /// <summary>Bitcoin at public vault addresses, retired ones included, in sats.</summary>
            public long PublicVaultSats { get; set; }
            /// <summary>Of that, the Bitcoin at retired addresses (keys replaced and not yet swept).</summary>
            public long RetiredAddressSats { get; set; }
            public List<VaultAddress> PublicVaultAddresses { get; set; } = new();
            /// <summary>The seats, from SeatPopulationHeight (null before).</summary>
            public SeatFigures? Seats { get; set; }
            /// <summary>The ceiling on the Bitcoin locked for vBTC.b, from SeatRolesHeight (null before), and how far the pool is above it.</summary>
            public long? BridgeCeilingSats { get; set; }
            public long? BridgeExcessSats { get; set; }
        }

        /// <summary>
        /// The figures as chain state holds them at the node's tip, all read from one applied state: block validation and
        /// application hold BlockValidatorService.ValidateBlockSemaphore, which this takes for the read, and nothing is read
        /// while a fork recovery rewinds state. Null when the node is busy with either for longer than <paramref name="wait"/>.
        /// </summary>
        public static async Task<Figures?> ComputeAsync(TimeSpan wait)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (VerifiedXCore.Utilities.ForkRecoveryUtility.IsRecoveryInProgress) return null;
                // The operators are read from committed blocks before the state is held: the first read of the window can
                // take many blocks from the store, and block validation does not wait on it. The tip they were read at is
                // checked under the lock; a block applied meanwhile has them read again (the window is kept, so quickly).
                var before = Globals.LastBlock;
                var (height, hash) = (before?.Height ?? 0, before?.Hash ?? "");
                var operators = Operators(height);
                AfterOperatorsReadForTests?.Invoke();
                if (!await VerifiedXCore.Services.BlockValidatorService.ValidateBlockSemaphore.WaitAsync(wait)) return null;
                try
                {
                    if (VerifiedXCore.Utilities.ForkRecoveryUtility.IsRecoveryInProgress) return null;
                    var tip = Globals.LastBlock;
                    if ((tip?.Height ?? 0) != height || (tip?.Hash ?? "") != hash) continue;
                    var figures = Compute();
                    figures.Operators = operators;
                    return VerifiedXCore.Utilities.ForkRecoveryUtility.IsRecoveryInProgress || figures.AsOfHeight != (Globals.LastBlock?.Height ?? 0) ? null : figures;
                }
                finally
                {
                    VerifiedXCore.Services.BlockValidatorService.ValidateBlockSemaphore.Release();
                }
            }
            return null;   // blocks kept arriving: the caller is told to ask again
        }

        /// <summary>Test hook: runs between the operators' read and taking the lock, where a block may be applied.</summary>
        internal static Action? AfterOperatorsReadForTests;

        /// <summary>The figures as chain state holds them at the node's tip; the caller keeps the state still (<see cref="ComputeAsync"/>).</summary>
        internal static Figures Compute()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            var next = tip + 1;
            var db = BtcAttestStore.Db;

            var bondRows = ValidatorBond.AllRows(db).Where(r => ValidatorBond.Active(next) && ValidatorBond.Holds(r, next)).ToList();
            var bonds = bondRows.Count;
            var seatSet = ValidatorSeats.Active(next) ? ValidatorSeats.SetInForceAt(next, db) : null;
            var inP = seatSet == null ? null : new HashSet<string>(seatSet.Members, StringComparer.Ordinal);
            var locked = VBTCBridgeLockState.GetCollection().Find(x => !x.IsUnlocked).Sum(x => Math.Max(0L, x.AmountSats - x.UnlockedAmountSats));

            // A coin with no script recorded is at its vault's first script, as BtcAttestStore.ScriptRowOfCoin reads it.
            var held = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins)
                .Find(c => c.Status == VaultCoinStatus.Unspent || c.Status == VaultCoinStatus.Pinned)
                .Select(c => (Script: BtcAttestStore.ScriptRowOfCoin(c, db)?.ScriptHex, c.ValueSats))
                .Where(x => !string.IsNullOrEmpty(x.Script))
                .GroupBy(x => x.Script!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.ValueSats), StringComparer.OrdinalIgnoreCase);

            var addresses = new List<VaultAddress>();
            foreach (var key in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll()
                         .OrderBy(k => k.SmartContractUID, StringComparer.Ordinal).ThenBy(k => k.Generation))
            {
                var vault = VBTCChainView.GetVault(key.SmartContractUID);
                if (vault?.Feature?.IsS3C == true) continue; // S3C vaults are their owners' matter, not the seats'
                addresses.Add(new VaultAddress
                {
                    SmartContractUID = key.SmartContractUID,
                    DepositAddress = key.DepositAddress,
                    Generation = key.Generation,
                    Retired = key.RetiredAtVfxHeight > 0,
                    Holders = BtcVaultKeys.Holders(key).Count,
                    Threshold = BtcVaultKeys.MinSigners(key),
                    BitcoinSats = held.TryGetValue(key.ScriptHex, out var sats) ? sats : 0,
                    HoldersInP = inP == null ? null : BtcVaultKeys.Holders(key).Count(inP.Contains),
                });
            }

            long? ceiling = BridgeLockCeiling.Active(next) ? BridgeLockCeiling.CeilingSats(next) : null;
            return new Figures
            {
                AsOfHeight = tip,
                Bonds = bonds,
                BondedVfx = bonds * ValidatorService.ValidatorRequiredAmount(),
                BridgeLockedSats = locked,
                PublicVaultSats = addresses.Sum(a => a.BitcoinSats),
                RetiredAddressSats = addresses.Where(a => a.Retired).Sum(a => a.BitcoinSats),
                PublicVaultAddresses = addresses,
                Seats = seatSet == null ? null : Seats(seatSet, bondRows, next, db),
                BridgeCeilingSats = ceiling,
                BridgeExcessSats = ceiling == null ? null : Math.Max(0L, locked - ceiling.Value),
            };
        }

        private static SeatFigures Seats(SeatSetRow set, List<ValidatorBondRow> heldBonds, long next, LiteDB.LiteDatabase db)
        {
            var bondOf = heldBonds.ToDictionary(b => b.Address, StringComparer.Ordinal);
            long? Age(string address) => bondOf.TryGetValue(address, out var b) && b.FundedSinceHeight != 0 ? next - b.FundedSinceHeight : null;
            var rows = ValidatorSeats.AllRows(db).ToList();
            var rowOf = rows.GroupBy(r => r.Address, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var members = new HashSet<string>(set.Members, StringComparer.Ordinal);
            return new SeatFigures
            {
                ChangePointHeight = set.ChangePointHeight,
                N = set.Members.Count,
                Reference = set.Reference,
                CeremoniesStopped = ValidatorSeats.CeremoniesStoppedAt(next, db),
                BondedVfxOutsideP = heldBonds.Count(b => !members.Contains(b.Address)) * ValidatorService.ValidatorRequiredAmount(),
                Seats = set.Members.Select(a => new SeatEntry
                {
                    Address = a, AgeBlocks = Age(a), AgedAtHeight = rowOf.TryGetValue(a, out var row) ? row.AgedAtHeight : 0,
                }).ToList(),
                JoinQueue = rows.Where(r => r.State == SeatState.Queued).OrderBy(r => r.AgedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal)
                    .Select((r, i) => new SeatEntry { Address = r.Address, AgeBlocks = Age(r.Address), AgedAtHeight = r.AgedAtHeight, Place = i + 1 }).ToList(),
                // In the order ValidatorSeats.Step serves them: a suspended seat's request at the next change point, unpaced;
                // then the seats' requests by the block that mined them, at the leave pace.
                LeaveQueue = rows.Where(r => r.LeaveRequestedAtHeight > 0 && r.State == SeatState.Suspended).OrderBy(r => r.LeaveRequestedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal)
                    .Select(r => new SeatEntry
                    {
                        Address = r.Address, AgeBlocks = Age(r.Address), AgedAtHeight = r.AgedAtHeight, LeavesAtNextChangePoint = true,
                        LeaveRequestedAtHeight = r.LeaveRequestedAtHeight, LeaveToS3C = r.LeaveToS3C,
                    })
                    .Concat(rows.Where(r => r.LeaveRequestedAtHeight > 0 && r.State == SeatState.Seat).OrderBy(r => r.LeaveRequestedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal)
                        .Select((r, i) => new SeatEntry
                        {
                            Address = r.Address, AgeBlocks = Age(r.Address), AgedAtHeight = r.AgedAtHeight, Place = i + 1,
                            LeaveRequestedAtHeight = r.LeaveRequestedAtHeight, LeaveToS3C = r.LeaveToS3C,
                        })).ToList(),
                Suspended = rows.Where(r => r.State == SeatState.Suspended).OrderBy(r => r.Address, StringComparer.Ordinal)
                    .Select(r => new SeatEntry { Address = r.Address, AgeBlocks = Age(r.Address), AgedAtHeight = r.AgedAtHeight }).ToList(),
            };
        }
    }
}
