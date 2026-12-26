using LiteDB;
using VerifiedXCore.Utilities;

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
        /// <param name="undo">
        /// Takes the write out again when it was made and is not known to be on disk: for a row that would be used later although
        /// whoever asked for it was told that it was not saved, and was not given what goes with it.
        /// </param>
        internal static void Save(LiteDatabase? db, Action write, Action? undo = null)
        {
            using var unit = DbBackgroundWork.Enter();
            if (!unit.Entered) throw new KeyNotSavedException("the node is closing.");
            SaveInside(db, write, undo);
        }

        /// <summary>As <see cref="Save"/>, for a caller that keeps the stores from closing itself, over more than one save.</summary>
        internal static void SaveInside(LiteDatabase? db, Action write, Action? undo = null)
        {
            try { write(); }
            catch (KeyNotSavedException) { throw; }
            catch (Exception ex) { throw new KeyNotSavedException(ex.Message, ex); }
            if (StoreCheckpoint.OnDisk(db) is not { } why) return;
            try { undo?.Invoke(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"A key that was not saved ({why}) could not be taken out again: {ex.Message}", "KeyRows.Save()"); }
            throw new KeyNotSavedException($"{why}.");
        }

        /// <summary>As <see cref="Save"/>, for an update of a row that must be there.</summary>
        internal static void SaveChange(LiteDatabase? db, Func<bool> update) =>
            Save(db, () => { if (!update()) throw new KeyNotSavedException("its row is gone."); });
    }
}
