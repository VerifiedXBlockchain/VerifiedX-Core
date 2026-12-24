using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// What a block's contract transactions leave for this node's own wallet to do: reading the code of a contract an address
    /// here received and saving its local copy, or taking the copy away once it is sent on. It is the wallet's record only and
    /// decides nothing a block holds, and reading code can take long, so it runs behind the block: one piece at a time, in the
    /// order the blocks gave them, and a block's apply waits for its own pieces no longer than <see cref="BlockWaitMs"/> in
    /// all. An ordinary contract is read well within that, so the wallet has it when the block is applied, as before.
    ///
    /// At most <see cref="MostWaiting"/> pieces wait. Past that a piece is left out, its address and the contracts its
    /// transaction names are noted, and once the others are done those are brought in line with the state: a burned contract
    /// goes, an evolved one gets its state, one received is read and saved. So is what a piece that failed was about, or one
    /// the stores' close came over, when they take no part of its work.
    /// </summary>
    internal static class WalletContractWork
    {
        /// <summary>The longest one block's apply waits for its pieces, all together.</summary>
        internal const int BlockWaitMs = 1_000;

        /// <summary>The most pieces waiting; each may hold a transaction with a contract's code. (Tests lower it.)</summary>
        internal static int MostWaiting = 1_000;

        /// <summary>
        /// Work for the wallet address <paramref name="Address"/>: one transaction's, where <paramref name="Tx"/> is set; the
        /// address's as a whole; or, where <paramref name="Contracts"/> is set, bringing those in line with the state.
        /// </summary>
        private sealed record Piece(string Address, Transaction? Tx, Dictionary<string, bool>? Contracts, Func<Task> Work, TaskCompletionSource Done);

        private static readonly object Gate = new();
        private static readonly Queue<Piece> Waiting = new();

        /// <summary>The addresses pieces were left out for, each with the contracts their transactions name: true for one a transaction burned.</summary>
        private static readonly Dictionary<string, Dictionary<string, bool>> LeftOut = new(StringComparer.Ordinal);
        private static bool _running;

        /// <summary>Whether any piece, or anything left out, is still to be done (tests).</summary>
        internal static bool RunningForTests { get { lock (Gate) return _running; } }

        private static int _unfinished;

        /// <summary>What is left of the wait of the block being applied on this flow; null outside a block's apply.</summary>
        private sealed class BlockPass : IDisposable
        {
            public long LeftMs = BlockWaitMs;
            public void Dispose() => Current.Value = null;
        }

        private static readonly AsyncLocal<BlockPass?> Current = new();

        /// <summary>A block's wallet pass on this flow until disposed: its pieces are waited for up to <see cref="BlockWaitMs"/> in all.</summary>
        public static IDisposable BeginBlock()
        {
            var pass = new BlockPass();
            Current.Value = pass;
            return pass;
        }

        /// <summary>
        /// Runs <paramref name="work"/>, for the wallet address <paramref name="address"/>, after every piece before it. Within a
        /// block's pass (<see cref="BeginBlock"/>) returns when it is done, when the block has waited as long as it may, or at
        /// once where earlier pieces are still not done; outside one, when it is done. A fault in it is logged.
        /// </summary>
        public static Task RunAsync(string address, Func<Task> work) => RunAsync(null, address, work);

        /// <summary>As <see cref="RunAsync(string, Func{Task})"/>, for what the transaction <paramref name="tx"/> did to the contracts it names.</summary>
        public static async Task RunAsync(Transaction? tx, string address, Func<Task> work)
        {
            var piece = new Piece(address, tx, null, work, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            bool next;
            lock (Gate)
            {
                if (Waiting.Count >= MostWaiting)
                {
                    LeaveOut(piece);
                    return;
                }
                next = _unfinished == 0;
                Waiting.Enqueue(piece);
                _unfinished++;
                if (!_running)
                {
                    _running = true;
                    Start();
                }
            }

            var pass = Current.Value;
            if (pass == null)
            {
                await piece.Done.Task.ConfigureAwait(false);
                return;
            }
            if (!next || pass.LeftMs <= 0) return;
            var waited = Stopwatch.StartNew();
            await Task.WhenAny(piece.Done.Task, Task.Delay(TimeSpan.FromMilliseconds(pass.LeftMs))).ConfigureAwait(false);
            pass.LeftMs -= waited.ElapsedMilliseconds;
        }

        /// <summary>Notes what <paramref name="piece"/> was about, to be brought in line with the state. Under <see cref="Gate"/>.</summary>
        private static void LeaveOut(Piece piece)
        {
            if (string.IsNullOrEmpty(piece.Address)) return;
            if (!LeftOut.TryGetValue(piece.Address, out var contracts)) LeftOut[piece.Address] = contracts = new Dictionary<string, bool>(StringComparer.Ordinal);
            void Name(string uid, bool burned) => contracts[uid] = burned || contracts.GetValueOrDefault(uid);
            foreach (var (uid, burned) in piece.Contracts ?? new Dictionary<string, bool>()) Name(uid, burned);
            if (piece.Tx?.Data == null) return;
            foreach (var uid in LedgerIntegrityRules.ReferencedContractUids(piece.Tx)) Name(uid, piece.Tx.TransactionType == TransactionType.NFT_BURN);
        }

        /// <summary>Without the caller's flow: a piece is read within its own limits and by this node's clock, not the block's.</summary>
        private static void Start()
        {
            using AsyncFlowControl? noFlow = ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.SuppressFlow();
            SafeTask.Forget(Task.Run(RunWaitingAsync), "WalletContractWork.RunWaitingAsync()");
        }

        private static async Task RunWaitingAsync()
        {
            while (true)
            {
                Piece? piece;
                lock (Gate)
                {
                    if (!Waiting.TryDequeue(out piece))
                    {
                        if (LeftOut.Count == 0)
                        {
                            _running = false;
                            return;
                        }
                        var (address, contracts) = LeftOut.First();
                        LeftOut.Remove(address);
                        piece = new Piece(address, null, contracts, () => BringInLineAsync(address, contracts), new TaskCompletionSource());
                        _unfinished++;
                    }
                }
                // A piece that a close of the stores came over may have had a step of its own refused.
                var again = false;
                try
                {
                    // Not while the stores are being closed: the piece waits until they are open again.
                    while (!await DbBackgroundWork.RunAsync(async () => { try { await piece.Work().ConfigureAwait(false); } finally { again = DbBackgroundWork.CloseRequested; } }).ConfigureAwait(false))
                        await Task.Delay(250).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    again |= piece.Contracts == null; // one that brings contracts in line and fails is not tried for ever
                    ErrorLogUtility.LogError($"A block's contract could not be applied to the wallet: {ex}", "WalletContractWork.RunWaitingAsync()");
                }
                finally
                {
                    lock (Gate)
                    {
                        if (again) LeaveOut(piece);
                        _unfinished--;
                    }
                    piece.Done.TrySetResult();
                }
            }
        }

        /// <summary>
        /// The local contracts of <paramref name="address"/> as the state has them: those sent on or burned go, those missing are
        /// read and saved, and of <paramref name="contracts"/> those that evolve get the state the chain has them in.
        /// </summary>
        private static async Task BringInLineAsync(string address, Dictionary<string, bool> contracts)
        {
            var missing = new List<string>();
            foreach (var (uid, burned) in contracts)
            {
                try
                {
                    var state = SmartContractStateTrei.GetSmartContractHeader(uid);
                    var held = SmartContractMain.SmartContractData.GetSmartContract(uid);
                    if (state == null)
                    {
                        if (burned) SmartContractMain.SmartContractData.DeleteSmartContract(uid);
                    }
                    else if (held == null)
                    {
                        missing.Add(uid);
                        // Sent here by a reserve account and not final yet: the state's owner is still the sender.
                        if (state.NextOwner == address && !SmartContractMain.SmartContractData.CopyRefused(uid, state.ContractData))
                            SmartContractMain.SmartContractData.SaveReadCopy(AccountData.ReadForRestore(state.SmartContractUID, state.ContractData), uid, state.ContractData);
                    }
                    else if (held.Features?.Exists(f => f.FeatureName == FeatureName.Evolving) == true)
                    {
                        var sizeBefore = SmartContractMain.SmartContractData.StoredLength(held);
                        held.Features = AccountData.ReadForRestore(state.SmartContractUID, state.ContractData).Features;
                        // Within the size of a copy of this code, or no larger than the copy was. Past that the copy goes rather
                        // than keep states the chain no longer has: the wallet's transfer rebuilds the code from its copy.
                        if (SmartContractMain.SmartContractData.StoredLength(held) <= sizeBefore
                            || SmartContractMain.SmartContractData.FitReadCopy(held, uid, state.ContractData) is not { } why)
                            SmartContractMain.SmartContractData.UpdateSmartContract(held);
                        else
                        {
                            SmartContractMain.SmartContractData.DeleteSmartContract(uid);
                            SCLogUtility.Log($"The wallet's copy of contract {uid} is removed, its new evolve states are past its size: {why}.", "WalletContractWork.BringInLineAsync()");
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Contract {uid} could not be brought in line with the state: {ex.Message}", "WalletContractWork.BringInLineAsync()");
                }
            }
            await StartupService.UpdateSCOwnership().ConfigureAwait(false);
            await AccountData.RestoreSmartContractsForAddress(address, onlyMissing: true).ConfigureAwait(false);
            foreach (var uid in contracts.Keys)
                await KeepVaultRecordAsync(address, uid).ConfigureAwait(false);
            foreach (var uid in missing)
                await FetchAssetsAsync(address, uid).ConfigureAwait(false);
        }

        /// <summary>
        /// The wallet's own record of a vault, beside its copy of the contract, where an address here has a claim on it that the
        /// restore does not see: a reserve account sent the vault, or some of what it holds, and that is not final yet. In the
        /// name of the state's owner, as when the transfer is applied; nothing makes it later.
        /// </summary>
        private static async Task KeepVaultRecordAsync(string address, string uid)
        {
            try
            {
                if (VBTCContractV2.GetContract(uid) != null || VBTCContractV2.HasLocalClaim(uid) != true) return;
                if (SmartContractStateTrei.GetSmartContractHeader(uid) is not { } state) return;
                var held = SmartContractMain.SmartContractData.GetSmartContract(uid);
                if (held == null && SmartContractMain.SmartContractData.CopyRefused(uid, state.ContractData)) return; // refused here already
                var contract = held ?? AccountData.ReadForRestore(state.SmartContractUID, state.ContractData);
                if (contract?.Features?.Exists(f => f.FeatureName == FeatureName.TokenizationV2) == true)
                {
                    // Filled from the vault as the chain has it, not from this wallet's copy (held), which can be of another
                    // contract whose code gave this id.
                    if (VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(uid, state.ContractData) is not { } chainVault) return;
                    if (held == null) SmartContractMain.SmartContractData.SaveReadCopy(contract, uid, state.ContractData);
                    await VBTCContractV2.SaveSmartContract(chainVault, null, state.OwnerAddress).ConfigureAwait(false);
                }
                else if (state.NextOwner == address && contract?.Features?.Exists(f => f.FeatureName == FeatureName.Tokenization) == true)
                {
                    // The V1 record takes the copy's id and texts: from a fresh read, under the chain's id and within the size of
                    // a copy of this code, as a copy is kept.
                    if (held == null)
                    {
                        contract.SmartContractUID = uid;
                        if (SmartContractMain.SmartContractData.FitReadCopy(contract, uid, state.ContractData) is { } why)
                        {
                            SmartContractMain.SmartContractData.NoteRefused(uid, state.ContractData);
                            SCLogUtility.Log($"The wallet keeps no V1 record of contract {uid}: {why}.", "WalletContractWork.KeepVaultRecordAsync()");
                            return;
                        }
                    }
                    await TokenizedBitcoin.SaveSmartContract(contract, null, address).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The vault record of {uid} could not be brought in line with the state: {ex.Message}", "WalletContractWork.KeepVaultRecordAsync()");
            }
        }

        /// <summary>The files of a contract this wallet has just been given, asked for as when its transfer is applied.</summary>
        private static async Task FetchAssetsAsync(string address, string uid)
        {
            if (SmartContractMain.SmartContractData.GetSmartContract(uid) is not { } received) return;
            if (Globals.VBTCDefaultAssetOnly && received.Features?.Exists(f => f.FeatureName == FeatureName.TokenizationV2) == true)
                await NFTAssetFileUtility.AssociateDefaultVBTCLogo(uid).ConfigureAwait(false);
            else if (SmartContractStateTrei.GetAssetSources(uid) is ({ Length: > 0 } locators and not "NA", { } checksums))
                AssetQueue.CreateAssetQueueItem(uid, address, locators, checksums, await MD5Utility.GetAssetList(checksums).ConfigureAwait(false), AssetQueue.TransferType.Download, true);
        }
    }
}
