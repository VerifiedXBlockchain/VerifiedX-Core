using VerifiedXCore.Extensions;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;

namespace VerifiedXCore.Models.SmartContracts
{
    public class SmartContractMain
    {
        public long Id { get; set; }
        public string Name { get; set; } //User Defined
        public string Description { get; set; } //User Defined
        public string MinterAddress { get; set; } //User Defined
        public string MinterName { get; set; } //User Defined
        public SmartContractAsset SmartContractAsset { get; set; }
        public bool IsPublic { get; set; } //System Set
        public string SmartContractUID { get; set; }//System Set
        public bool IsMinter { get; set; }
        public bool IsPublished { get; set; }
        public bool IsToken { get; set; }
        public int? SCVersion { get; set; }
        public bool IsLocked { get { return SmartContractData.GetSmartContractLockState(SmartContractUID); } }
        public string? NextOwner { get { return SmartContractData.GetSmartContractNextOwner(SmartContractUID); } }
        public Dictionary<string, string>? Properties { get; set; }
        public List<SmartContractFeatures>? Features { get; set; }

        /// <summary>
        /// What the texts of a copy this wallet keeps of a contract it was sent take as stored (SmartContractData.SaveReadCopy):
        /// counted against SmartContractData.ReceivedCopiesBudgetBytes. Null for the wallet's own contracts, those it asked for or
        /// bought, and copies that keep no texts.
        /// </summary>
        public long? ReceivedTextBytes { get; set; }

        /// <summary>
        /// The copy's texts are not whole: it keeps the contract's id, minter and a short name only (SmartContractData.Stub), or it is
        /// a vault's with its texts cut. What it lacks is read from the chain, and a transfer from this wallet carries the chain's
        /// own code. Also set on an entry of a wallet's list whose texts are cut (ContractListEntry), which is never stored.
        /// </summary>
        public bool TextsOnChain { get; set; }

        /// <summary>A copy of a contract this wallet asked for or bought (SmartContractData.SaveReadCopy): never counted against the budget.</summary>
        public bool KeptOnRequest { get; set; }

        /// <summary>
        /// On a copy that keeps no texts (SmartContractData.Stub), whose features do not tell it: whether the contract is a vault's (vBTC V1 or V2), as
        /// the chain's code said when a list asked (SCV1Controller.NamesNoFeatureButIsAVault). Null until then.
        /// </summary>
        [JsonIgnore]
        public bool? OfAVault { get; set; }

        /// <summary>The height the contract had last been changed at when <see cref="OfAVault"/> was noted, as <see cref="PhasesAskedAt"/>.</summary>
        [JsonIgnore]
        public long? VaultAskedAt { get; set; }

        /// <summary>
        /// When <see cref="OfAVault"/> was asked (unix time), as <see cref="PhasesAskedTime"/>: of code that can answer otherwise later with no
        /// change of the contract, or whose read failed. <see cref="SmartContractData.UntilItChanges"/> for other code.
        /// </summary>
        [JsonIgnore]
        public long? VaultAskedTime { get; set; }

        /// <summary>
        /// Whether the contract evolves by itself, or names no feature any more, as its code in state said when it was last asked
        /// (<see cref="PhasesAskedAt"/>). The list of minted contracts leaves such a one out. Never taken from this copy, which other code can
        /// have been written over since, or minted in place of.
        /// </summary>
        [JsonIgnore]
        public bool? EvolvesByItself { get; set; }

        /// <summary>
        /// The height the contract had last been changed at when <see cref="EvolvesByItself"/> was noted; null if it was not. Whoever owns the
        /// contract can write other code over it, the one who minted it too, so the note holds only while that is still its last change, and
        /// the block of that height stands (SmartContractData.ForgetNotesAbove).
        /// </summary>
        [JsonIgnore]
        public long? PhasesAskedAt { get; set; }

        /// <summary>
        /// When <see cref="EvolvesByItself"/> was asked (unix time), of code that can answer otherwise later with no change of the contract: it reads
        /// the clock, or is handed the chain's height. The note then holds for <see cref="SmartContractData.PhasesHoldSeconds"/>.
        /// <see cref="SmartContractData.UntilItChanges"/> for other code.
        /// </summary>
        [JsonIgnore]
        public long? PhasesAskedTime { get; set; }

        public class SmartContractData
        {
            public static LiteDB.ILiteCollection<SmartContractMain> GetSCs()
            {
                var scs = DbContext.DB_Assets.GetCollection<SmartContractMain>(DbContext.RSRV_ASSETS);
                return scs;
            }
            public static List<SmartContractMain>? GetSmartContractList()
            {
                var scs = GetSCs();
                if (scs != null)
                {
                    var sc = scs.FindAll().ToList();
                    if (sc != null)
                    {
                        return sc;
                    }
                }

                return null;
            }

            /// <summary>
            /// A summary of each copy that <paramref name="keep"/> takes (all when null), read one copy at a time: what the list
            /// routes and the start pass look at, without every copy's texts held at once, which could be more memory than the
            /// node has. See <see cref="Summary"/>.
            /// </summary>
            public static List<SmartContractMain> GetCopySummaries(Func<SmartContractMain, bool>? keep = null) =>
                GetSCs().FindAll().Where(sc => keep == null || keep(sc)).Select(Summary).ToList();

            /// <summary>
            /// The longest id, in bytes, the chain's store of contracts can hold a contract under: its index on the id takes keys of at
            /// most 1,023 bytes (a longer one is refused and the write lost), so no contract on the chain has a longer id.
            /// </summary>
            public const int MaxChainIdBytes = 1_023;

            /// <summary>Whether <paramref name="scUID"/> is an id a contract on the chain can have (<see cref="MaxChainIdBytes"/>).</summary>
            public static bool IdTheChainCanHold(string? scUID) => scUID != null && Encoding.UTF8.GetByteCount(scUID) <= MaxChainIdBytes;

            /// <summary>A copy's record id, id, flags and the names of its features, without their texts, and what is noted on it.</summary>
            public static SmartContractMain Summary(SmartContractMain sc) => new SmartContractMain
            {
                Id = sc.Id,
                SmartContractUID = sc.SmartContractUID,
                IsMinter = sc.IsMinter,
                IsPublished = sc.IsPublished,
                IsToken = sc.IsToken,
                ReceivedTextBytes = sc.ReceivedTextBytes,
                TextsOnChain = sc.TextsOnChain,
                OfAVault = sc.OfAVault,
                VaultAskedAt = sc.VaultAskedAt,
                VaultAskedTime = sc.VaultAskedTime,
                Features = sc.Features?.Where(f => f != null).Select(f => new SmartContractFeatures { FeatureName = f.FeatureName }).ToList(),
                PhasesAskedAt = sc.PhasesAskedAt,
                PhasesAskedTime = sc.PhasesAskedTime,
                EvolvesByItself = sc.EvolvesByItself,
            };

            /// <summary>How long a note holds of what code says that can answer otherwise later (<see cref="PhasesAskedTime"/>, <see cref="VaultAskedTime"/>).</summary>
            internal const int PhasesHoldSeconds = 60 * 60;

            /// <summary>The time of a note that holds until the contract changes.</summary>
            internal const long UntilItChanges = long.MaxValue;

            /// <summary>
            /// Whether a note asked at <paramref name="askedTime"/> still holds. One without a time is an earlier build's, which noted for good what
            /// does not always stay so: it does not hold, and the code is asked once more.
            /// </summary>
            private static bool Holds(long? askedTime) =>
                askedTime is { } asked && (asked == UntilItChanges || Math.Abs(TimeUtil.GetTime() - asked) < PhasesHoldSeconds);

            /// <summary>What is noted on the copy of the contract's phases, null when its code in state (<paramref name="state"/>) is to be asked.</summary>
            internal static bool? NotedPhases(SmartContractMain copy, SmartContractHolding state) =>
                copy.PhasesAskedAt == state.LastModifiedHeight && Holds(copy.PhasesAskedTime) ? copy.EvolvesByItself : null;

            /// <summary>What is noted on the copy of whether the contract is a vault's, null when its code in state (<paramref name="state"/>) is to be asked.</summary>
            internal static bool? NotedVault(SmartContractMain copy, SmartContractHolding state) =>
                copy.VaultAskedAt == state.LastModifiedHeight && Holds(copy.VaultAskedTime) ? copy.OfAVault : null;

            /// <summary>
            /// Notes on the copy with the record id <paramref name="id"/> what the contract's code in state (<paramref name="code"/>), as of
            /// <paramref name="state"/>, says of its phases.
            /// </summary>
            internal static void NotePhases(long id, SmartContractHolding state, string? code, bool evolvesByItself)
            {
                var changedAt = state.LastModifiedHeight;
                long? asked = LedgerIntegrityRules.CanAnswerOtherwiseLater(code) ? TimeUtil.GetTime() : UntilItChanges;
                Note(id, state, x => new SmartContractMain { PhasesAskedAt = changedAt, PhasesAskedTime = asked, EvolvesByItself = evolvesByItself });
            }

            /// <summary>
            /// Notes on the copy with the record id <paramref name="id"/> whether the contract's code in state, as of <paramref name="state"/>, makes it a
            /// vault's: until the contract changes, or <paramref name="forAWhile"/> (<see cref="VaultAskedTime"/>).
            /// </summary>
            internal static void NoteVault(long id, SmartContractHolding state, bool ofAVault, bool forAWhile = false)
            {
                var changedAt = state.LastModifiedHeight;
                long? asked = forAWhile ? TimeUtil.GetTime() : UntilItChanges;
                Note(id, state, x => new SmartContractMain { VaultAskedAt = changedAt, VaultAskedTime = asked, OfAVault = ofAVault });
            }

            /// <summary>
            /// Writes the fields <paramref name="set"/> names over those of the wallet's copy, in one update of the store: whatever else is
            /// written to the copy meanwhile stays. Only where the answer is of the code the height of the contract's last change names from now
            /// on. The block of that height was applied in full before <paramref name="state"/> was read, so none of its other transactions
            /// wrote code after that. The contract still has that height now that its code was asked, so no later block wrote the code that
            /// was asked. And the state was not taken back in between.
            /// </summary>
            private static void Note(long id, SmartContractHolding state, System.Linq.Expressions.Expression<Func<SmartContractMain, SmartContractMain>> set)
            {
                if (state.LastModifiedHeight > state.AppliedThrough
                    || SmartContractStateTrei.GetSmartContractHolding(state.SmartContractUID)?.LastModifiedHeight != state.LastModifiedHeight) return;
                lock (NotesGate)
                    if (state.LastModifiedHeight <= StateData.StateAppliedThrough && state.TimesTakenBack == StateData.TimesTakenBack)
                        GetSCs().UpdateManySafe(set, x => x.Id == id);
            }

