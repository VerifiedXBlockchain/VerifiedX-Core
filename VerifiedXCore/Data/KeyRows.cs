using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>A key that is not known to be on disk: whoever asked for it is told so, and is given no address for it.</summary>
    public sealed class KeyNotSavedException : IOException
    {
        public KeyNotSavedException(string why, Exception? inner = null) : base($"The key was not saved: {why}", inner) { }
    }

    /// <summary>
    /// Saves the rows that hold a key (wallet, reserve, Bitcoin and HD accounts, the keystore, shielded wallets, vault key
    /// shares). What is paid to an address whose key was lost is lost, so such a row is on disk before anyone is told of it.
    /// </summary>
    internal static class KeyRows
    {
        /// <summary>
        /// Makes the write (one that throws when it fails, not one of the Safe forms) and returns once it is on disk. Throws
        /// <see cref="KeyNotSavedException"/> when that is not certain. The stores do not close while it runs, and once they
        /// are closing it writes nothing.
        /// </summary>
        internal static void Save(LiteDatabase? db, Action write)
        {
            using var unit = DbBackgroundWork.Enter();
            if (!unit.Entered) throw new KeyNotSavedException("the node is closing.");
            try { write(); }
            catch (KeyNotSavedException) { throw; }
            catch (Exception ex) { throw new KeyNotSavedException(ex.Message, ex); }
            if (StoreCheckpoint.OnDisk(db) is { } why) throw new KeyNotSavedException($"{why}.");
        }

        /// <summary>As <see cref="Save(LiteDatabase, Action)"/>, for an update of a row that must be there.</summary>
        internal static void SaveChange(LiteDatabase? db, Func<bool> update) =>
            Save(db, () => { if (!update()) throw new KeyNotSavedException("its row is gone."); });
    }
}
