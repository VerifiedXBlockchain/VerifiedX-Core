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
            /// <summary>
            /// From Globals.UnsweptResponseHeight (null before): keys not yet swept that a holder who left still has a share
            /// of, 150,000 blocks or more after its exit; from 204,000 blocks each is marked published, its Bitcoin counted
            /// as held by an adversary's share. Their addresses stay watched.
            /// </summary>
            public List<VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.KeyPastExit>? KeysHeldPastExit { get; set; }
            /// <summary>
            /// From Globals.DrawnCommitteeHeight (null before): the committee rotations' seeds, the last one's source (Bitcoin,
            /// Emergency, Anchor, or None) and how many rotations in a row drew without their Bitcoin seed.
            /// </summary>
            public VreeElection.RotationSeedReadout? RotationSeeds { get; set; }
        }

        /// <summary>
        /// The figures as chain state holds them at the node's tip, all read from one applied state. They are read once a
        /// tip and served from that read to every caller until the next block, so a caller costs the node nothing more. The
        /// read never takes BlockValidatorService.ValidateBlockSemaphore: a block is never held up behind it. It waits until
        /// no block is being validated or applied, reads, and is kept only when no block began or landed meanwhile (else it
        /// reads again). Nothing is read while a fork recovery rewinds state. Null when the node is busy with either for
        /// longer than <paramref name="wait"/>.
        /// </summary>
        public static async Task<Figures?> ComputeAsync(TimeSpan wait)
        {
            if (VerifiedXCore.Utilities.ForkRecoveryUtility.IsRecoveryInProgress) return null;
            var tip = Globals.LastBlock;
            var key = (Height: tip?.Height ?? 0, Hash: tip?.Hash ?? "", Db: (object)BtcAttestStore.Db);
            Task<Figures?> read;
            lock (CacheLock)
            {
                if (_cached is { } c && ReferenceEquals(c.Key.Db, key.Db))
                {
                    if (Same(c.Key, key)) return c.Figures;
                    // A block is made the tip before its state is applied (BlockchainData.AddBlock, then ApplyStateAsync): while
                    // it is in hand the state is still that of the tip before it, whose figures these are.
                    if (BlockBusy && c.Key.Height == key.Height - 1 && c.Key.Hash == (tip?.PrevHash ?? "")) return c.Figures;
                }
                // One read at a time, shared by every caller until it is done: it reads again at a newer tip by itself.
                if (_reading is { } r && ReferenceEquals(r.Db, key.Db) && !r.Read.IsCompleted) read = r.Read;
                else
                {
                    read = Task.Run(() => ReadAsync(wait));
                    _reading = (key.Db, read);
                }
            }
            return await read;
        }

        private static readonly object CacheLock = new();
        private static ((long Height, string Hash, object Db) Key, Figures Figures)? _cached;
        private static (object Db, Task<Figures?> Read)? _reading;

        /// <summary>The same tip of the same state store (a restore or a test opens another).</summary>
        private static bool Same((long Height, string Hash, object Db) a, (long Height, string Hash, object Db) b) =>
            a.Height == b.Height && a.Hash == b.Hash && ReferenceEquals(a.Db, b.Db);

        /// <summary>A block is being validated or applied (or state rebuilt under the same lock).</summary>
        private static bool BlockBusy => VerifiedXCore.Services.BlockValidatorService.ValidateBlockSemaphore.CurrentCount == 0;

        /// <summary>Milliseconds between looks at whether the block in hand is done.</summary>
        private const int BusyPollMs = 25;

        private static async Task<Figures?> ReadAsync(TimeSpan wait)
        {
            var deadline = DateTime.UtcNow + wait;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (VerifiedXCore.Utilities.ForkRecoveryUtility.IsRecoveryInProgress) return null;
                // The operators are read from committed blocks first: the first read of the window can take many blocks from
                // the store. The tip they were read at is checked after the state is read; a block applied meanwhile has them
                // read again (the window is kept, so quickly).
                var before = Globals.LastBlock;
                var (height, hash) = (before?.Height ?? 0, before?.Hash ?? "");
                var db = (object)BtcAttestStore.Db;
                var operators = Operators(height);
                AfterOperatorsReadForTests?.Invoke();
                while (BlockBusy)
                {
                    if (DateTime.UtcNow >= deadline) return null;
                    await Task.Delay(BusyPollMs);
                }
                if (!AtTip(height, hash)) continue;
                var figures = Compute();
                figures.Operators = operators;
                if (VerifiedXCore.Utilities.ForkRecoveryUtility.IsRecoveryInProgress) return null;
                // A block that began while the state was read is still in hand; one that landed moved the tip. Either way
                // the read may mix two states, and is done again.
                if (BlockBusy || !AtTip(height, hash) || figures.AsOfHeight != height) continue;
                lock (CacheLock) _cached = ((height, hash, db), figures);
                return figures;
            }
            return null;   // blocks kept arriving: the caller is told to ask again
        }

        private static bool AtTip(long height, string hash) =>
            (Globals.LastBlock?.Height ?? 0) == height && (Globals.LastBlock?.Hash ?? "") == hash;

        /// <summary>Test hook: forget the figures read, as at the next block.</summary>
        internal static void ForgetForTests() { lock (CacheLock) { _cached = null; _reading = null; } }

        /// <summary>Test hook: runs between the operators' read and the state's, where a block may be applied.</summary>
        internal static Action? AfterOperatorsReadForTests;

        /// <summary>The figures as chain state holds them at the node's tip; the caller checks the state held still (<see cref="ComputeAsync"/>).</summary>
        internal static Figures Compute()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            var next = tip + 1;
            var db = BtcAttestStore.Db;

            // Finish the bond read before Holds can wait for another reader to build the key index.
            var bondRows = ValidatorBond.Active(next)
                ? ValidatorBond.AllRows(db).Where(r => !r.Released).ToList()
                : new List<ValidatorBondRow>();
            bondRows.RemoveAll(r => !ValidatorBond.Holds(r, next, db));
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
                KeysHeldPastExit = next >= Globals.UnsweptResponseHeight ? BtcVaultKeys.HeldPastExit(next, db) : null,
                RotationSeeds = VreeElection.RotationSeeds(tip, db),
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
                CeremoniesStopped = ValidatorSeats.CeremoniesStoppedAt(next, db, countLeaving: true),
                BondedVfxOutsideP = heldBonds.Count(b => !members.Contains(b.Address)) * ValidatorService.ValidatorRequiredAmount(),
                Seats = set.Members.Select(a => new SeatEntry
                {
                    Address = a, AgeBlocks = Age(a), AgedAtHeight = rowOf.TryGetValue(a, out var row) ? row.AgedAtHeight : 0,
                }).ToList(),
                JoinQueue = ValidatorSeats.InQueueOrder(rows, next)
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