            private static readonly object NotesGate = new();

            /// <summary>
            /// The state was taken back to block <paramref name="height"/> (StateData.NoteStateAppliedThrough, and the wipe): what was noted of a change above it
            /// goes, as another block can change the contract at the same height. Never stops the rollback or restore it is part of.
            /// </summary>
            internal static void ForgetNotesAbove(long height)
            {
                try
                {
                    if (DbContext.DB_Assets == null) return;
                    lock (NotesGate)
                        GetSCs().UpdateManySafe(x => new SmartContractMain { PhasesAskedAt = null, VaultAskedAt = null }, x => x.PhasesAskedAt > height || x.VaultAskedAt > height);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"What the wallet's copies of contracts note of the state above block {height} could not be cleared: {ex.Message}", "SmartContractData.ForgetNotesAbove()");
                }
            }

            public static SmartContractMain? GetSmartContract(string smartContractUID)
            {
                var scs = GetSCs();
                if(scs != null)
                {
                    var sc = scs.FindOne(x => x.SmartContractUID == smartContractUID);
                    if(sc != null)
                    {
                        return sc;
                    }
                }

                return null;
            }
            public static void SetSmartContractIsPublished(string scUID)
            {
                var scs = GetSCs();

                var scMain = GetSmartContract(scUID);

                if(scMain != null)
                {
                    scMain.IsPublished = true;
                    scMain.PhasesAskedAt = scMain.VaultAskedAt = null; // as UpdateSmartContract
                    SCLogUtility.Log($"Smart Contract Has Been Minted to Network : {scMain.SmartContractUID}", "SmartContractMain.SetSmartContractIsPublished(string scUID)");
                    scs.UpdateSafe(scMain);
                }              
            }

            public static bool GetSmartContractLockState(string scUID)
            {
                try
                {
                    int count = 0;
                    bool exit = false;
                    while(Globals.TreisUpdating && !exit)
                    {
                        count += 1;
                        Thread.Sleep(500);

                        if (count >= 10)
                            exit = true;
                    }
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTreiRec == null)
                        return false;

                    if (scStateTreiRec.IsLocked)
                        return true;
                }
                catch { }
                
                return false;
            }

            public static string? GetSmartContractNextOwner(string scUID)
            {
                try
                {
                    int count = 0;
                    bool exit = false;
                    while (Globals.TreisUpdating && !exit)
                    {
                        count += 1;
                        Thread.Sleep(500);

                        if (count >= 10)
                            exit = true;
                    }
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTreiRec == null)
                        return null;

                    if (scStateTreiRec.NextOwner == null)
                        return null;

                    return scStateTreiRec.NextOwner;
                }
                catch { }

