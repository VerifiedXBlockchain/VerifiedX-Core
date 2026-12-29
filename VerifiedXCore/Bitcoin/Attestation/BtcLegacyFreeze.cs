using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// What ends at the enforcement height, <see cref="Globals.BitcoinAttestationHeight"/>
    /// (docs/PLAN-vBTC-Bitcoin-Attestation.md, 8.2 and 8.4).
    ///
    /// A vault created before the recording height is not watched: the chain has no record of its Bitcoin, so an
    /// owner debit on it can only be judged the old way, by the block producer's word. From the enforcement height
    /// such a vault is frozen: nothing debits a balance on it, for the owner or for a holder. People move to a vault
    /// created after the recording height before then; what is left on an old vault stays there. Two settlements still
    /// move vBTC between holders inside such a vault, leaving its total unchanged: a reserve's delayed send that falls due
    /// after the height, and a reserve's Recover() sweep to its recovery address; the new holder can take nothing off it.
    ///
    /// The bridge follows: no exit to Bitcoin and no unlock back to VFX may draw on a lock that belongs to such a
    /// vault (an unlock would hand somebody vBTC on a frozen vault).
    ///
    /// The transactions that only the old way of working needs are refused for every vault from the same height:
    /// the owner-sent withdrawal completion, the cancellation vote, and the caster-sent bridge exit completion.
    /// (Watched vaults never accept the first two; see <see cref="BtcWithdrawals"/>.)
    ///
    /// From <see cref="Globals.ContractTextReadCountHeight"/> a watched vault whose code does not read as the vault on record is frozen
    /// too (<see cref="IsFrozenForItsCode"/>).
    /// </summary>
    public static class BtcLegacyFreeze
    {
        public static bool Active(long height) => BtcAttestRules.Enforced(height);

        /// <summary>A vBTC V2 vault the chain does not watch.</summary>
        public static bool IsLegacyVault(string? scUID)
        {
            if (string.IsNullOrEmpty(scUID)) return false;
            var state = SmartContractStateTrei.GetSmartContractHeader(scUID);
            return state != null && VBTCService.IsVbtcV2ContractHeader(state) && !BtcAttestBalance.IsAttestedVault(state.SmartContractUID);
        }

        /// <summary>
        /// Whether a contract is frozen in the block at <paramref name="height"/>: nothing debits a balance on it, and neither an exit nor an
        /// unlock draws on its locks. From <see cref="Globals.ContractTextReadCountHeight"/> no code is read to tell a frozen older vault from a
        /// contract that is no vault: vBTC moves on neither, and a bridge transaction can name a few hundred. With <paramref name="unread"/>
        /// none is read at all: a vault whose own code has yet to be (<see cref="IsFrozenForItsCode"/>) is added to it, and not taken as frozen.
        /// </summary>
        public static bool IsFrozen(string? scUID, long height, List<string>? unread = null)
        {
            if (!Active(height) || string.IsNullOrEmpty(scUID)) return false;
            if (height < Globals.ContractTextReadCountHeight) return IsLegacyVault(scUID);
            if (SmartContractStateTrei.GetSmartContractHeader(scUID) is not { } state) return false;
            if (!BtcAttestBalance.IsAttestedVault(state.SmartContractUID)) return true;
            if (unread == null || !HasCodeToRead(state.SmartContractUID, height)) return IsFrozenForItsCode(state.SmartContractUID, height);
            unread.Add(state.SmartContractUID);
            return false;
        }

        /// <summary>
        /// From <see cref="Globals.ContractTextReadCountHeight"/>: whether the watched vault <paramref name="scUID"/> (its id as state has it),
        /// made from <see cref="Globals.StoredReadBudgetHeight"/> on and before that height, is frozen because its code does not read as the
        /// vault on record. In those blocks the judgement of a creation and its apply could read the same code differently, so the vault that
        /// is watched may not be the one that was judged. From the height a judged read stops where the two could part: one that finds the vault with
        /// the deposit address on record found it when it was judged too. A vault made before or from then is never read for this, and a
        /// network that gives both heights the same one has none in between.
        ///
        /// The code is read once, within the limits of a judged read and a budget of its own, and the answer is kept by the code. A read the
        /// limits stop is an answer, and does not refuse the transaction being judged, which need not name the vault: a bridge
        /// plan looks at every vault with a lock. No block counts these reads, so they are made ahead of the height (<see cref="KeepReadAheadAsync"/>).
        /// </summary>
        internal static bool IsFrozenForItsCode(string? scUID, long height) => CodeOf(scUID, height) is { } vault && !(Kept(vault) ?? ReadsAsOnRecord(vault, height));

        /// <summary>Whether <see cref="IsFrozenForItsCode"/> would read the vault's code: it has not on this node yet.</summary>
        internal static bool HasCodeToRead(string? scUID, long height) => CodeOf(scUID, height) is { } vault && Kept(vault) == null;

        /// <summary>How long after one pass the next looks for vaults made since (<see cref="KeepReadAheadAsync"/>). (Tests lower it.)</summary>
        internal static int ReadAheadEveryMs = 30_000;

        /// <summary>
        /// Reads the code of every vault made between the two heights that this node has not read yet, from its start and until the second
        /// height is reached and a pass from then on missed none: a vault's code can take half a second, and a block that names many whose
        /// code no node had read would hold up every node at once, at the height or after a start. The answers are those a block at the
        /// height gives; one that is not here yet is read when it is asked for. Ends at once on a network with no height in between.
        /// </summary>
        public static async Task KeepReadAheadAsync()
        {
            while (Globals.StoredReadBudgetHeight < Globals.ContractTextReadCountHeight)
            {
                var last = (Globals.LastBlock?.Height ?? 0) >= Globals.ContractTextReadCountHeight; // then no more are made, and those that were are in state
                // The list, and each vault's code, is one unit of background work, so a close of the stores waits for one of them at most. A
                // fault of this node is no answer, and nothing is kept of it: the next pass reads again, or whoever asks. A pass that missed
                // one, for a fault or for a close under way, is not the last, nor is one that met a state being restored or rebuilt: that
                // lists none of the vaults, or not all, and nothing fails, so each unit asks for it before and after its read.
                var missed = false;
                void Unit(Action read)
                {
                    void Whole() => missed |= !StateTreiStatusService.IsSynced();
                    try { if (!VerifiedXCore.Data.DbBackgroundWork.Run(() => { Whole(); read(); Whole(); })) missed = true; }
                    catch (Exception ex) { missed = true; ErrorLogUtility.LogError($"A vault's code could not be read ahead: {ex.Message}", "BtcLegacyFreeze.KeepReadAheadAsync()"); }
                }
                var vaults = new List<string>();
                Unit(() => vaults = BtcAttestStore.VaultsWithAKeyMadeBetween(Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight));
                foreach (var vault in vaults)
                    Unit(() => IsFrozenForItsCode(vault, Globals.ContractTextReadCountHeight));
                if (last && !missed) return;
                await Task.Delay(ReadAheadEveryMs);
            }
        }

        /// <summary>The code of a watched vault made between the two heights, with the deposit address on record; null for any other.</summary>
        private static (string Code, string Address)? CodeOf(string? scUID, long height)
        {
            var from = Globals.ContractTextReadCountHeight;
            if (height < from || Globals.StoredReadBudgetHeight >= from || BtcAttestStore.ScriptRowsForVault(scUID).FirstOrDefault() is not { } made
                || made.CreatedAtVfxHeight < Globals.StoredReadBudgetHeight || made.CreatedAtVfxHeight >= from) return null;
            return (SmartContractStateTrei.GetSmartContractHeader(scUID!)?.ContractData ?? "", made.DepositAddress);
        }

        private static readonly TwoGenerationCache<string, bool> _readsAsOnRecord = new(4_096, StringComparer.Ordinal);

        private static string KeyOf((string Code, string Address) vault) => LedgerIntegrityRules.BodyDigest(vault.Code) + "|" + vault.Address;

        private static bool? Kept((string Code, string Address) vault) => _readsAsOnRecord.TryGet(KeyOf(vault), out var kept) ? kept : null;

        private static bool ReadsAsOnRecord((string Code, string Address) vault, long height)
        {
            var reads = false;
            using (ContractReadScope.Begin(height, ContractReadScope.ForItself))
                try
                {
                    var timeless = LedgerIntegrityRules.ContractCodeIsTimeless(vault.Code, out var fault);
                    if (fault != null) throw LedgerIntegrityRules.CodeNotRead(fault); // (also a lack of memory over code past the limits of a body)
                    if (timeless && SmartContractMain.GenerateSmartContractInMemory(vault.Code) is { } read)
                        reads = LedgerIntegrityRules.VaultCodeIsPlain(read) && VBTCService.VaultFeature(read)?.DepositAddress?.Trim() == vault.Address;
                }
                catch (ContractReadLimitException) { }
                // Code that fails is no vault's. Not kept, as VBTCService.IsVbtcV2Contract keeps none; a fault of this node is passed on.
                catch (Exception ex) when (!VBTCService.DecompileFaultIsNodeLocal(ex) && !VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { return false; }
            _readsAsOnRecord.Set(KeyOf(vault), reads);
            return reads;
        }

        /// <summary>
        /// The refusal of a transaction whose kind is no longer accepted from the enforcement height, read from its type
        /// alone (no state), or null: the first check of <see cref="Refusal"/>, for rules that read state before it.
        /// </summary>
        public static string? RetiredTypeRefusal(Transaction tx, long height)
        {
            if (tx == null || !Active(height)) return null;
            switch (tx.TransactionType)
            {
                case TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE:
                    return $"Withdrawal completion transactions are no longer accepted (from block {Globals.BitcoinAttestationHeight}): a withdrawal is completed when Bitcoin shows its transaction.";
                case TransactionType.VBTC_V2_WITHDRAWAL_VOTE:
                    return $"Cancellation votes are no longer accepted (from block {Globals.BitcoinAttestationHeight}).";
                case TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE:
                    return $"Bridge exit completion transactions are no longer accepted (from block {Globals.BitcoinAttestationHeight}): an exit is completed when Bitcoin shows its transaction.";
                // Nor failures: an older vault's exit still open at the freeze may have been paid by its signers, and a
                // failure freed its burn to be exited again from watched vaults (fifth review, round 20).
                case TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL:
                    return $"Bridge exit failure transactions are no longer accepted (from block {Globals.BitcoinAttestationHeight}).";
            }
            return null;
        }

        /// <summary>
        /// Why a transaction is refused at <paramref name="height"/> (the block's height in block validation, the tip
        /// + 1 at admission); null when it is not refused here. <paramref name="unread"/>: as for <see cref="IsFrozen"/>, every vault
        /// this would have read the code of until one refused; it is refused for none of them yet.
        /// </summary>
        public static string? Refusal(Transaction tx, long height, List<string>? unread = null)
        {
            if (tx == null || !Active(height)) return null;
            if (RetiredTypeRefusal(tx, height) is { } retired) return retired;

            // Each vault is judged once, however often the transaction names it: judging one reads its state document,
            // which holds its whole ledger. The first vault found frozen, in the order named, is the one refused, as before.
            var judged = new Dictionary<string, bool>(StringComparer.Ordinal);
            string Refused(string scUID) =>
                height < Globals.ContractTextReadCountHeight ? Frozen(scUID)
                : BtcAttestBalance.IsAttestedVault(SmartContractStateTrei.GetSmartContractHeader(scUID)?.SmartContractUID)
                    ? $"The code of contract {scUID} does not read as the vault whose Bitcoin the chain watches. No vBTC can be transferred, withdrawn or bridged from it."
                    : $"Contract {scUID} is not a vault whose Bitcoin the chain watches. No vBTC can be transferred, withdrawn or bridged from it.";
            bool IsLegacy(string? scUID)
            {
                if (string.IsNullOrEmpty(scUID)) return false;
                if (!judged.TryGetValue(scUID, out var legacy))
                    judged[scUID] = legacy = IsFrozen(scUID, height, unread);
                return legacy;
            }

            foreach (var (key, _) in SameBlockDebitGuard.GetDebits(tx, height))
                if (key.Kind == SameBlockDebitGuard.LedgerKind.VbtcV2 && IsLegacy(key.ContractUid)) return Refused(key.ContractUid);

            // Neither an exit to Bitcoin nor an unlock back to VFX may draw on the locks of a frozen vault. The vault
            // is the one the lock's own record names, whatever the transaction says.
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC || tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
                || tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_UNLOCK)
            {
                try
                {
                    var data = JObject.Parse(tx.Data);
                    var allocations = data["Allocations"] is JArray listed
                        ? listed.ToObject<List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>>() ?? new()
                        : new List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>();
                    var vaults = allocations
                        .Select(a => VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.GetByLockId(a.LockId)?.SmartContractUID ?? a.SmartContractUID)
                        .Append(VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.GetByLockId(data["LockId"]?.ToObject<string?>() ?? "")?.SmartContractUID)
                        .Append(data["ContractUID"]?.ToObject<string?>());
                    foreach (var vault in vaults)
                        if (IsLegacy(vault)) return Refused(vault!);
                }
                // What the transaction says that cannot be read is no vault here; a fault of this node's disk while a
                // vault is decompiled is passed on (VBTCService.DecompileFaultIsNodeLocal), not read as "not frozen", and so is
                // a fault of this node's store while a lock's record is read (StateData.IsNodeLocalFault).
                catch (Exception ex) when (!VBTCService.DecompileFaultIsNodeLocal(ex) && !VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { }
            }

            if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL)
            {
                string? scUID = null;
                try { scUID = VerifiedXCore.Utilities.TextReads.ObjectParse(tx.Data)["ContractUID"]?.ToObject<string?>(); } catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
                if (IsLegacy(scUID)) return Refused(scUID!);
            }
            return null;
        }

        private static string Frozen(string scUID) =>
            $"Vault {scUID} was created before Bitcoin attestation and has been frozen since block {Globals.BitcoinAttestationHeight}. Its vBTC can no longer be transferred, withdrawn or bridged.";
    }
}
