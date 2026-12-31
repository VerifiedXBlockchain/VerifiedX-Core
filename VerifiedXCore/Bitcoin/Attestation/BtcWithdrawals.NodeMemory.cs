namespace VerifiedXCore.Bitcoin.Attestation
{
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// Tests only: what this node keeps in memory to read the attestation state faster is let go, as a restarted node, or another
        /// thread, starts without it: the kept payments and their views and indexes, the large vaults' answers and reads since marks, the
        /// vaults' key-row counts and key versions, the views' pinned sets, the bridge locks, the report signer sets and the active
        /// validators. A block's or a transaction's own work in progress (its budget, its charges, its notes) is not: called between
        /// transactions and at a block's start, the state a block leaves must be the same with it as without it.
        /// </summary>
        internal static void ForgetNodeMemoryForTests()
        {
            ForgetLargeVaultReads();
            _indexes = null;
            lock (_viewPinnedLock) _viewPinned = null;
            KeptPaymentsCache.ForgetAll();
            KeptFixedRows.Forget();
            BtcAttestStore.ForgetKeptCountsForTests();
            VaultFigureReads.ForgetJudgedForTests();
            lock (_markedKeys) _markedKeys.Clear();
            BtcAttestStore.NoteScriptsWritten(); // every vault's key versions, and what is kept under the store's (AllKeysVersion)
            GiveBackLocks.Forget();
            BtcReportSignatures.ForgetSignerSets();
            Services.VBTCValidatorRegistry.ForgetForTests();
        }
    }
}