                return null;
            }
            /// <returns>Whether the store holds the copy: false when it was not there and the insert failed (InsertSafe gives no id
            /// and logs it).</returns>
            public static bool SaveSmartContract(SmartContractMain scMain, string? scText)
            {
                var scs = GetSCs();

                var exist = scs.FindOne(x => x.SmartContractUID == scMain.SmartContractUID);

                if (exist == null)
                {
                    var inserted = scs.InsertSafe(scMain);
                    if (inserted == null || inserted.IsNull) return false;
                    // The source beside a new copy only: one already there keeps its own.
                    if (scText != null) SaveSCLocaly(scMain, scText);
                }
                return true;
            }

            /// <summary>
            /// The least a wallet's copy of a contract read from code the chain holds may take as stored, in bytes, whatever the
            /// size of that code: a few times what the texts of an ordinary NFT take. See <see cref="ReadCopyLimit"/>.
            /// </summary>
            public const int MaxReadCopyBytes = 16 * 1024;

            /// <summary>
            /// The bytes a copy may take for each character of the code it was read from, past <see cref="MaxReadCopyBytes"/>.
            /// Code the node writes holds its texts as they are, but packed code holds a text repeated in each evolve state in a
            /// few characters: each 258 bytes repeated cost the packing two or three, about 40 bytes of copy for each character
            /// of code at the most (25 states sharing a 5,000-character text take 17). Code that computes its texts takes far
            /// more, and that is what this bounds: a copy grows with the fee its code paid.
            /// </summary>
            public const int ReadCopyBytesPerCodeChar = 64;

            /// <summary>
            /// The most a copy read from <paramref name="code"/> may take as stored: <see cref="MaxReadCopyBytes"/>, or
            /// <see cref="ReadCopyBytesPerCodeChar"/> for each character of the code when that is more. What a copy takes grows
            /// with what the code took to send, not with what it computes.
            /// </summary>
            public static long ReadCopyLimit(string? code) => Math.Max(MaxReadCopyBytes, (long)ReadCopyBytesPerCodeChar * (code?.Length ?? 0));

            /// <summary>The longest a text of a vault's copy is kept when the whole copy is past its limit (<see cref="FitReadCopy"/>).</summary>
            public const int VaultCopyTextChars = 1_024;

            /// <summary>
            /// Fits a copy read from <paramref name="code"/>, which the chain holds under <paramref name="chainUid"/>, within
            /// <see cref="ReadCopyLimit"/>, or says why it is not kept. A copy past the limit is not kept, unless the chain reads
            /// the contract as a vault: the wallet's vault routes need its copy, so its texts that no vault rule reads (names,
            /// description, properties, asset fields; not its key, address, ceremony proof or validators) are cut to
            /// <see cref="VaultCopyTextChars"/>, and it is kept if that fits. Code the node writes holds its texts as they are
            /// and never needs the cut; a vault whose code computes them could not be transferred from its copy anyway (a
            /// vault's transfer carries its stored code exactly).
            /// </summary>
            internal static string? FitReadCopy(SmartContractMain copy, string chainUid, string? code) => FitReadCopy(copy, chainUid, code, out _, out _);

            /// <summary>As <see cref="FitReadCopy(SmartContractMain, string, string?)"/>, giving what the copy takes and whether it is a vault's.</summary>
            internal static string? FitReadCopy(SmartContractMain copy, string chainUid, string? code, out long stored, out bool vault)
            {
                // Asked first: a vault's copy past its limit is cut, not refused. Sent here, it is counted against the budget like
                // any other copy (cut or whole), and gives way like any other.
                vault = (code != null ? VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(chainUid, code)
                    : VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(chainUid)) != null;
                try { stored = StoredLength(copy); }
                catch (Exception ex) { stored = 0; return vault ? null : $"its size could not be measured: {ex.Message}"; }
                var limit = ReadCopyLimit(code);
                if (stored <= limit) return null;
                if (!vault)
                    return $"it takes {stored} bytes, more than the {limit} a copy of this contract's code may take";
                // A vault's copy is always kept, cut: its record and its owner's routes need it. Past the limit even cut, what is
                // left is what the chain bounds from Globals.ContractTextBoundHeight (its ceremony's proof and validators). Its texts
                // are not whole, so its transfer carries the chain's code (a vault's transfer must carry it exactly).
                CutVaultCopyTexts(copy);
                copy.TextsOnChain = true;
                try { stored = StoredLength(copy); } catch { }
                // Past it even cut (a proof or validator list the chain bounds only from Globals.ContractTextBoundHeight): its copy
                // keeps no texts either, and its routes read the vault from the chain (its record is the chain's in any case).
                return stored <= limit ? null : $"it takes {stored} bytes with its texts cut, more than the {limit} a copy of this vault's code may take";
            }

            private static string? Cut(string? text) => text != null && text.Length > VaultCopyTextChars ? text[..VaultCopyTextChars] : text;

            private static void CutVaultCopyTexts(SmartContractMain copy)
            {
                copy.Name = Cut(copy.Name)!;
                copy.Description = Cut(copy.Description)!;
                copy.MinterName = Cut(copy.MinterName)!;
                copy.MinterAddress = Cut(copy.MinterAddress)!;
                if (copy.Properties != null)
                {
                    // The first 16, each under its cut key; one whose cut key an earlier one has already is left out, so the cut
                    // never fails the copy.
                    var kept = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var property in copy.Properties.Take(16))
                        kept.TryAdd(Cut(property.Key)!, Cut(property.Value)!);
                    copy.Properties = kept;
                }
                if (copy.SmartContractAsset is { } asset)
                {
                    asset.Name = Cut(asset.Name)!;
                    asset.Location = Cut(asset.Location)!;
                    asset.AssetAuthorName = Cut(asset.AssetAuthorName)!;
                    asset.Extension = Cut(asset.Extension)!;
                }
                foreach (var feature in copy.Features ?? new List<SmartContractFeatures>())
                {
                    if (feature?.FeatureFeatures is TokenizationV2Feature vault)
                    {
                        vault.AssetName = Cut(vault.AssetName)!;
                        vault.AssetTicker = Cut(vault.AssetTicker)!;
                        vault.ImageBase = Cut(vault.ImageBase)!;
                        vault.LinkedContractUID = Cut(vault.LinkedContractUID);
                    }
                }
            }

            /// <summary>The longest a text of a copy that keeps no texts is (<see cref="Stub"/>).</summary>
            public const int StubTextChars = 128;

            private static string Short(string? text) => text != null && text.Length > StubTextChars ? text[..StubTextChars] : text ?? "";

            /// <summary>
            /// The copy kept of a contract whose texts are not kept: its id, minter, a short name and its asset's names, so the
            /// wallet lists it and its owner can transfer it (the transfer carries the chain's code, SmartContractService), and a
            /// catch-up finds it held and does not read the contract again.
            /// </summary>
            internal static SmartContractMain Stub(SmartContractMain read, string chainUid) => new SmartContractMain
            {
                Id = read.Id,
                SmartContractUID = chainUid,
                Name = Short(read.Name),
                Description = "",
                MinterAddress = Short(read.MinterAddress),
                MinterName = Short(read.MinterName),
                IsPublic = read.IsPublic,
                IsMinter = read.IsMinter,
                IsPublished = true,
                IsToken = read.IsToken,
                SCVersion = read.SCVersion,
                SmartContractAsset = read.SmartContractAsset == null ? null! : new SmartContractAsset
                {
                    Name = Short(read.SmartContractAsset.Name), Location = Short(read.SmartContractAsset.Location),
                    AssetAuthorName = Short(read.SmartContractAsset.AssetAuthorName), Extension = Short(read.SmartContractAsset.Extension),
                    FileSize = read.SmartContractAsset.FileSize,
                },
                TextsOnChain = true,
                // A token's name, ticker and decimals, cut, which the balances route shows for it.
                // At most one: code can list the feature as often as it likes, and a copy without texts has a fixed most size.
                Features = read.Features?.Where(f => f?.FeatureName == FeatureName.Token && f.FeatureFeatures is TokenFeature).Take(1).Select(f => new SmartContractFeatures
                {
                    FeatureName = FeatureName.Token,
                    FeatureFeatures = new TokenFeature
                    {
                        TokenName = Short(((TokenFeature)f.FeatureFeatures).TokenName), TokenTicker = Short(((TokenFeature)f.FeatureFeatures).TokenTicker),
                        TokenDecimalPlaces = ((TokenFeature)f.FeatureFeatures).TokenDecimalPlaces,
                    },
                }).ToList() is { Count: > 0 } token ? token : null,
            };

            /// <summary>
            /// The most the copies this wallet keeps of contracts it was sent take as stored, together (<see cref="ReceivedTextBytes"/>):
            /// forty thousand ordinary NFTs. Past it the oldest of them keep no texts (<see cref="Stub"/>), newest first kept. Copies of
            /// vaults sent here count like any other; the wallet's own contracts and those it asked for or bought are not counted and
            /// keep theirs.
            /// </summary>
            public static long ReceivedCopiesBudgetBytes { get; internal set; } = 64L * 1024 * 1024; // tests lower it

            private static readonly object BudgetGate = new();
            private static long? _receivedTotal;

            /// <summary>What the copies of contracts this wallet was sent take now; read from the store when not known.</summary>
            internal static long ReceivedTotal()
            {
                lock (BudgetGate)
                    return _receivedTotal ??= GetSCs().FindAll().Sum(x => x.ReceivedTextBytes ?? 0);
            }

            /// <summary>The total is read again from the store when next needed (a copy went or was changed).</summary>
            internal static void ForgetReceivedTotal() { lock (BudgetGate) _receivedTotal = null; }

            /// <summary>
            /// What making room frees beyond what the copy needs: a sixty-fourth of the budget, so the oldest copies are reduced
            /// in a bounded number at a time (about 750 small ones), not a tenth of the store in one go, and seldom.
            /// </summary>
            private static long RoomMargin => ReceivedCopiesBudgetBytes / 64;

            /// <summary>
            /// Makes room for a copy of <paramref name="bytes"/> sent to this wallet: past the budget the oldest copies counted
            /// against it keep no texts, until what the copy needs and <see cref="RoomMargin"/> are free. Whether the copy fits
            /// now; where it does not, its caller keeps it without texts.
            /// </summary>
            private static bool MakeRoom(long bytes, long exceptId = 0)
            {
                var total = ReceivedTotal();
                if (total + bytes <= ReceivedCopiesBudgetBytes) return true;
                var target = ReceivedCopiesBudgetBytes - RoomMargin - bytes;
                var stubs = new List<SmartContractMain>();
                long freed = 0;
                long planned = 0;
                var counts = new Dictionary<long, long>();
                // The oldest first.
                foreach (var sc in GetSCs().FindAll())
                {
                    if (total - planned <= target) break;
                    // Counted is reducible: any copy with a count above zero, a vault's cut copy too. A copy without texts counts
                    // nothing and is never picked again.
                    if (sc.ReceivedTextBytes is not > 0 || sc.Id == exceptId) continue;
                    stubs.Add(Stub(sc, sc.SmartContractUID));
                    counts[sc.Id] = sc.ReceivedTextBytes.Value;
                    planned += sc.ReceivedTextBytes.Value;
                }
                foreach (var stub in stubs)
                {
                    if (!UpdateSmartContract(stub)) continue; // not written: it still takes what it took
                    freed += counts[stub.Id];
                    DropReceivedV1Record(stub); // its V1 record held the same texts
                    if (LocalSourcePath(stub.SmartContractUID) is { } source && File.Exists(source)) File.Delete(source);
                }
                lock (BudgetGate) _receivedTotal = Math.Max(0, total - freed);
                SCLogUtility.Log($"The wallet's copies of contracts it was sent took {total} bytes: {stubs.Count} of the oldest keep no texts now.", "SmartContractMain.MakeRoom()");
                return total - freed + bytes <= ReceivedCopiesBudgetBytes;
            }

            /// <summary>
            /// Whether a copy not counted yet is one this wallet was only sent (kept before the budget existed): not asked for or
            /// bought, not minted by an address here, not a vault. Such a copy is counted from the first time it is rewritten.
            /// </summary>
            private static bool OnlySentHere(SmartContractMain copy) =>
                !copy.KeptOnRequest && !copy.TextsOnChain && !string.IsNullOrEmpty(copy.SmartContractUID) && !MintedHere(copy);

            /// <summary>
            /// Whether the contract was minted by an address here (its records and copy are the wallet's own), as the chain records it:
            /// its state row's minter, the mint's sender. Never the copy's own minter, which its code gives and can change with the
            /// clock. A copy with no contract on the chain is the wallet's own only as a draft made here, not published yet.
            /// </summary>
            private static bool MintedHere(SmartContractMain copy)
            {
                var header = IdTheChainCanHold(copy.SmartContractUID) ? SmartContractStateTrei.GetSmartContractHeader(copy.SmartContractUID) : null;
                if (header == null) return !copy.IsPublished;
                return !string.IsNullOrEmpty(header.MinterAddress)
                    && (AccountData.GetSingleAccount(header.MinterAddress) != null || ReserveAccount.GetReserveAccountSingle(header.MinterAddress) != null);
            }

            /// <summary>
            /// What the texts of a copy take as the store writes them. The copy's own fields that read the state (IsLocked,
            /// NextOwner) are left out: they are not texts of the code.
            /// </summary>
            internal static long StoredLength(SmartContractMain copy)
            {
                var mapper = LiteDB.BsonMapper.Global;
                var texts = new LiteDB.BsonDocument
                {
                    [nameof(Name)] = copy.Name,
                    [nameof(Description)] = copy.Description,
                    [nameof(MinterAddress)] = copy.MinterAddress,
                    [nameof(MinterName)] = copy.MinterName,
                    [nameof(SmartContractUID)] = copy.SmartContractUID,
                    [nameof(SmartContractAsset)] = mapper.Serialize(typeof(SmartContractAsset), copy.SmartContractAsset),
                    [nameof(Properties)] = mapper.Serialize(typeof(Dictionary<string, string>), copy.Properties),
                    [nameof(Features)] = mapper.Serialize(typeof(List<SmartContractFeatures>), copy.Features),
                };
                return LiteDB.BsonSerializer.Serialize(texts).LongLength;
            }

            /// <summary>
            /// Keeps the wallet's copy of the contract the chain holds under <paramref name="chainUid"/>, read from its code: under
            /// that id, whatever id the code gives (code that reads the clock can give another at each read, and a copy under one
            /// of those would never be found again). Within <see cref="ReadCopyLimit"/> of <paramref name="code"/>, the code it was
            /// read from (<see cref="FitReadCopy(SmartContractMain, string, string?)"/>), it keeps its texts; past it, it keeps
            /// none (<see cref="Stub"/>). A copy of a contract the wallet was sent (not <paramref name="solicited"/>: not its own, not
            /// one it asked for or bought) is counted against <see cref="ReceivedCopiesBudgetBytes"/> and writes no source file,
            /// which nothing reads. Answers the copy the store holds under the id (one already there stays as it is), or null when
            /// none could be written.
            /// </summary>
            public static SmartContractMain? SaveReadCopy(SmartContractMain scMain, string chainUid, string? code, string? scText = null, bool solicited = false)
            {
                scMain.SmartContractUID = chainUid;
                if (GetSmartContract(chainUid) is { } held) return held;
                var keep = scMain;
                if (FitReadCopy(scMain, chainUid, code, out var stored, out var vault) is { } why)
                {
                    SCLogUtility.Log($"The wallet keeps no texts of contract {chainUid}: {why}.", "SmartContractMain.SaveReadCopy()");
                    keep = Stub(scMain, chainUid);
                    scText = null;
                }
                else if (!solicited && !MintedHere(keep))
                {
                    // Any contract it was sent, a vault's too: a vault's routes read the vault from the chain where its copy keeps
                    // no texts (TransferOwnership, the vBTC routes, the backfill, the asset list).
                    keep.ReceivedTextBytes = stored;
                    scText = null;
                }
                else if (solicited) keep.KeptOnRequest = true;
                lock (BudgetGate)
                {
                    // Asked again under the gate: a restore and the wallet's work can save the same missing copy at once, and the
                    // one that comes second must neither insert nor count it again.
                    if (GetSmartContract(chainUid) is { } heldNow) return heldNow;
                    // No room even once the oldest counted copies keep no texts: this one keeps none either.
                    if (keep.ReceivedTextBytes is long bytes && !MakeRoom(bytes))
                    {
                        SCLogUtility.Log($"The wallet keeps no texts of contract {chainUid}: the copies of contracts it was sent take their budget.", "SmartContractMain.SaveReadCopy()");
                        keep = Stub(keep, chainUid);
                    }
                    if (!SaveSmartContract(keep, scText))
                    {
                        ErrorLogUtility.LogError($"The wallet's copy of contract {chainUid} was not written.", "SmartContractMain.SaveReadCopy()");
                        return null;
                    }
                    if (keep.ReceivedTextBytes is long counted && _receivedTotal != null) _receivedTotal += counted;
                }
                return keep;
            }

            /// <summary>
            /// What a V1 record of the contract read from <paramref name="read"/> needs, with its texts cut as a copy without texts
            /// keeps them: the id, minter, name, description and the Tokenization feature (its deposit address).
            /// </summary>
            internal static SmartContractMain ForV1Record(SmartContractMain read, string chainUid) => new SmartContractMain
            {
                SmartContractUID = chainUid,
                Name = Short(read.Name),
                Description = Short(read.Description),
                MinterAddress = Short(read.MinterAddress),
                Features = read.Features?.Where(f => f?.FeatureName == FeatureName.Tokenization).Take(1).ToList(),
            };

            /// <summary>Keeps <paramref name="held"/> without its texts (<see cref="Stub"/>), under its record.</summary>
            internal static void KeepWithoutTexts(SmartContractMain held)
            {
                UpdateSmartContract(Stub(held, held.SmartContractUID));
                if (LocalSourcePath(held.SmartContractUID) is { } source && File.Exists(source)) File.Delete(source);
                DropReceivedV1Record(held);
            }

            /// <summary>
            /// A copy left without its texts takes its V1 record with it, which held the same texts, unless it is the wallet's own
            /// contract (minted by an address here): records of those stay.
            /// </summary>
            private static void DropReceivedV1Record(SmartContractMain copy)
            {
                if (MintedHere(copy)) return;
                VerifiedXCore.Bitcoin.Models.TokenizedBitcoin.DeleteSmartContract(copy.SmartContractUID);
            }

            /// <remarks>
            /// A copy counted against the budget of copies sent here is measured again (a catch-up or an evolve gives it the chain's
            /// states, which can take more than it did), and room is made for what it grew by. What was noted on the copy of the
            /// contract's code goes: the state can have been taken back since the copy was read (<see cref="ForgetNotesAbove"/>), and a
            /// note written back with it would stay.
            /// </remarks>
            public static bool UpdateSmartContract(SmartContractMain scMain)
            {
                var scs = GetSCs();

                lock (BudgetGate)
                {
                    var stored = scMain.Id != 0 ? scs.FindById(scMain.Id) : null;
                    // A copy read before it was left without its texts, written back since: it stays without them, as stored.
                    if (!scMain.TextsOnChain && stored is { TextsOnChain: true }) return false;
                    // One only sent here and not counted yet (kept before the budget existed) is counted from now on.
                    var counted = scMain.ReceivedTextBytes ?? (!scMain.TextsOnChain && OnlySentHere(scMain) ? 0 : (long?)null);
                    if (counted is long before) // a counted copy, a vault's cut copy too, is measured again; a copy without texts counts nothing
                    {
                        long now;
                        try { now = StoredLength(scMain); } catch { now = before; }
                        scMain.ReceivedTextBytes = now;
                        // No room for what it grew by even once the oldest counted copies keep no texts: it keeps none either.
                        if (now > before && !MakeRoom(now - before, exceptId: scMain.Id))
                        {
                            SCLogUtility.Log($"The wallet's copy of contract {scMain.SmartContractUID} keeps no texts: the copies of contracts it was sent take their budget.", "SmartContractMain.UpdateSmartContract()");
                            DropReceivedV1Record(scMain);
                            scMain = Stub(scMain, scMain.SmartContractUID);
                        }
                    }
                    scMain.PhasesAskedAt = scMain.VaultAskedAt = null;
                    var written = scs.UpdateSafe(scMain);
                    // The running total moves by what this copy's count moved by, rather than being read from the store again.
                    if (written && stored != null && _receivedTotal != null) _receivedTotal += (scMain.ReceivedTextBytes ?? 0) - (stored.ReceivedTextBytes ?? 0);
                    else if (written) ForgetReceivedTotal();
                    return written;
                }
            }

            public static void DeleteSmartContract(string scUID) => DeleteCopies(x => x.SmartContractUID == scUID, LocalSourcePath(scUID));

            /// <summary>The copies under the store id <paramref name="id"/>, and the source at <paramref name="source"/> (the start pass's removal of ids no contract can have).</summary>
            internal static void DeleteCopyById(long id, string? source) => DeleteCopies(x => x.Id == id, source);

            private static void DeleteCopies(System.Linq.Expressions.Expression<Func<SmartContractMain, bool>> which, string? source)
            {
                try
                {
                    var scs = GetSCs();

                    scs.DeleteManySafe(which);
                    // Its source goes with it: a contract sent back and forth would otherwise leave one for each time it came.
                    if (source != null && File.Exists(source)) File.Delete(source);
                    ForgetReceivedTotal();
                }
                catch(Exception ex)
                {                    
                    ErrorLogUtility.LogError(ex.ToString(), "SmartContractMain.DeleteSmartContract()");
                }
            }
            public static void SaveSCLocaly(SmartContractMain scMain, string scText) => VerifiedXCore.Utilities.SafeTask.Forget(SaveSCLocalyAsync(scMain, scText), "SmartContractData.SaveSCLocaly");

            /// <summary>
            /// Where the source of the copy kept under <paramref name="scUID"/> is written: beside the node's databases when it runs
            /// from a folder of its own (Globals.CustomPath), as every other store of the node is (GetPathUtility). Null for an id
            /// that is not a file name.
            /// </summary>
            internal static string? LocalSourcePath(string? scUID)
            {
                string MainFolder = Globals.IsTestNet != true ? "RBX" : "RBXTest";
                var databaseLocation = Globals.IsTestNet != true ? "SmartContracts" : "SmartContractsTestNet";
                string path = "";
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    string homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    path = homeDirectory + Path.DirectorySeparatorChar + "rbx" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
                else
                {
                    if (Debugger.IsAttached)
                    {
                        path = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "DBs" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                    }
                    else
                    {
                        path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Path.DirectorySeparatorChar + MainFolder + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                    }
                }
                if (!string.IsNullOrEmpty(Globals.CustomPath))
                    path = Globals.CustomPath + MainFolder + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                // Named by the whole id (the part before its colon is not unique), or by its digest where that is no file name.
                if (string.IsNullOrEmpty(scUID)) return null;
                var name = scUID.Replace(':', '_');
                if (name.Length > 150 || !VerifiedXCore.Utilities.NFTAssetFileUtility.IsSafeScUidFolder(name))
                    name = "id-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(scUID))).ToLowerInvariant();
                return path + name + ".trlm";
            }

            private static async Task SaveSCLocalyAsync(SmartContractMain scMain, string scText)
            {
                try
                {
                    if (LocalSourcePath(scMain.SmartContractUID) is not { } file)
                    {
                        SCLogUtility.Log($"Refused to save the source of a contract whose UID is not a file name: {scMain.SmartContractUID}", "SmartContractMain.SaveSCLocaly()");
                        return;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    // In place: one source for each contract, whatever came before.
                    await File.WriteAllTextAsync(file, scText);
                }
                catch (Exception ex)
                {
                    SCLogUtility.Log($"Failed to save smart contract locally: {scMain.SmartContractUID}. Error Message: {ex.ToString()}",
                    "SmartContractMain.SaveSCLocally(SmartContractMain scMain, string scText)");
                }
            }

            /// <summary>Tests only: runs with a body's text as <see cref="CreateSmartContract"/> is about to run it.</summary>
            internal static Action<string>? CreateForTests;

            // Runs on past the caller (block apply waits for it only so long): inside DbBackgroundWork, so closing the stores waits
            // for it. While a close is under way the contract is not saved.
            /// <remarks><paramref name="chainUid"/>: the id the chain holds the contract under, when the code is the chain's or a
            /// transaction's for it; the copy is then kept as <see cref="SaveReadCopy"/> keeps it, <paramref name="solicited"/> for one
            /// this wallet bought or asked for.</remarks>
            public static void CreateSmartContract(string scText, bool alreadyDecoded = false, string? chainUid = null, bool solicited = false) => VerifiedXCore.Utilities.SafeTask.Forget(VerifiedXCore.Data.DbBackgroundWork.RunAsync(() => CreateSmartContractAsync(scText, alreadyDecoded, chainUid, solicited)), "SmartContractData.CreateSmartContract");

            /// <summary>
            /// As <see cref="CreateSmartContract"/> with the chain's id, for a caller that asked for the contract and answers whether
            /// a copy was kept: true only when one was saved (or one was there already).
            /// </summary>
            public static async Task<bool> CreateReadCopyAsync(string scText, string chainUid)
            {
                var kept = false;
                var ran = await VerifiedXCore.Data.DbBackgroundWork.RunAsync(async () => kept = await CreateSmartContractAsync(scText, false, chainUid, solicited: true));
                return ran && kept;
            }

            /// <returns>Whether a copy was saved.</returns>
            private static async Task<bool> CreateSmartContractAsync(string scText, bool alreadyDecoded, string? chainUid, bool solicited = false)
            {
                try
                {
                    using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(); // for a request: a few are read at a time
                    // The body may come from a block's transaction this node was sent: it is unpacked and read within the
                    // size and nesting limits of a new body before anything runs it.
                    if (VerifiedXCore.Services.LedgerIntegrityRules.ContractBodyReadRefusal(scText, alreadyDecoded, out var textFromByte) is { } refusal)
                    {
                        SCLogUtility.Log($"Refused to save a contract: {refusal}", "SmartContractMain.CreateSmartContractAsync()");
                        return false;
                    }
                    CreateForTests?.Invoke(textFromByte!);

                    if (textFromByte != null && textFromByte.TrimStart().StartsWith("#", StringComparison.Ordinal))
                        throw new InvalidOperationException("A contract body cannot be a console command.");

                    // Within one read's budget, as every other read of a stored body: a body can grow with the date, and past
                    // the budget it is not saved (its owner in the state is unchanged).
                    using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin();
                    var tree = VerifiedXCore.Services.LedgerIntegrityRules.ParseContractBody(textFromByte!);
                    budget.CallWorkPerRun = VerifiedXCore.Services.LedgerIntegrityRules.ContractCallWork(tree.Root, out var builtins).Work;
                    budget.Builtins = builtins;
                    budget.BodyText = VerifiedXCore.Services.LedgerIntegrityRules.ParsedBodyUnits(textFromByte!, tree);

                    var repl = new TrilliumRepl();
                    repl.Run("#reset");
                    repl.Run(VerifiedXCore.Services.ContractClock.Prepare(textFromByte)); // in a block: the block's time, not this node's clock

                    var scUID = repl.Run(@"GetNFTId()").Value.ToString();
                    var features = repl.Run(@"GetNFTFeatures()").Value.ToString();

                    var minterName = repl.Run(@"MinterName").Value.ToString();
                    var name = repl.Run(@"Name").Value.ToString();
                    var description = repl.Run(@"Description").Value.ToString();
                    var minterAddress = repl.Run(@"MinterAddress").Value.ToString();
                    var fileSize = Convert.ToInt32(repl.Run(@"FileSize").Value.ToString());
                    var fileName = repl.Run(@"FileName").Value.ToString();
                    var assetAuthorName = repl.Run(@"AssetAuthorName").Value.ToString();

                    var scVersion = repl.Run(@"SCVersion").Value != null ? (int)repl.Run(@"SCVersion").Value : 0;
                    var properties = repl.Run(@"getProperties(Properties)").Value;

                    var mainData = repl.Run(@"NftMain(""nftdata"")").Value.ToString();
                    var mainDataArray = mainData.Split(new string[] { "|->" }, StringSplitOptions.None);

                    var assetData = repl.Run(@"NftMain(""getnftassetdata"")").Value.ToString();
                    var assetDataArray = assetData.Split(new string[] { "|->" }, StringSplitOptions.None);

                    var extension = !string.IsNullOrWhiteSpace(fileName) ? Path.GetExtension(fileName) : "";
                    var smartContractMain = GetSmartContractMain(name, description, minterAddress, minterName, scUID, features, scVersion);
                    if (properties != null)
                    {
                        smartContractMain.Properties = (Dictionary<string, string>)properties;
                    }
                    var smartContractAssset = SmartContractAsset.GetSmartContractAsset(assetAuthorName, fileName, "Asset Folder", extension, fileSize);
                    smartContractMain.SmartContractAsset = smartContractAssset;


                    if (!string.IsNullOrWhiteSpace((string)features))
                    {
                        List<SmartContractFeatures> featuresList = new List<SmartContractFeatures>();
                        var feats = (string)features;
                        if (feats.Contains(":"))
                        {
                            var featureList = feats.Split(':');
                            foreach (var feature in featureList)
                            {
                                SmartContractFeatures scFeature = new SmartContractFeatures();
                                var featureName = (FeatureName)Convert.ToInt32(feature);
                                switch (featureName)
                                {
                                    case FeatureName.Royalty:
                                        var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                                        var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                                        var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                                        scFeature.FeatureName = FeatureName.Royalty;
                                        scFeature.FeatureFeatures = royaltyFeature;

                                        featuresList.Add(scFeature);
                                        break;
                                    case FeatureName.Token:
                                        {
                                            var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                            if (tokenObject != null)
                                            {
                                                var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                                var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                                if (tokenData != null)
                                                {
                                                    var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                                    scFeature.FeatureName = FeatureName.Token;
                                                    scFeature.FeatureFeatures = tokenFeature;
                                                    featuresList.Add(scFeature);
                                                    smartContractMain.IsToken = true;
                                                }
                                            }
                                            break;
                                        }
                                    case FeatureName.Tokenization:
                                        {
                                            var assetName = repl.Run(@"AssetName").Value;
                                            var assetTicker = repl.Run(@"AssetTicker").Value;
                                            var depositAddress = repl.Run(@"DepositAddress").Value;
                                            var pubKeyProofs = repl.Run(@"GetPublicKeyProofs()").Value;
                                            var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                            if (assetName != null && assetTicker != null && depositAddress != null && pubKeyProofs != null)
                                            {
                                                TokenizationFeature tokenizationFeature = new TokenizationFeature
                                                {
                                                    AssetName = assetName.ToString(),
                                                    AssetTicker = assetTicker.ToString(),
                                                    PublicKeyProofs = pubKeyProofs.ToString(),
                                                    DepositAddress = depositAddress.ToString(),
                                                    ImageBase = imageBase
                                                    
                                                };

                                                scFeature.FeatureName = FeatureName.Tokenization;
                                                scFeature.FeatureFeatures = tokenizationFeature;

                                                featuresList.Add(scFeature);
                                            }

                                            break;
                                        }
                                    case FeatureName.MultiAsset:
                                        var multiAssetList = new List<string>();
                                        var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                                        for (int i = 1; i <= multiAssetCount; i++)
                                        {
                                            var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                            var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                            multiAssetList.Add(ma);
                                        }

                                        var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                                        scFeature.FeatureName = FeatureName.MultiAsset;
                                        scFeature.FeatureFeatures = multiAssetFeatureList;
                                        featuresList.Add(scFeature);
                                        break;
                                    case FeatureName.Evolving:
                                        var evolveList = new List<string>();
                                        var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());
                                        Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                                        for (int i = 1; i <= evolveCount; i++)
                                        {
                                            var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                            var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                            evolveList.Add(ev);

                                            var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                            if (evP != null)
                                            {
                                                evoPropertiesDict.Add(i, evP);
                                            }
                                        }

                                        var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict);
                                        var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                                        if (isDynamic == true)
                                        {
                                            var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                            var evolveState = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                            var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveState).FirstOrDefault();
                                            if (evolveFeature != null)
                                            {
                                                evolveFeature.IsCurrentState = true;
                                            }
                                        }

                                        scFeature.FeatureName = FeatureName.Evolving;
                                        scFeature.FeatureFeatures = evolveFeatureList;
                                        featuresList.Add(scFeature);
                                        break;
                                    default:
                                        break;
                                }

                            }
                        }
                        else /////////////////////////////////////////////////////////////////////////////////////////////////////
                        {
                            SmartContractFeatures scFeature = new SmartContractFeatures();
                            var featureName = (FeatureName)Convert.ToInt32(feats);
                            switch (featureName)
                            {
                                case FeatureName.Royalty:
                                    var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                                    var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                                    var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                                    scFeature.FeatureName = FeatureName.Royalty;
                                    scFeature.FeatureFeatures = royaltyFeature;

                                    featuresList.Add(scFeature);
                                    break;
                                case FeatureName.Token:
                                    {
                                        var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                        if (tokenObject != null)
                                        {
                                            var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                            var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                            if (tokenData != null)
                                            {
                                                var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                                scFeature.FeatureName = FeatureName.Token;
                                                scFeature.FeatureFeatures = tokenFeature;
                                                featuresList.Add(scFeature);
                                                smartContractMain.IsToken = true;
                                            }
                                        }
                                        break;
                                    }

                                case FeatureName.Tokenization:
                                    {
                                        var assetName = repl.Run(@"AssetName").Value;
                                        var assetTicker = repl.Run(@"AssetTicker").Value;
                                        var depositAddress = repl.Run(@"DepositAddress").Value;
                                        var pubKeyProofs = repl.Run(@"GetPublicKeyProofs()").Value;
                                        var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                        if (assetName != null && assetTicker != null && depositAddress != null && pubKeyProofs != null)
                                        {
                                            TokenizationFeature tokenizationFeature = new TokenizationFeature
                                            {
                                                AssetName = assetName.ToString(),
                                                AssetTicker = assetTicker.ToString(),
                                                PublicKeyProofs = pubKeyProofs.ToString(),
                                                DepositAddress = depositAddress.ToString(),
                                                ImageBase = imageBase
                                            };

                                            scFeature.FeatureName = FeatureName.Tokenization;
                                            scFeature.FeatureFeatures = tokenizationFeature;

                                            featuresList.Add(scFeature);
                                        }

                                        break;
                                    }
                                case FeatureName.MultiAsset:
                                    var multiAssetList = new List<string>();
                                    var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                                    for (int i = 1; i <= multiAssetCount; i++)
                                    {
                                        var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                        var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                        multiAssetList.Add(ma);
                                    }
                                    var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                                    scFeature.FeatureName = FeatureName.MultiAsset;
                                    scFeature.FeatureFeatures = multiAssetFeatureList;
                                    featuresList.Add(scFeature);
                                    break;
                                case FeatureName.Evolving:
                                    var evolveList = new List<string>();
                                    Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                                    var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());
                                    for (int i = 1; i <= evolveCount; i++)
                                    {
                                        var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                        var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                        evolveList.Add(ev);

                                        var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                        if (evP != null)
                                        {
                                            evoPropertiesDict.Add(i, evP);
                                        }
                                    }

                                    var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict);

                                    var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                                    if (isDynamic == true)
                                    {
                                        var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                        var evolveState = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                        var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveState).FirstOrDefault();
                                        if (evolveFeature != null)
                                        {
                                            evolveFeature.IsCurrentState = true;

                                        }

                                        var evoDynamicList = evolveFeatureList.Where(x => x.EvolveBlockHeight != null || x.EvolveDate != null).ToList();
                                        if (evoDynamicList.Count() > 0)
                                        {
                                            foreach (var evo in evoDynamicList)
                                            {
                                                var update = evolveFeatureList.Where(x => x.EvolutionState == evo.EvolutionState).FirstOrDefault();
                                                if (update != null)
                                                    update.IsDynamic = true;
                                            }
                                        }

                                    }

                                    scFeature.FeatureName = FeatureName.Evolving;
                                    scFeature.FeatureFeatures = evolveFeatureList;
                                    featuresList.Add(scFeature);
                                    break;
                                default:
                                    break;
                            }
                        }

                        smartContractMain.Features = featuresList;
                    }

                    budget.Dispose(); // the read is done: whether the contract is a vault is asked within a budget of its own
                    if (chainUid != null)
                    {
                        smartContractMain.SmartContractUID = chainUid; // the local text names the id the copy is kept under
                        if (!solicited)
                        {
                            // A contract it was sent: no source file is written (nothing reads it), so the text is not rebuilt.
                            smartContractMain.IsMinter = false;
                            smartContractMain.IsPublished = true;
                            return SaveReadCopy(smartContractMain, chainUid, scText) != null;
                        }
                    }
                    var result = await SmartContractWriterService.WriteSmartContractFromTX(smartContractMain);
                    if (chainUid != null) return SaveReadCopy(result.Item2, chainUid, scText, result.Item1, solicited) != null;
                    SaveSmartContract(result.Item2, result.Item1);
                    return true;
                }
                catch (Exception ex) when (ex is VerifiedXCore.Trillium.ContractReadLimitException or global::Trillium.CodeAnalysis.EvaluationLimitException)
                {
                    SCLogUtility.Log($"A contract was not saved, reading it takes too much: {ex.Message}", "SmartContractMain.CreateSmartContractAsync()");
                    return false;
                }
                catch (Exception ex)
                {
                    return false;
                }
            }
        }

        /// <summary>Tests only: runs as a contract is decompiled (a fault of the decompiler or of this node).</summary>
        internal static Action<string>? DecompileForTests;

        /// <summary>
        /// Reads a contract body by running it. While a transaction is judged from Globals.StoredReadBudgetHeight the read
        /// runs within a budget of its own (<see cref="VerifiedXCore.Trillium.ContractReadScope"/>), and a limit that stops
        /// it, of the budget or of a run, is thrown as ContractReadLimitException and refuses the transaction. What this node reads for
        /// itself has such a budget too (<see cref="ReadForItself"/>).
        /// </summary>
        public static SmartContractMain GenerateSmartContractInMemory(string scText) => GenerateSmartContractInMemory(scText, out _);

        /// <summary>
        /// A read this node makes for itself (ContractReadScope.ReadsForItself): its wallet, an API request, another node or a shop asks. It
        /// has the budget a judged read has, alone: over a limit it fails, with ContractReadLimitException, and no later read does for it.
        /// A failure only that budget can have made is told the same way, so it is not taken for the code's own
        /// (VBTCService.DecompileFailureSettled), which a block's apply takes too. Kept a short while, as a refused one at admission.
        /// </summary>
        private static SmartContractMain ReadForItself(string scText)
        {
            var key = $"{VerifiedXCore.Services.LedgerIntegrityRules.BodyDigest(scText)}|itself|{VerifiedXCore.Services.ContractClock.HeightNow()}";
            if (RefusedReads.TryGet(key, out var refused) && refused.Until > VerifiedXCore.Utilities.TimeUtil.GetTime())
                throw new VerifiedXCore.Trillium.ContractReadLimitException(refused.Why);
            using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin();
            TrilliumRepl? runs = null;
            try { return ReadInMemory(scText, budget, ref runs); }
            catch (Exception ex) when (ex is VerifiedXCore.Trillium.ContractReadLimitException
                || (ex is global::Trillium.CodeAnalysis.EvaluationLimitException && budget.RunHadLess))
            {
                RefusedReads.Set(key, (VerifiedXCore.Utilities.TimeUtil.GetTime() + RefusedReadSeconds, Short(ex.Message)));
                throw new VerifiedXCore.Trillium.ContractReadLimitException(Short(ex.Message));
            }
        }

        /// <summary>Why a read failed, as much of it as is kept: a fault can repeat a text the code made.</summary>
        private static string Short(string why) => why.Length > 200 ? why[..200] : why;

        /// <summary>
        /// As <see cref="GenerateSmartContractInMemory(string)"/>, giving the read work its budget counted and the length of the
        /// code (<see cref="VerifiedXCore.Trillium.ContractReadUnits"/>): none when no judgement's budget was open.
        /// <paramref name="readUnits"/> is set to the work spent also when the read fails with anything but a limit's stop,
        /// before that is thrown on: a body can run a long while and then fail, and that work counts as a finished read's.
        /// <para>Where a transaction is judged or a block applied, a fault of this node while the code runs (its memory, its disk:
        /// LedgerIntegrityRules.RunFaultIsThisNodes) is no answer about the code, as one while its text is read is none: the read is made
        /// again, three times in all, and a fault that lasts is thrown as NodeStateFaultException.</para>
        /// </summary>
        internal static SmartContractMain GenerateSmartContractInMemory(string scText, out VerifiedXCore.Trillium.ContractReadUnits readUnits)
        {
            readUnits = default;
            if (VerifiedXCore.Trillium.ContractReadScope.ReadsForItself)
                return ReadForItself(scText);
            for (var tries = 1; ; tries++)
            {
                TrilliumRepl? runs = null;
                try { return ReadForTheChain(scText, out readUnits, ref runs); }
                catch (Exception ex) when (VerifiedXCore.Services.LedgerIntegrityRules.RunFaultIsThisNodes(ex, scText, runs))
                {
                    // (Within a budget its caller opened the failed run is counted already, and a second read would count again: not made.)
                    if (tries >= 3 || VerifiedXCore.Trillium.ContractReadBudget.Active != null) throw VerifiedXCore.Services.LedgerIntegrityRules.CodeNotRead(ex);
                }
            }
        }

        /// <summary>One read of <see cref="GenerateSmartContractInMemory(string, out VerifiedXCore.Trillium.ContractReadUnits)"/>. <paramref name="runs"/>: what ran the code, set once it is about to.</summary>
        private static SmartContractMain ReadForTheChain(string scText, out VerifiedXCore.Trillium.ContractReadUnits readUnits, ref TrilliumRepl? runs)
        {
            readUnits = default;
            using var budget = VerifiedXCore.Trillium.ContractReadScope.BudgetForRead();
            if (budget == null)
                return ReadInMemory(scText, null, ref runs);
            // Each read has a budget of its own, so whether one is stopped depends on the body and the height it is judged
            // for. At admission (no block clock) a stop is kept a short while (RefusedReadSeconds), for every reader of the
            // body: the same stop refuses the transaction again without reading, where each refused call against an
            // over-budget stored body (an owner's empty Update(), say) read it in full, once for each rule that reads it.
            // Never in a block, which reads under its own clock every time.
            var digest = VerifiedXCore.Services.ContractClock.IsSet ? null : VerifiedXCore.Services.LedgerIntegrityRules.BodyDigest(scText);
            var refusedKey = digest == null ? null : $"{digest}|{VerifiedXCore.Trillium.ContractReadScope.Height}";
            if (refusedKey != null && RefusedReads.TryGet(refusedKey, out var refused) && refused.Until > VerifiedXCore.Utilities.TimeUtil.GetTime())
                throw VerifiedXCore.Trillium.ContractReadScope.Note(refused.Why);
            // A read that fails with anything else (a feature list that is not a number) fails again alike as long as what the
            // code can see is the same: failed twice, it is kept as long, and fails again with the same units and without
            // reading. Never in a block either.
            var tip = VerifiedXCore.Services.ContractClock.HeightNow();
            // In a block a read that failed is taken by every later check there, which reads under the same clock: each check that
            // finds no answer kept read the body again, and its work is counted once.
            var failedInBlock = digest == null && VerifiedXCore.Trillium.ContractReadWork.InBlock
                ? $"failed|{VerifiedXCore.Services.LedgerIntegrityRules.BodyDigest(scText)}|{VerifiedXCore.Services.ContractClock.BlockTime}|{tip}|{VerifiedXCore.Trillium.ContractReadScope.Height}" : null;
            if (failedInBlock != null && VerifiedXCore.Trillium.ContractReadWork.TryAnswered(failedInBlock, out var answer) && answer is FailedInBlock before)
            {
                readUnits = before.Units;
                if (before.HeightHanded) VerifiedXCore.Services.ContractClock.TipHeight(); // as the read would have been handed it
                throw new InvalidOperationException(before.Why);
            }
            // What the producer read of it for the block it is making, in an earlier pass (CraftReads).
            var craftKey = digest == null && VerifiedXCore.Trillium.ContractReadScope.Height is long judgedFor ? VerifiedXCore.Trillium.CraftReads.KeyOf(scText, judgedFor) : null;
            if (VerifiedXCore.Trillium.CraftReads.Stored(craftKey) is { } made)
            {
                readUnits = made.Units;
                if (made.HeightHanded) VerifiedXCore.Services.ContractClock.TipHeight(); // as the read would have been handed it
                return made.Read ?? throw new InvalidOperationException(made.Why);
            }
            var failedKey = digest != null && VerifiedXCore.Services.LedgerIntegrityRules.ReadDependsOn(scText, digest, tip) is { } seen ? $"{refusedKey}|{seen}" : null;
            if (failedKey != null && FailedReads.TryGet(failedKey, out var failed) && failed.Times >= 2 && failed.Until > VerifiedXCore.Utilities.TimeUtil.GetTime())
            {
                readUnits = failed.Units;
                if (failed.HeightHanded) VerifiedXCore.Services.ContractClock.TipHeight(); // as the read would have been handed it
                throw new InvalidOperationException(failed.Why);
            }
            var heightMark = VerifiedXCore.Services.ContractClock.HeightMark;
            try
            {
                var read = ReadInMemory(scText, budget, ref runs);
                readUnits = VerifiedXCore.Trillium.ContractReadUnits.Of(budget, budget.BodyText); // what the read itself counted: the text is not read again for it
                VerifiedXCore.Trillium.CraftReads.Keep(craftKey, new(read, null, readUnits, VerifiedXCore.Services.ContractClock.HeightHandedSince(heightMark) != null));
                return read;
            }
            catch (VerifiedXCore.Trillium.ContractReadLimitException ex) { throw Refused(refusedKey, ex.Message); }
            catch (global::Trillium.CodeAnalysis.EvaluationLimitException ex) { throw Refused(refusedKey, ex.Message); }
            catch (Exception ex)
            {
                readUnits = VerifiedXCore.Trillium.ContractReadUnits.Of(budget, VerifiedXCore.Services.LedgerIntegrityRules.BodyTextUnits(scText));
                var handed = VerifiedXCore.Services.ContractClock.HeightHandedSince(heightMark);
                if ((handed == null || handed == tip) && !StateData.IsNodeLocalFault(ex)) // never a fault of this node
                {
                    var why = Short(ex.Message);
                    VerifiedXCore.Trillium.CraftReads.Keep(craftKey, new(null, why, readUnits, handed != null));
                    if (failedInBlock != null) VerifiedXCore.Trillium.ContractReadWork.NoteFirstRead(failedInBlock, 0, new FailedInBlock(why, readUnits, handed != null));
                    if (failedKey != null)
                    {
                        var now = VerifiedXCore.Utilities.TimeUtil.GetTime();
                        var times = FailedReads.TryGet(failedKey, out var earlier) && earlier.Until > now ? earlier.Times + 1 : 1;
                        FailedReads.Set(failedKey, (now + RefusedReadSeconds, times, why, readUnits, handed != null));
                    }
                }
                throw;
            }
        }

        /// <summary>
        /// Reads the code of a contract in state. One that is a vault the chain watches (VBTCService.IsKnownVault) is read without the limits
        /// of a read, as the apply of its creation read it: it may have been made when a read counted less, every node says the same of it,
        /// whether it kept what the apply read or reads it again after a start, and what it holds can be signed for as long as it is there.
        /// </summary>
        public static SmartContractMain ReadStored(SmartContractStateTrei state) => ReadStored(state.SmartContractUID, state.ContractData);

        /// <summary><see cref="ReadStored(SmartContractStateTrei)"/> for a caller that has the id and the code in state.</summary>
        internal static SmartContractMain ReadStored(string? scUID, string contractData)
        {
            using var asApplied = VerifiedXCore.Bitcoin.Services.VBTCService.IsKnownVault(scUID, VerifiedXCore.Bitcoin.Services.VBTCService.RuleHeight)
                ? VerifiedXCore.Trillium.ContractReadScope.Suspend(VerifiedXCore.Trillium.ContractReadScope.ForItself) : null;
            return GenerateSmartContractInMemory(contractData);
        }

        /// <summary>
        /// The body <paramref name="scText"/> a transaction carries, read as <see cref="GenerateSmartContractInMemory(string)"/> reads it,
        /// for the rules and the apply that only look at the answer: what the contract-body rule read of it for the same block, or the
        /// same judgement at admission, is taken where it is kept (<see cref="KeepCarried"/>), and the code is not run again. Only a
        /// read whose answer no limit can have changed is kept, and it is as of the same height and time (or its code does not read the
        /// clock), so this one would answer alike.
        /// Not to be changed by the caller.
        /// </summary>
        internal static SmartContractMain ReadCarriedInMemory(string scText)
        {
            if (string.IsNullOrEmpty(scText)) return GenerateSmartContractInMemory(scText);
            var digest = VerifiedXCore.Services.LedgerIntegrityRules.BodyDigest(scText);
            if (VerifiedXCore.Trillium.ContractReadWork.Carried(digest) is not { } kept || kept.Height != VerifiedXCore.Services.ContractClock.HeightNow()
                || (kept.Time != VerifiedXCore.Services.ContractClock.BlockTime && !VerifiedXCore.Services.LedgerIntegrityRules.ContractCodeIsTimeless(scText, digest)))
                return GenerateSmartContractInMemory(scText);
            return kept.Read ?? throw new InvalidOperationException(kept.Why);
        }

        /// <summary>Keeps what the contract-body rule read of a carried body, or why its code cannot be read, for <see cref="ReadCarriedInMemory"/>.</summary>
        internal static void KeepCarried(string scText, SmartContractMain? read, string? why)
        {
            var digest = VerifiedXCore.Services.LedgerIntegrityRules.BodyDigest(scText);
            VerifiedXCore.Trillium.ContractReadWork.KeepCarried(digest,
                new(read, why == null ? null : Short(why), VerifiedXCore.Services.ContractClock.BlockTime, VerifiedXCore.Services.ContractClock.HeightNow()));
            if (why == null) VerifiedXCore.Services.LedgerIntegrityRules.NoteCarriedRead(digest, read);
        }

        /// <summary>Why a budgeted read of a body failed in the block being judged, other than by a limit, the units it counted and whether the code was handed the chain height.</summary>
        private sealed record FailedInBlock(string Why, VerifiedXCore.Trillium.ContractReadUnits Units, bool HeightHanded);

        /// <summary>How long, in seconds, admission keeps a body's read that a limit stopped (<see cref="GenerateSmartContractInMemory(string, out VerifiedXCore.Trillium.ContractReadUnits)"/>).</summary>
        internal const long RefusedReadSeconds = 30;

        /// <summary>Bodies whose read a limit stopped at admission, by digest and height: until when, and why.</summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, (long Until, string Why)> RefusedReads = new(4_096, StringComparer.Ordinal);

        private static VerifiedXCore.Trillium.ContractReadLimitException Refused(string? key, string why)
        {
            if (key != null) RefusedReads.Set(key, (VerifiedXCore.Utilities.TimeUtil.GetTime() + RefusedReadSeconds, why));
            return VerifiedXCore.Trillium.ContractReadScope.Note(why);
        }

        /// <summary>
        /// Bodies whose read failed at admission other than by a limit, by digest, height and what the code can see
        /// (LedgerIntegrityRules.ReadDependsOn): until when, how often in a row, why, the units it spent, and whether the code
        /// was handed the chain height. Taken from the second failure on: one alone may have been this node's.
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, (long Until, int Times, string Why, VerifiedXCore.Trillium.ContractReadUnits Units, bool HeightHanded)> FailedReads = new(4_096, StringComparer.Ordinal);

        /// <summary>Tests only: forgets every kept stop and failure.</summary>
        internal static void ForgetRefusedReads() { RefusedReads.Clear(); FailedReads.Clear(); }

        private static SmartContractMain ReadInMemory(string scText, VerifiedXCore.Trillium.ContractReadBudget? budget, ref TrilliumRepl? runs)
        {
            using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(); // for a request: a few are read at a time
            DecompileForTests?.Invoke(scText);
            // (A fault of this node while it unpacks or parses the code is no answer about it: LedgerIntegrityRules.ReadText.)
            var textFromByte = VerifiedXCore.Services.LedgerIntegrityRules.ReadText(scText, packed: true, () => VerifiedXCore.Services.LedgerIntegrityRules.UnpackedText(scText));
            // The runner treats a one-line text that starts with '#' as a console command, and one of those reads and
            // runs a file from this node's own disk (#load). A contract body is code, never a command.
            if (textFromByte.AsSpan().TrimStart().StartsWith("#", StringComparison.Ordinal)) // no copy of the text: outside ReadText, a lack of memory for it would say something of the code
                throw new InvalidOperationException("A contract body cannot be a console command.");
            // Within a read's own budget the work its calls lay out is counted for every run, as the carried-body rules
            // count it (the clock calls a block answers with code included). Outside a block's clock (admission) the
            // body is counted as the next block will compile it, with the clock function written in front of it, so
            // what admission takes a block can include.
            if (budget != null)
            {
                budget.BodyText = VerifiedXCore.Trillium.ContractReadWork.TextUnits(textFromByte);
                VerifiedXCore.Services.LedgerIntegrityRules.ReadText(textFromByte, packed: false, () =>
                {
                    var tree = VerifiedXCore.Services.LedgerIntegrityRules.ParseContractBody(textFromByte);
                    budget.BodyText = VerifiedXCore.Services.LedgerIntegrityRules.ParsedBodyUnits(textFromByte, tree); // what a block counts for it
                    budget.CallWorkPerRun = VerifiedXCore.Services.LedgerIntegrityRules.ContractCallWork(tree.Root, out var builtins).Work;
                    budget.Builtins = builtins;
                    if (!VerifiedXCore.Services.ContractClock.IsSet && VerifiedXCore.Trillium.ContractReadScope.Height is long height)
                        budget.BodyCompileWork = VerifiedXCore.Services.LedgerIntegrityRules.ClockCompileWork(textFromByte, tree.Root, height);
                    return true;
                });
            }

            var repl = new TrilliumRepl { ContractCode = textFromByte }; // new, so there is nothing to #reset, which looks for a folder on disk each time
            runs = repl;
            repl.Run(VerifiedXCore.Services.LedgerIntegrityRules.ReadText(textFromByte, packed: false, () => VerifiedXCore.Services.ContractClock.Prepare(textFromByte))); // in a block: the block's time, not this node's clock

            var scUID = repl.Run(@"GetNFTId()").Value.ToString();
            var features = repl.Run(@"GetNFTFeatures()").Value.ToString();

            var minterName = repl.Run(@"MinterName").Value.ToString();
            var name = repl.Run(@"Name").Value.ToString();
            var description = repl.Run(@"Description").Value.ToString();
            var minterAddress = repl.Run(@"MinterAddress").Value.ToString();
            var fileSize = Convert.ToInt32(repl.Run(@"FileSize").Value.ToString());
            var fileName = repl.Run(@"FileName").Value.ToString();
            var assetAuthorName = repl.Run(@"AssetAuthorName").Value.ToString();
            var scVersion = repl.Run(@"SCVersion").Value != null ? (int)repl.Run(@"SCVersion").Value : 0;
            var properties = repl.Run(@"getProperties(Properties)").Value;

            var mainData = repl.Run(@"NftMain(""nftdata"")").Value.ToString();
            var mainDataArray = mainData.Split(new string[] { "|->" }, StringSplitOptions.None);

            var assetData = repl.Run(@"NftMain(""getnftassetdata"")").Value.ToString();
            var assetDataArray = assetData.Split(new string[] { "|->" }, StringSplitOptions.None);

            var smartContractMain = GetSmartContractMain(name, description, minterAddress, minterName, scUID, features, scVersion);
            
            var extension = !string.IsNullOrWhiteSpace(fileName) ? Path.GetExtension(fileName) : "";
            var smartContractAssset = SmartContractAsset.GetSmartContractAsset(assetAuthorName, fileName, "Asset Folder", extension, fileSize);
            smartContractMain.SmartContractAsset = smartContractAssset;

            if (properties != null)
            {
                smartContractMain.Properties = (Dictionary<string, string>)properties;
            }

            if (!string.IsNullOrWhiteSpace((string)features))
            {
                List<SmartContractFeatures> featuresList = new List<SmartContractFeatures>();
                var feats = (string)features;
                if (feats.Contains(":"))
                {
                    var featureList = feats.Split(':');
                    foreach (var feature in featureList)
                    {
                        SmartContractFeatures scFeature = new SmartContractFeatures();
                        var featureName = (FeatureName)Convert.ToInt32(feature);
                        switch (featureName)
                        {
                            case FeatureName.Royalty:
                                var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                                var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                                var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                                scFeature.FeatureName = FeatureName.Royalty;
                                scFeature.FeatureFeatures = royaltyFeature;

                                featuresList.Add(scFeature);
                                break;

                            case FeatureName.Token:
                                {
                                    var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                    if (tokenObject != null)
                                    {
                                        var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                        var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                        if (tokenData != null)
                                        {
                                            var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                            scFeature.FeatureName = FeatureName.Token;
                                            scFeature.FeatureFeatures = tokenFeature;
                                            featuresList.Add(scFeature);
                                            smartContractMain.IsToken = true;
                                        }
                                    }
                                    break;
                                }
                            case FeatureName.Tokenization:
                                {
                                    var assetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                    var assetTicket = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                    var depositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "ERROR";
                                    var proofs =  repl.Run(@"GetPublicKeyProofs()").Value != null ? repl.Run(@"GetPublicKeyProofs()").Value.ToString() : "ERROR";
                                    var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                    var tokenizationFeature = new TokenizationFeature { 
                                        AssetName = assetName,
                                        AssetTicker = assetTicket,
                                        DepositAddress = depositAddress,
                                        PublicKeyProofs = proofs,
                                        ImageBase = imageBase
                                    };

                                    scFeature.FeatureName = FeatureName.Tokenization;
                                    scFeature.FeatureFeatures = tokenizationFeature;
                                    featuresList.Add(scFeature);
                                    break;
                                }
                            case FeatureName.TokenizationV2:
                                {
                                    var v2AssetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                    var v2AssetTicker = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                    var v2DepositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "";
                                    var v2Version = repl.Run(@"TokenizationVersion").Value != null ? (int)repl.Run(@"TokenizationVersion").Value : 2;
                                    var v2Threshold = repl.Run(@"RequiredThreshold").Value != null ? (int)repl.Run(@"RequiredThreshold").Value : 0;
                                    var v2ProofBlockHeight = repl.Run(@"ProofBlockHeight").Value != null ? Convert.ToInt64(repl.Run(@"ProofBlockHeight").Value.ToString()) : 0L;
                                    var v2FrostGroupKey = repl.Run(@"GetFrostGroupPublicKey()").Value != null ? repl.Run(@"GetFrostGroupPublicKey()").Value.ToString() : "";
                                    var v2CeremonyId = repl.Run(@"GetCeremonyId()").Value != null ? repl.Run(@"GetCeremonyId()").Value.ToString() : "";
                                    var v2ValidatorSnapshot = repl.Run(@"GetValidatorSnapshot()").Value != null ? repl.Run(@"GetValidatorSnapshot()").Value.ToString() : "";
                                    var v2DkgProofRaw = repl.Run(@"GetDKGProof()").Value != null ? repl.Run(@"GetDKGProof()").Value.ToString() : "";
                                    var v2ImageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";
                                    // S3C (§5.4): absent getter → null Value → defaults (IsS3C=false, Linked=null) for pre-S3C contracts
                                    var v2IsS3C = (repl.Run(@"GetIsStC()").Value != null ? repl.Run(@"GetIsStC()").Value.ToString() : "false") == "true";
                                    var v2LinkedRaw = repl.Run(@"GetLinkedContractUID()").Value != null ? repl.Run(@"GetLinkedContractUID()").Value.ToString() : "";
                                    string? v2LinkedContractUID = string.IsNullOrEmpty(v2LinkedRaw) ? null : v2LinkedRaw;

                                    // Parse DKG proof (format: "proof|->blockHeight")
                                    var v2DkgProof = "";
                                    if (!string.IsNullOrEmpty(v2DkgProofRaw) && v2DkgProofRaw.Contains("|->"))
                                    {
                                        var dkgParts = v2DkgProofRaw.Split(new string[] { "|->" }, StringSplitOptions.None);
                                        v2DkgProof = dkgParts[0];
                                    }
                                    else
                                    {
                                        v2DkgProof = v2DkgProofRaw;
                                    }

                                    // Parse validator snapshot (comma-separated)
                                    var v2ValidatorList = new List<string>();
                                    if (!string.IsNullOrEmpty(v2ValidatorSnapshot))
                                    {
                                        v2ValidatorList = v2ValidatorSnapshot.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                                    }

                                    var tokenizationV2Feature = new TokenizationV2Feature
                                    {
                                        AssetName = v2AssetName,
                                        AssetTicker = v2AssetTicker,
                                        DepositAddress = v2DepositAddress,
                                        Version = v2Version,
                                        FrostGroupPublicKey = v2FrostGroupKey,
                                        ValidatorAddressesSnapshot = v2ValidatorList,
                                        RequiredThreshold = v2Threshold,
                                        DKGProof = v2DkgProof,
                                        ProofBlockHeight = v2ProofBlockHeight,
                                        CeremonyId = v2CeremonyId,
                                        ImageBase = v2ImageBase,
                                        IsS3C = v2IsS3C,
                                        LinkedContractUID = v2LinkedContractUID
                                    };

                                    scFeature.FeatureName = FeatureName.TokenizationV2;
                                    scFeature.FeatureFeatures = tokenizationV2Feature;
                                    featuresList.Add(scFeature);
                                    break;
                                }
                            case FeatureName.MultiAsset:
                                var multiAssetList = new List<string>();
                                var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                                for (int i = 1; i <= multiAssetCount; i++)
                                {
                                    var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                    var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                    multiAssetList.Add(ma);
                                }

                                var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                                scFeature.FeatureName = FeatureName.MultiAsset;
                                scFeature.FeatureFeatures = multiAssetFeatureList;
                                featuresList.Add(scFeature);
                                break;
                            case FeatureName.Evolving:
                                var evolveList = new List<string>();
                                Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                                var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());

                                var evolveState = repl.Run(@"GetCurrentEvolveState()");
                                var evoStateString = evolveState.Value.ToString().Replace("{*", "").Replace("}", "");
                                var evoStateNum = Convert.ToInt32(evoStateString);

                                for (int i = 1; i <= evolveCount; i++)
                                {
                                    var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                    var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                    evolveList.Add(ev);

                                    var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                    if (evP != null)
                                    {
                                        evoPropertiesDict.Add(i, evP);
                                    }
                                }

                                var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict, evoStateNum > 0 ? evoStateNum : null);

                                var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                                if (isDynamic == true)
                                {
                                    var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                    var evolveStateDynamic = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                    var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveStateDynamic).FirstOrDefault();
                                    if (evolveFeature != null)
                                    {
                                        var evoFeaturesList = evolveFeatureList.Where(x => x.IsCurrentState == true).ToList();
                                        foreach(var evoFeature in evoFeaturesList)
                                        {
                                            evoFeature.IsCurrentState = false;
                                        }
                                        evolveFeature.IsCurrentState = true;
                                        
                                    }


                                }

                                scFeature.FeatureName = FeatureName.Evolving;
                                scFeature.FeatureFeatures = evolveFeatureList;
                                featuresList.Add(scFeature);
                                break;
                            default:
                                break;
                        }

                    }
                }
                else
                {
                    SmartContractFeatures scFeature = new SmartContractFeatures();
                    var featureName = (FeatureName)Convert.ToInt32(feats);
                    switch (featureName)
                    {
                        case FeatureName.Royalty:
                            var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                            var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                            var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                            scFeature.FeatureName = FeatureName.Royalty;
                            scFeature.FeatureFeatures = royaltyFeature;

                            featuresList.Add(scFeature);
                            break;

                        case FeatureName.Token:
                            {
                                var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                if (tokenObject != null)
                                {
                                    var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                    var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                    if(tokenData != null)
                                    {
                                        var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                        scFeature.FeatureName = FeatureName.Token;
                                        scFeature.FeatureFeatures = tokenFeature;
                                        featuresList.Add(scFeature);
                                        smartContractMain.IsToken = true;
                                    }
                                }
                                break;
                            }
                        case FeatureName.Tokenization:
                            {
                                var assetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                var assetTicket = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                var depositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "ERROR";
                                var proofs = repl.Run(@"GetPublicKeyProofs()").Value.ToString();
                                var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                var tokenizationFeature = new TokenizationFeature
                                {
                                    AssetName = assetName,
                                    AssetTicker = assetTicket,
                                    DepositAddress = depositAddress,
                                    PublicKeyProofs = proofs,
                                    ImageBase = imageBase
                                };

                                scFeature.FeatureName = FeatureName.Tokenization;
                                scFeature.FeatureFeatures = tokenizationFeature;
                                featuresList.Add(scFeature);
                                break;
                            }
                        case FeatureName.TokenizationV2:
                            {
                                var v2AssetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                var v2AssetTicker = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                var v2DepositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "";
                                var v2Version = repl.Run(@"TokenizationVersion").Value != null ? (int)repl.Run(@"TokenizationVersion").Value : 2;
                                var v2Threshold = repl.Run(@"RequiredThreshold").Value != null ? (int)repl.Run(@"RequiredThreshold").Value : 0;
                                var v2ProofBlockHeight = repl.Run(@"ProofBlockHeight").Value != null ? Convert.ToInt64(repl.Run(@"ProofBlockHeight").Value.ToString()) : 0L;
                                var v2FrostGroupKey = repl.Run(@"GetFrostGroupPublicKey()").Value != null ? repl.Run(@"GetFrostGroupPublicKey()").Value.ToString() : "";
                                var v2CeremonyId = repl.Run(@"GetCeremonyId()").Value != null ? repl.Run(@"GetCeremonyId()").Value.ToString() : "";
                                var v2ValidatorSnapshot = repl.Run(@"GetValidatorSnapshot()").Value != null ? repl.Run(@"GetValidatorSnapshot()").Value.ToString() : "";
                                var v2DkgProofRaw = repl.Run(@"GetDKGProof()").Value != null ? repl.Run(@"GetDKGProof()").Value.ToString() : "";
                                var v2ImageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";
                                // S3C (§5.4): absent getter → null Value → defaults (IsS3C=false, Linked=null) for pre-S3C contracts
                                var v2IsS3C = (repl.Run(@"GetIsStC()").Value != null ? repl.Run(@"GetIsStC()").Value.ToString() : "false") == "true";
                                var v2LinkedRaw = repl.Run(@"GetLinkedContractUID()").Value != null ? repl.Run(@"GetLinkedContractUID()").Value.ToString() : "";
                                string? v2LinkedContractUID = string.IsNullOrEmpty(v2LinkedRaw) ? null : v2LinkedRaw;

                                // Parse DKG proof (format: "proof|->blockHeight")
                                var v2DkgProof = "";
                                if (!string.IsNullOrEmpty(v2DkgProofRaw) && v2DkgProofRaw.Contains("|->"))
                                {
                                    var dkgParts = v2DkgProofRaw.Split(new string[] { "|->" }, StringSplitOptions.None);
                                    v2DkgProof = dkgParts[0];
                                }
                                else
                                {
                                    v2DkgProof = v2DkgProofRaw;
                                }

                                // Parse validator snapshot (comma-separated)
                                var v2ValidatorList = new List<string>();
                                if (!string.IsNullOrEmpty(v2ValidatorSnapshot))
                                {
                                    v2ValidatorList = v2ValidatorSnapshot.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                                }

                                var tokenizationV2Feature = new TokenizationV2Feature
                                {
                                    AssetName = v2AssetName,
                                    AssetTicker = v2AssetTicker,
                                    DepositAddress = v2DepositAddress,
                                    Version = v2Version,
                                    FrostGroupPublicKey = v2FrostGroupKey,
                                    ValidatorAddressesSnapshot = v2ValidatorList,
                                    RequiredThreshold = v2Threshold,
                                    DKGProof = v2DkgProof,
                                    ProofBlockHeight = v2ProofBlockHeight,
                                    CeremonyId = v2CeremonyId,
                                    ImageBase = v2ImageBase,
                                    IsS3C = v2IsS3C,
                                    LinkedContractUID = v2LinkedContractUID
                                };

                                scFeature.FeatureName = FeatureName.TokenizationV2;
                                scFeature.FeatureFeatures = tokenizationV2Feature;
                                featuresList.Add(scFeature);
                                break;
                            }
                        case FeatureName.MultiAsset:
                            var multiAssetList = new List<string>();
                            var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                            for (int i = 1; i <= multiAssetCount; i++)
                            {
                                var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                multiAssetList.Add(ma);
                            }
                            var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                            scFeature.FeatureName = FeatureName.MultiAsset;
                            scFeature.FeatureFeatures = multiAssetFeatureList;
                            featuresList.Add(scFeature);
                            break;
                        case FeatureName.Evolving:
                            var evolveList = new List<string>();
                            Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                            var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());
                            for (int i = 1; i <= evolveCount; i++)
                            {
                                var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                evolveList.Add(ev);

                                var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                if (evP != null)
                                {
                                    evoPropertiesDict.Add(i, evP);
                                }
                            }
                            var evolveState = repl.Run(@"GetCurrentEvolveState()");
                            var evoStateString = evolveState.Value.ToString().Replace("{*", "").Replace("}", "");
                            var evoStateNum = Convert.ToInt32(evoStateString);

                            var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict, evoStateNum > 0 ? evoStateNum : null);

                            var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                            if (isDynamic == true)
                            {
                                var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                var evolveStateDynamic = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveStateDynamic).FirstOrDefault();
                                if (evolveFeature != null)
                                {
                                    evolveFeature.IsCurrentState = true;
                                }
                            }

                            scFeature.FeatureName = FeatureName.Evolving;
                            scFeature.FeatureFeatures = evolveFeatureList;
                            featuresList.Add(scFeature);
                            break;
                        default:
                            break;
                    }
                }

                smartContractMain.Features = featuresList;

            }
            return smartContractMain;
        }

        private static SmartContractMain GetSmartContractMain(string name, string desc, string minterAddress, string minterName, string smartContractUID, string features, int scVersion)
        {
            SmartContractMain scMain = new SmartContractMain();

            scMain.SmartContractUID = smartContractUID;
            scMain.Name = name;
            scMain.Description = desc;
            scMain.IsMinter = false;
            scMain.IsPublic = false;
            //scMain.Features = features;
            scMain.IsPublished = true;
            scMain.MinterName = minterName;
            scMain.MinterAddress = minterAddress;
            scMain.SCVersion = scVersion;

            return scMain;
        }


    }
}
