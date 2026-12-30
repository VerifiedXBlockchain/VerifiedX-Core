using LiteDB;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Moving an S3C vault's key to S3C validators of its owner's choosing (Globals.S3CVaultMoveHeight). An S3C vault's key is
    /// held only by its pool's validators, and the chain replaced no S3C key, so a pool that retired left its vault with no
    /// way out once its bonds released. Now:
    /// <list type="number">
    /// <item>The owner signs a move request (<see cref="TransactionType.VBTC_V2_S3C_VAULT_MOVE"/>) naming the S3C validators that
    /// are to hold the new key (its new pool). It is refused while any
    /// withdrawal or sweep of the vault is pinned (its Bitcoin transaction is fixed under the current key). Applied, it makes
    /// the key due (so the new key's UID is fixed and reserved, <see cref="NextKeyHex"/>) and keeps it due until replaced.</item>
    /// <item>The owner leads the key ceremony among exactly those validators (the participants accept a re-key of an S3C vault
    /// only from its owner, signed in full) and submits the re-key, judged as any re-key (<see cref="Refusal"/>), with its
    /// proof naming the owner and its participants exactly the set the request named. A proof naming the owner is only text
    /// its participants sign, so the set the owner signed for is what binds the key to the owner: S3C validators the owner
    /// did not name cannot make a key for its vault, even while its key is due.</item>
    /// <item>Applied, the old key is retired and its coins swept to the new one (BtcWithdrawals.PlanSweeps), signed by the old
    /// key's holders.</item>
    /// </list>
    /// If the old pool no longer has enough of its holders to sign, no sweep can be signed: the chain cannot move coins the
    /// old key's holders do not sign for, and the move recovers nothing then. It is for a pool that is still there.
    /// </summary>
    public static partial class BtcVaultKeys
    {
        /// <summary>The function a move request's data names.</summary>
        public const string MoveFunction = "S3CVaultMove()";

        /// <summary>Whether S3C vaults are moved at <paramref name="vfxHeight"/>.</summary>
        public static bool MoveActive(long vfxHeight) => vfxHeight >= Globals.S3CVaultMoveHeight;

        /// <summary>
        /// Most sets kept as named before the one a move names now (the most recent ones): a key one of them made on another
        /// branch is still recorded and swept. A replacement is never refused, so a move is never stuck on a set that is gone.
        /// </summary>
        public const int MaxMoveSetsKept = 16;

        /// <summary>
        /// Whether <paramref name="participants"/> are exactly the set the owner named for the move of <paramref name="key"/>:
        /// the set named last, or with <paramref name="anyNamedBefore"/> also one it named before and replaced.
        /// </summary>
        public static bool MoveNamed(VaultDepositScriptRow key, IEnumerable<string>? participants, bool anyNamedBefore)
        {
            var set = FrostDkgAttestation.Canonical(participants);
            if (key.MoveTo != null && set.SequenceEqual(key.MoveTo, StringComparer.Ordinal)) return true;
            var joined = string.Join(",", set);
            return anyNamedBefore && key.MovedToBefore != null && key.MovedToBefore.Any(e => SetOf(e) == joined);
        }

        /// <summary>
        /// Whether <paramref name="owner"/> named <paramref name="participants"/> for the move of <paramref name="key"/>: the
        /// set named last by the owner that named it, or with <paramref name="anyNamedBefore"/> one it named before. A key made
        /// on another branch names in its proof the owner that led its ceremony, which is the owner that named its set, also
        /// after the vault has changed hands since.
        /// </summary>
        public static bool MoveNamedBy(VaultDepositScriptRow key, IEnumerable<string>? participants, string? owner, bool anyNamedBefore)
        {
            if (string.IsNullOrEmpty(owner)) return false;
            var set = FrostDkgAttestation.Canonical(participants);
            if (key.MoveTo != null && set.SequenceEqual(key.MoveTo, StringComparer.Ordinal) && string.Equals(key.MoveRequestedBy, owner, StringComparison.Ordinal))
                return true;
            return anyNamedBefore && key.MovedToBefore != null && key.MovedToBefore.Contains(SetEntry(owner, set), StringComparer.Ordinal);
        }

        /// <summary>An entry of <see cref="VaultDepositScriptRow.MovedToBefore"/>: the owner that named the set, '|', the set.</summary>
        private static string SetEntry(string? owner, IEnumerable<string> set) => $"{owner}|{string.Join(",", set)}";

        /// <summary>The set of an entry of <see cref="VaultDepositScriptRow.MovedToBefore"/>.</summary>
        private static string SetOf(string entry) => entry[(entry.IndexOf('|') + 1)..];

        /// <summary>
        /// Whether a re-key held to be sent again (SignedRequestCarry) is waiting for its move: its vault's move is still open,
        /// and its key was made by a set named for that move before the set named last. The chain takes such a key only once
        /// the key it replaces is retired (a key from another branch, BtcVaultKeys.SiblingTarget), which may be later than a held
        /// re-key is otherwise reported to the operator: there is nothing for one to do while the move is open.
        /// </summary>
        public static bool HeldForItsMove(BtcRekey rekey, LiteDatabase? db = null)
        {
            var key = BtcAttestStore.ScriptRowForVault(rekey.ContractUID, db);
            if (key == null || !(key.MoveRequestedAtVfxHeight > 0) || key.RetiredAtVfxHeight > 0) return false;
            var proof = FrostDkgAttestation.ParseProof(rekey.DKGProof);
            return proof != null && MoveNamed(key, proof.Participants, anyNamedBefore: true) && !MoveNamed(key, proof.Participants, anyNamedBefore: false);
        }

        /// <summary>
        /// The generation of the key that a move mined at <paramref name="height"/> was to replace, as the state still has it, for a
        /// move a rewind is about to remove (SignedRequestCarry); -1 when the state cannot say: the vault's key in that block, the last
        /// one recorded by then.
        /// </summary>
        internal static int GenerationMoved(Transaction move, long height)
        {
            try { return BtcAttestStore.ScriptRowsForVault(MoveVaultOf(move)).Where(k => k.SiblingOfScriptHex == null && k.CreatedAtVfxHeight <= height).Select(k => k.Generation).DefaultIfEmpty(-1).Max(); }
            catch { return -1; }
        }

        /// <summary>
        /// Whether the chain has a held move: its owner named its set for the vault's key of <paramref name="generation"/> (any key's
        /// when that is not known), as the last one or before one it has named since.
        /// </summary>
        /// <param name="keptUpTo">The height the rewind that removed the move went back to.</param>
        internal static bool MoveStands(Transaction move, int generation, long keptUpTo) =>
            MoveRequestOf(move) is { } asked && BtcAttestStore.ScriptRowsForVault(asked.Vault).Any(k =>
                (generation < 0 || k.Generation == generation) && MoveNamedBy(k, asked.To, move.FromAddress, anyNamedBefore: !NamedBefore(k, move, keptUpTo)));

        /// <summary>
        /// Whether the set the chain has for the move of <paramref name="key"/> was named before the held <paramref name="move"/>: it
        /// was there before the rewind, or its request, put back since, was signed earlier.
        /// </summary>
        private static bool NamedBefore(VaultDepositScriptRow key, Transaction move, long keptUpTo) =>
            key.MoveRequestedAtVfxHeight is { } at && at > 0 && (at <= keptUpTo
                || VerifiedXCore.Data.BlockchainData.GetBlockByHeight(at)?.Transactions?.LastOrDefault(t => MoveVaultOf(t) == key.SmartContractUID) is { } named && NamedLater(move, named));

        /// <summary>Whether <paramref name="move"/> was signed after <paramref name="other"/>, or in the same second at a later nonce, for the same vault by the same owner.</summary>
        internal static bool NamedLater(Transaction move, Transaction other) => move.TransactionType == other.TransactionType && move.FromAddress == other.FromAddress
            && (move.Timestamp, move.Nonce).CompareTo((other.Timestamp, other.Nonce)) > 0 && MoveVaultOf(move) is { } vault && vault == MoveVaultOf(other);

        /// <summary>Whether <paramref name="tx"/> is a re-key of the vault of <paramref name="move"/> to a key made by the set the move names.</summary>
        internal static bool IsRekeyFor(Transaction tx, Transaction move) => tx.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY && MoveRequestOf(move) is { } asked
            && BtcRekey.TryParse(tx.Data, out var rekey, out _) && rekey?.ContractUID == asked.Vault
            && FrostDkgAttestation.ParseProof(rekey.DKGProof) is { } proof && FrostDkgAttestation.Canonical(proof.Participants).SequenceEqual(asked.To, StringComparer.Ordinal);

        /// <summary>Whether a re-key's key was made by a set named for the move of the vault's key as the chain has it.</summary>
        internal static bool MovedBy(BtcRekey rekey) =>
            BtcAttestStore.ScriptRowForVault(rekey.ContractUID) is { MoveRequestedAtVfxHeight: > 0 } key
            && FrostDkgAttestation.ParseProof(rekey.DKGProof) is { } proof && MoveNamed(key, proof.Participants, anyNamedBefore: true);

        /// <summary>
        /// Why a held move is not sent now, or null; and whether it can come no more unless its owner asks again: the key it was for has
        /// been replaced on this chain, or the owner has named another set for it since, which the held one would take the place of.
        /// </summary>
        /// <param name="keptUpTo">The height the rewind that removed the move went back to.</param>
        internal static (string? Why, bool ForGood) HeldMoveWaits(Transaction move, int generation, long keptUpTo)
        {
            if (BtcAttestStore.ScriptRowForVault(MoveVaultOf(move)) is not { } key) return ("its vault is not on this chain yet", false);
            if (generation >= 0 && key.Generation < generation) return ("the key it was asked for is not on this chain yet", false);
            if (generation >= 0 && key.Generation > generation) return ("the key it was asked for has been replaced on this chain", true);
            // A sale of the vault closes the move, and leaves the height it was named at (CloseMoveOnChangeOfHands).
            var namedBy = key.MoveTo != null ? key.MoveRequestedBy : key.MovedToBefore?.LastOrDefault()?.Split('|')[0];
            return key.MoveRequestedAtVfxHeight > 0 && string.Equals(namedBy, move.FromAddress, StringComparison.Ordinal) && !NamedBefore(key, move, keptUpTo)
                ? ("the vault's owner has named other validators for the move since", true) : (null, false);
        }

        /// <summary>The vault a move request names, or null when its data is not one.</summary>
        public static string? MoveVaultOf(Transaction tx) => MoveRequestOf(tx)?.Vault;

        /// <summary>
        /// The vault and the new holders a move request names, or null when its data is not one: exactly its function, the
        /// vault and the holders, the holders as written in the one canonical order (so the request has one spelling).
        /// </summary>
        public static (string Vault, List<string> To)? MoveRequestOf(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.VBTC_V2_S3C_VAULT_MOVE || string.IsNullOrWhiteSpace(tx.Data)) return null;
            try
            {
                var data = VerifiedXCore.Utilities.BoundedJson.Parse(tx.Data, MoveShape) as JObject;
                if (data == null || data.Count != 3 || data["Function"]?.Type != JTokenType.String || data["Function"]!.Value<string>() != MoveFunction) return null;
                if (data["ContractUID"]?.Type != JTokenType.String || data["ContractUID"]!.Value<string>() is not { Length: > 0 and <= 128 } uid) return null;
                if (data["To"] is not JArray to || to.Any(t => t.Type != JTokenType.String)) return null;
                var holders = to.Select(t => t.Value<string>()!).ToList();
                return holders.SequenceEqual(FrostDkgAttestation.Canonical(holders)) ? (uid, holders) : null;
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.IsOutOfMemory(ex); // noted, also when it came after the text was read: the move would be passed over here alone
                return null;
            }
        }

        /// <summary>The shape a move request's data is held to: one entry per holder of the largest ceremony.</summary>
        private static readonly VerifiedXCore.Utilities.JsonShape MoveShape = new(MaxDepth: 4,
            MaxItems: FrostDkgAttestation.MaxParticipants + 8, MaxContainers: 4, MaxStringBytes: 256, ObjectRoot: true);

        /// <summary>A move request's data for <paramref name="vaultUid"/>, to <paramref name="to"/>.</summary>
        public static string MoveData(string vaultUid, IEnumerable<string> to) =>
            new JObject { ["Function"] = MoveFunction, ["ContractUID"] = vaultUid, ["To"] = new JArray(FrostDkgAttestation.Canonical(to)) }.ToString(Newtonsoft.Json.Formatting.None);

        /// <summary>Why a move request is refused against the state it lands on, or null.</summary>
        public static string? MoveRequestRefusal(Transaction tx, long vfxHeight, LiteDatabase? db = null)
        {
            if (!MoveActive(vfxHeight)) return "An S3C vault is moved by its owner only from the S3C vault move height.";
            if (MoveRequestOf(tx) is not { } request)
                return $"A move request's data is {{\"Function\":\"{MoveFunction}\",\"ContractUID\":\"<vault>\",\"To\":[<S3C validators, sorted>]}}.";
            var (uid, to) = request;
            var vault = VBTCChainView.GetVault(uid);
            if (vault == null) return $"vault {uid} is not in state";
            if (!vault.Feature.IsS3C) return "Only an S3C vault is moved by its owner; a public vault's key is replaced by the validators.";
            if (!string.Equals(tx.FromAddress, vault.OwnerAddress, StringComparison.Ordinal)) return "Only the vault's owner moves its key.";
            // A reserve's key does not move a vault's key: every way the value of a vault a reserve holds can leave waits out
            // the reserve's delay and can be called back or recovered, and a move hands the vault's Bitcoin to a new key at once.
            if ((tx.FromAddress ?? "").StartsWith("xRBX", StringComparison.Ordinal))
                return "A reserve account does not move a vault's key: transfer the vault to a normal address first (the transfer waits out the reserve's delay).";
            if (ChangingHandsRefusal(uid) is { } changingHands) return changingHands;
            if (!string.Equals(tx.ToAddress, tx.FromAddress, StringComparison.Ordinal) || tx.Amount != 0M) return "A move request sends nothing: to its owner, for 0.";
            var key = BtcAttestStore.ScriptRowForVault(uid, db);
            if (key == null || !string.Equals(key.SmartContractUID, uid, StringComparison.Ordinal)) return $"no vault {uid} is watched (a move names the vault's UID exactly)";
            // Pinned before this block: what the block's validation saw. A withdrawal pinned earlier in the same block (a report
            // bringing the coins it waited for) is pinned as it would be a block after the move, so the move admitted against the
            // state before the block still opens at its apply.
            if (PinnedBefore(uid, vfxHeight, db))
                return "A vault with a pinned withdrawal is not moved: its Bitcoin transaction is fixed under the current key. Move it once that settles.";
            // The new pool: enough S3C validators, each one that could take part in a key ceremony now.
            if (to.Count < FrostDkgAttestation.MinParticipants || to.Count > FrostDkgAttestation.MaxParticipants)
                return $"A move names {FrostDkgAttestation.MinParticipants} to {FrostDkgAttestation.MaxParticipants} S3C validators to hold the new key.";
            var eligible = FrostDkgAttestation.EligibleSet(true, vfxHeight,
                () => VerifiedXCore.Services.ValidatorBond.CeremonyEligibleBefore(VBTCValidatorRegistry.GetActiveValidatorsAt(vfxHeight - 1), vfxHeight, db));
            if (to.FirstOrDefault(a => !eligible.Contains(a)) is { } notS3C) return $"{notS3C} is not an S3C validator that can hold a key.";
            return null;
        }

        /// <summary>
        /// Why vault <paramref name="vaultUid"/>'s key is not moved now, or null: the vault is changing hands. A new owner is named
        /// (a sale under way, a reserve's delayed transfer, a recovery's handover) and the vault is locked until that completes or
        /// is called back. Its key is not moved under the new owner it is being handed to: once the change completes, that owner
        /// opens its own move.
        /// </summary>
        internal static string? ChangingHandsRefusal(string vaultUid) =>
            SmartContractStateTrei.GetSmartContractHeader(vaultUid) is { } header && (header.NextOwner != null || header.IsLocked)
                ? "The vault is changing hands (on sale, in a delayed transfer or held for a recovery's handover): its key is not moved until that completes or is called back."
                : null;

        /// <summary>Whether a pinned withdrawal was pinned below <paramref name="vfxHeight"/> (one with no pin kept counts as pinned before).</summary>
        internal static bool PinnedBefore(string vault, long vfxHeight, LiteDatabase? db)
        {
            // As in FixedWithdrawal.OfVault, include long names and check the actual vault and state.
            // FirstAt includes replaced and dead pins. Ask for one matching id, without loading the list.
            bool Found(string key) => EarlierPin(vault, vfxHeight, key, db).FirstOrDefault() != null;
            return Found(vault + "|" + VaultWithdrawalState.Pinned) || Found(vault);
        }

        internal static ILiteQueryableResult<BsonDocument> EarlierPin(string vault, long vfxHeight, string key, LiteDatabase? db) =>
            (db ?? BtcAttestStore.Db).GetCollection(BtcAttestStore.Withdrawals).Query()
                .Where(DbQuery.EQ(BtcAttestStore.VaultStateIndexExpression, key))
                .Where(BsonExpression.Create("$.SmartContractUID = @0 AND $.State = 'Pinned' AND (COUNT($.Pins[*]) = 0 OR ($.Pins[*].PinnedAtVfxHeight ANY < @1))", vault, vfxHeight))
                .Select("{ Ref: $._id }").Limit(1);

        /// <summary>
        /// Applies a move request (judged again against the state it lands on): the vault's key is due from this block, with
        /// this block's time, and stays due until replaced.
        /// </summary>
        public static void ApplyMoveRequest(Transaction tx, long vfxHeight, long blockTimestamp, LiteDatabase? db = null)
        {
            if (MoveRequestRefusal(tx, vfxHeight, db) != null) return;
            // A move still open is given its new set (a validator it named may have gone): the key stays due from when it
            // first fell due, so the next key's UID stays the one fixed for it, and only the set named last is taken.
            var (uid, to) = MoveRequestOf(tx)!.Value;
            var key = BtcAttestStore.ScriptRowForVault(uid, db)!;
            var alreadyOpen = key.MoveRequestedAtVfxHeight > 0;
            // A set named before and replaced stays authorised for a key it made on another branch (MoveNamed).
            if (key.MoveTo != null && !(to.SequenceEqual(key.MoveTo, StringComparer.Ordinal) && string.Equals(key.MoveRequestedBy, tx.FromAddress, StringComparison.Ordinal)))
            {
                var before = SetEntry(key.MoveRequestedBy, key.MoveTo);
                key.MovedToBefore ??= new List<string>();
                key.MovedToBefore.Remove(before);
                key.MovedToBefore.Add(before);                                   // the most recent last
                if (key.MovedToBefore.Count > MaxMoveSetsKept) key.MovedToBefore.RemoveRange(0, key.MovedToBefore.Count - MaxMoveSetsKept);
            }
            key.MoveRequestedAtVfxHeight = vfxHeight;
            key.MoveTo = to;
            key.MoveRequestedBy = tx.FromAddress;
            // The S3C validators eligible as each set was named, together: what a key made on another branch by any of them is
            // judged against (BtcVaultKeys.Refusal, from ReplacedKeyCoinsHeight), so one that has since left does not make the
            // Bitcoin paid to it unreachable. Replaces a public set saved when the key fell due by its holders' health.
            var eligibleNow = FrostDkgAttestation.EligibleSet(true, vfxHeight,
                () => VerifiedXCore.Services.ValidatorBond.CeremonyEligibleBefore(VBTCValidatorRegistry.GetActiveValidatorsAt(vfxHeight - 1), vfxHeight, db));
            key.EligibleWhenDue = FrostDkgAttestation.Canonical(alreadyOpen && key.EligibleWhenDue != null
                ? key.EligibleWhenDue.Concat(eligibleNow) : eligibleNow);
            if (key.RekeyDueSinceVfxHeight <= 0)
            {
                key.RekeyDueSinceVfxHeight = vfxHeight;
                key.RekeyDueSinceTimestamp = blockTimestamp;
            }
            BtcAttestStore.SaveScript(key, db);
        }

        /// <summary>
        /// From Globals.MoveClosedOnChangeOfHandsHeight, as the vault <paramref name="uid"/> changes hands (StateData's
        /// CarryOwnerPosition, which every change of a vault's owner goes through): the move an owner opened on its key is closed. The set it named joins the sets named before, so a key
        /// it made on another branch is still recorded (MoveNamedBy), and nobody finishes the move for the vault's current key.
        /// The key stays due; its owner opens its own move, as a new owner does. Left open, a move came back when its opener
        /// owned the vault again, and the set it named finished it ahead of any new move in the block after.
        /// </summary>
        public static void CloseMoveOnChangeOfHands(string uid, LiteDatabase? db = null)
        {
            var key = BtcAttestStore.ScriptRowForVault(uid, db);
            if (key?.MoveTo == null || string.IsNullOrEmpty(key.MoveRequestedBy)) return;
            var closed = SetEntry(key.MoveRequestedBy, key.MoveTo);
            key.MovedToBefore ??= new List<string>();
            key.MovedToBefore.Remove(closed);
            key.MovedToBefore.Add(closed);                                       // the most recent last
            if (key.MovedToBefore.Count > MaxMoveSetsKept) key.MovedToBefore.RemoveRange(0, key.MovedToBefore.Count - MaxMoveSetsKept);
            key.MoveTo = null;
            key.MoveRequestedBy = null;
            BtcAttestStore.SaveScript(key, db);
        }

        /// <summary>
        /// Why the leader of an S3C vault's re-key ceremony is refused by a participant, or null: from the move height only
        /// the vault's owner leads it, with a start signed in full. Null for a vault that is not S3C.
        /// </summary>
        public static string? MoveLeaderRefusal(string? vaultUid, string? leaderAddress, bool leaderSignedStart)
        {
            var vault = VBTCChainView.GetVault(vaultUid ?? "");
            if (vault?.Feature.IsS3C != true) return null;
            if (!MoveActive((Globals.LastBlock?.Height ?? 0) + 1)) return "an S3C vault's key is not replaced by the chain";
            if (!leaderSignedStart || !string.Equals(leaderAddress, vault.OwnerAddress, StringComparison.Ordinal))
                return "An S3C vault's key is moved in a ceremony its owner leads, with a start signed in full.";
            return null;
        }
    }
}
