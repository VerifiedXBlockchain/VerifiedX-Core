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

            var bonds = ValidatorBond.AllRows(db).Count(r => ValidatorBond.Active(next) && ValidatorBond.Holds(r, next));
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
                });
            }

            return new Figures
            {
                AsOfHeight = tip,
                Bonds = bonds,
                BondedVfx = bonds * ValidatorService.ValidatorRequiredAmount(),
                BridgeLockedSats = locked,
                PublicVaultSats = addresses.Sum(a => a.BitcoinSats),
                RetiredAddressSats = addresses.Where(a => a.Retired).Sum(a => a.BitcoinSats),
                PublicVaultAddresses = addresses,
            };
        }
    }
}
