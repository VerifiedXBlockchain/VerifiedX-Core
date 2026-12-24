using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;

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

        /// <summary>A contract on chain that is not a vault the chain watches, vault or not: its code is not read.</summary>
        private static bool IsUnwatched(string scUID) =>
            SmartContractStateTrei.GetSmartContractHeader(scUID) is { } state && !BtcAttestBalance.IsAttestedVault(state.SmartContractUID);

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
        /// + 1 at admission); null when it is not refused here.
        /// </summary>
        public static string? Refusal(Transaction tx, long height)
        {
            if (tx == null || !Active(height)) return null;
            if (RetiredTypeRefusal(tx, height) is { } retired) return retired;

            // Each vault is judged once, however often the transaction names it: judging one reads its state document,
            // which holds its whole ledger. The first vault found frozen, in the order named, is the one refused, as before.
            var judged = new Dictionary<string, bool>(StringComparer.Ordinal);
            // From ContractTextReadCountHeight no code is read to tell a frozen vault from a contract that is no vault: vBTC moves on
            // neither, and a bridge transaction can name a few hundred.
            var unread = height >= Globals.ContractTextReadCountHeight;
            string Refused(string scUID) =>
                unread ? $"Contract {scUID} is not a vault whose Bitcoin the chain watches. No vBTC can be transferred, withdrawn or bridged from it." : Frozen(scUID);
            bool IsLegacy(string? scUID)
            {
                if (string.IsNullOrEmpty(scUID)) return false;
                if (!judged.TryGetValue(scUID, out var legacy))
                    judged[scUID] = legacy = unread ? IsUnwatched(scUID) : IsLegacyVault(scUID);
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
                try { scUID = JObject.Parse(tx.Data)["ContractUID"]?.ToObject<string?>(); } catch { }
                if (IsLegacy(scUID)) return Refused(scUID!);
            }
            return null;
        }

        private static string Frozen(string scUID) =>
            $"Vault {scUID} was created before Bitcoin attestation and has been frozen since block {Globals.BitcoinAttestationHeight}. Its vBTC can no longer be transferred, withdrawn or bridged.";
    }
}
