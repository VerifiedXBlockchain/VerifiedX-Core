using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Attestation
{
    // Consensus state for Bitcoin facts (docs/PLAN-vBTC-Bitcoin-Attestation.md, section 4). Every row here is derived
    // from mined transactions only, so it is wiped and rebuilt by a state replay, copied by snapshots and restored with
    // them. Rows are never deleted (a status changes instead): the snapshot layer copies these tables by the
    // LastModifiedHeight stamp, and a stamp-based diff cannot see a deletion.

    /// <summary>One attested Bitcoin header. The id is the Bitcoin height.</summary>
    public sealed class AttestedHeaderRow
    {
        [BsonId(false)] public long Height { get; set; }
        public string Hash { get; set; } = "";
        /// <summary>The 80 bytes, hex.</summary>
        public string Hex { get; set; } = "";
        /// <summary>False once a deeper Bitcoin reorganisation replaced this height's block (plan section 7).</summary>
        public bool Active { get; set; } = true;
        /// <summary>The VFX height whose block attested it (the activation height for the checkpoint headers).</summary>
        public long AttestedAtVfxHeight { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// A vault's Bitcoin deposit script. The id is the scriptPubKey, hex. A row is written when a vault is created at or
    /// after the recording height; a vault with no row predates this layer (a legacy vault, plan 8.2): its coins are
    /// not known to consensus and it is frozen at enforcement.
    ///
    /// A vault can have more than one: each is one key (plan 8.8). The key its creation's ceremony made is generation
    /// 0; when too many of a key's holders have left, the vault is moved to a new key made by the validators of the
    /// day (a re-key), which is the next generation, and its coins are sent there. The vault's current key is its
    /// newest generation. Every coin records the script it is at, so each is signed by the holders of its own key.
    /// </summary>
    public sealed class VaultDepositScriptRow
    {
        [BsonId] public string ScriptHex { get; set; } = "";
        public string SmartContractUID { get; set; } = "";
        public string DepositAddress { get; set; } = "";
        public long CreatedAtVfxHeight { get; set; }
        /// <summary>
        /// The first Bitcoin height whose blocks count for this vault: a little before the events-through height at its
        /// creation (<see cref="BtcAttestRules.WatchBackBlocks"/>), so a deposit sent before the creation transaction was
        /// mined can still be reported.
        /// </summary>
        public long WatchFromBitcoinHeight { get; set; }
        /// <summary>0 for the key of the vault's creation, one more for each re-key.</summary>
        public int Generation { get; set; }
        /// <summary>The UID the validators file this key's shares under: the vault's own UID for generation 0.</summary>
        public string? KeyUID { get; set; }
        /// <summary>The validators holding shares of this key (its ceremony's participants), ordinal order.</summary>
        public List<string>? Holders { get; set; }
        /// <summary>Shares that sign together with this key.</summary>
        public int MinSigners { get; set; }
        /// <summary>The key's public key, hex, as its ceremony made it.</summary>
        public string? GroupKeyHex { get; set; }
        /// <summary>The block a newer key replaced this one at; 0 while it is the vault's key.</summary>
        public long RetiredAtVfxHeight { get; set; }
        /// <summary>
        /// Holders of this key that were active validators with their stake bonded and no exit, at the last look
        /// (every epoch, <see cref="BtcVaultKeys.CheckHealth"/>); -1 before the first.
        /// </summary>
        public int HealthyHolders { get; set; } = -1;
        public long HealthCheckedAtVfxHeight { get; set; }
        /// <summary>The block from which the key had too few healthy holders to be kept (a re-key may be made); 0 while it has enough.</summary>
        public long RekeyDueSinceVfxHeight { get; set; }
        /// <summary>
        /// The time of the block from which the key was due (<see cref="RekeyDueSinceVfxHeight"/>), kept from
        /// <see cref="Globals.RekeyDueTimeHeight"/>: a re-key's ceremony is held to it on every node, whether or not the node
        /// holds that block. 0 while the key is not due, and for a key that fell due before the height.
        /// </summary>
        public long RekeyDueSinceTimestamp { get; set; }
        /// <summary>
        /// The block at which the owner of this S3C vault asked for its key to be moved (VBTC_V2_S3C_VAULT_MOVE): the key stays
        /// due until replaced, however healthy its holders. Null unless asked (it is part of what a checkpoint commits).
        /// </summary>
        public long? MoveRequestedAtVfxHeight { get; set; }
        /// <summary>The S3C validators the owner's move request names to hold the new key (canonical order). Null unless asked.</summary>
        public List<string>? MoveTo { get; set; }
        /// <summary>
        /// The sets named for this move before the one named now, each as the owner that named it, '|', and its canonical
        /// addresses joined with ',' (BtcVaultKeys.MoveNamed): a key one of them made on another branch, naming that owner, is
        /// still recorded and swept, after the vault changes hands too. Null unless replaced.
        /// </summary>
        public List<string>? MovedToBefore { get; set; }
        /// <summary>
        /// The owner that named <see cref="MoveTo"/>: the key's replacement is taken only while that address still owns the
        /// vault (a move one owner opened is not finished for the next). Null unless asked.
        /// </summary>
        public string? MoveRequestedBy { get; set; }
        /// <summary>
        /// For a retired key, from <see cref="Globals.RetiredKeyHealthHeight"/>: the block from which fewer of its holders
        /// counted than sign with it, so coins under it cannot be moved; 0 while enough count. Coins under it, the ones it
        /// held and any paid to its address since, do not back the vault's vBTC meanwhile (<see cref="BtcVaultKeys.BackingSats"/>).
        /// </summary>
        public long StrandedSinceVfxHeight { get; set; }
        /// <summary>
        /// From <see cref="Globals.ReplacedKeyCoinsHeight"/>: who could take part in this key's re-key ceremony in the block it
        /// fell due (<see cref="VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.EligibleSet"/>), saved then. A re-key of it made
        /// on another branch is judged against it (<see cref="BtcVaultKeys.Refusal"/>): the chain keeps no history of who has
        /// asked to leave, so it could not be worked out again later. Null while the key is not due, and for a key that fell
        /// due before the height.
        /// </summary>
        public List<string>? EligibleWhenDue { get; set; }
        /// <summary>
        /// For a key made on another branch to replace one of the vault's replaced keys (a re-key mined only on a branch
        /// the network left, Globals.SiblingKeyHeight): the script of the key it was made to replace. Such a key is never the
        /// vault's current key: it is recorded retired, and what is paid to it is swept to the current key. Null otherwise.
        /// </summary>
        public string? SiblingOfScriptHex { get; set; }
        /// <summary>
        /// For a key a re-key made, from <see cref="Globals.RekeyPackageHashRecordedHeight"/>: the hash of the public key
        /// package its holders attested, as the re-key's proof names it. Null for the key of a vault's creation (its vault's
        /// proof names it) and for a key recorded before the height; a null is not written to the row.
        /// </summary>
        public string? PublicKeyPackageHash { get; set; }
        /// <summary>
        /// From <see cref="Globals.KeyClassRecordedHeight"/>: whether the key's vault is an S3C vault, as the apply that recorded the key
        /// read the vault. The keys' health count takes it from here (BtcVaultKeys.HealthCount). Null for a
        /// key recorded before the height, whose vault is read; a null is not written to the row.
        /// </summary>
        public bool? S3C { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    public enum VaultCoinStatus
    {
        Unspent = 0,
        /// <summary>Committed to a withdrawal or bridge exit by a mined pin; still in the vault.</summary>
        Pinned = 1,
        Spent = 2,
        /// <summary>
        /// Created by a Bitcoin block that a deep reorganisation removed. The coin does not exist: it counts for
        /// nothing and is never selected. Rows are not deleted; if the same transaction confirms again the coin comes
        /// back under the same outpoint.
        /// </summary>
        Orphaned = 3,
        /// <summary>
        /// Spent by a Bitcoin transaction too large to prove (#171), on the signers' word: it counts for nothing and is
        /// never selected or signed. SpentByTxid and SpentInHeight name that transaction. A proven spend settles it; a
        /// rewind below SpentInHeight unfreezes it. Its holders are kept: a pinned withdrawal is neither voided nor
        /// refunded, since the pinned transaction may still confirm if the claim was false.
        /// </summary>
        Frozen = 4,
    }

    /// <summary>One Bitcoin output held by a vault. The id is the outpoint, "txid:vout", lowercase.</summary>
    public sealed class VaultCoinRow
    {
        [BsonId] public string Outpoint { get; set; } = "";
        public string SmartContractUID { get; set; } = "";
        public long ValueSats { get; set; }
        public VaultCoinStatus Status { get; set; }
        /// <summary>Bitcoin height of the block that created it.</summary>
        public long CreatedInHeight { get; set; }
        /// <summary>A coinbase output cannot be spent, so cannot be pinned, for 100 blocks.</summary>
        public bool IsCoinbase { get; set; }
        public string? SpentByTxid { get; set; }
        public long SpentInHeight { get; set; }
        /// <summary>The withdrawal request or bridge-exit reference the coin is pinned to.</summary>
        public string? PinnedToRef { get; set; }
        /// <summary>
        /// Other withdrawals whose fixed transaction spends this coin too: each took it from a withdrawal that had
        /// stopped moving (plan 5.5). Bitcoin lets one of those transactions confirm; the others are then void. Null
        /// when the coin is held for one withdrawal only, which is nearly always.
        /// </summary>
        public List<string>? AlsoPinnedTo { get; set; }
        /// <summary>
        /// The vault's UID while the coin is Unspent, otherwise null. Indexed, so a vault's free coins are found
        /// without reading every coin it ever held. Set by <see cref="BtcAttestStore.SaveCoin"/> from the status.
        /// </summary>
        public string? FreeOf { get; set; }
        /// <summary>The deposit script the coin pays (which of the vault's keys signs for it). Null: the vault's first script.</summary>
        public string? ScriptHex { get; set; }
        /// <summary>
        /// From <see cref="Globals.DepositMaturityHeight"/>: the VFX block that credited the coin; 0 for a coin credited before.
        /// Such a coin counts toward what its vault's owner can spend only once it is buried as deep as its value asks
        /// (<see cref="BtcDepositMaturity"/>).
        /// </summary>
        public long CreditedAtVfxHeight { get; set; }
        /// <summary>
        /// Paid by a transaction that also spent a coin of the same vault: a withdrawal's change, a sweep's output. Only the
        /// vault's signers could make it, so nobody outside can double spend it, and it counts at the usual depth.
        /// </summary>
        public bool VaultMade { get; set; }
        /// <summary>
        /// From <see cref="Globals.CoinBacksHeight"/>: credited as a coin its vault cannot count on (<see cref="BtcVaultKeys.Backs"/>):
        /// a payment to a key already replaced, which only that key's holders can move until a sweep brings it to the
        /// current key, or one worth no more than its input at the sweep rate that the vault did not make. It is still held
        /// and still swept; it backs no vBTC meanwhile. Fixed when the coin is credited.
        /// </summary>
        public bool BacksNothing { get; set; }
        /// <summary>
        /// From <see cref="Globals.DepthAtCreditHeight"/>: the Bitcoin depth the coin needs before its owner can spend it or a
        /// withdrawal can take it, fixed when it is credited (<see cref="BtcDepositMaturity.DepthAtCredit"/>), so credits added
        /// to its block later (a new vault's backfill) cannot make it young again. 0 for a coin credited before the height,
        /// whose depth is worked out when read.
        /// </summary>
        public int RequiredDepthAtCredit { get; set; }
        /// <summary>
        /// From Globals.ReportV3RemainderRulesHeight: the coin took the usual depth from its Bitcoin block's shallow budget
        /// (<see cref="BtcDepositMaturity.UsualTierSats"/> a block, smallest coins first), whatever else the block credited. A
        /// later part of the block's report never raises it. Null otherwise, so a row of a coin credited before the height
        /// reads, and commits, as it did.
        /// </summary>
        public bool? ShallowBudget { get; set; }
        /// <summary>
        /// From Globals.WithdrawalWorkInTurnsHeight, on a spent coin whose withdrawals are still to be closed: its place among such coins
        /// (BtcWithdrawals.CloseTurns), one of its own, the lower ones first. Null on every other coin, so its row reads, and commits, as it did.
        /// </summary>
        public long? HoldersToClose { get; set; }
        public long LastModifiedHeight { get; set; }

        /// <summary>A row of its own with every field of this one: what is kept of the coins compares the row before a write with the one after.</summary>
        internal VaultCoinRow Copy()
        {
            var copy = (VaultCoinRow)MemberwiseClone();
            copy.AlsoPinnedTo = AlsoPinnedTo?.ToList(); // its own list: a holder added to the one is not one of the other
            return copy;
        }
    }

    /// <summary>A vault's attested Bitcoin, kept so a balance is one lookup. The id is the contract UID.</summary>
    public sealed class VaultDepositTotalRow
    {
        [BsonId] public string SmartContractUID { get; set; } = "";
        public long UnspentSats { get; set; }
        public long PinnedSats { get; set; }
        /// <summary>
        /// Bitcoin this vault has paid out for bridge exits, in all. Added back to the owner's figure: the vBTC behind
        /// it was debited when it was locked for the bridge, so the Bitcoin leaving must not count against the owner again.
        /// </summary>
        public long SettledExitSats { get; set; }
        /// <summary>
        /// Bitcoin fees this vault has paid to send a withdrawal's coins back to itself at its requester's wish (a
        /// release), in all. Each was taken out of that requester's refund, so it is added back to the owner's figure:
        /// the Bitcoin left the vault once and must be counted against one party only.
        /// </summary>
        public long ReleaseFeeSats { get; set; }
        /// <summary>
        /// Bitcoin fees this vault has paid to move its coins to a new key (sweeps, plan 8.8), in all. Not added back:
        /// nobody else was charged for them, so they fall on the owner's figure.
        /// </summary>
        public long SweepFeeSats { get; set; }
        /// <summary>The last replaced key visited in an unfinished sweep round, including the order of siblings.</summary>
        public SweepPosition? SweepPlace { get; set; }
        /// <summary>
        /// What this vault has paid back to the requesters of settled withdrawals of the share they were not paid
        /// (<see cref="VaultWithdrawalRow.ShareReturnSats"/>), in all. Taken off the owner's figure: a completed
        /// withdrawal is added back to it in full, and this part of it went back to the requester.
        /// </summary>
        public long ShareReturnSats { get; set; }
        /// <summary>
        /// What this vault's settled payments recorded as owed and have not been paid back
        /// (<see cref="VaultWithdrawalRow.ShareReturnSats"/> of rows not yet paid back), in all. Taken off what the owner
        /// can spend: it is the vault's to pay back before any of it is the owner's.
        /// </summary>
        public long ShareOwedSats { get; set; }
        /// <summary>
        /// Of <see cref="HeldSats"/>, the coins credited as backing nothing (<see cref="VaultCoinRow.BacksNothing"/>, from
        /// <see cref="Globals.CoinBacksHeight"/>). Kept with the other totals, so the backing is one lookup however many such
        /// coins anyone sends.
        /// </summary>
        public long UnbackedSats { get; set; }
        public long LastModifiedHeight { get; set; }

        /// <summary>What the vault holds on Bitcoin: unspent coins and coins pinned to a withdrawal not yet confirmed.</summary>
        public long HeldSats => UnspentSats + PinnedSats;
    }

    /// <summary>The single row describing where the attested view of Bitcoin stands.</summary>
    public sealed class AttestationMetaRow
    {
        public const int TheId = 1;
        [BsonId(false)] public int Id { get; set; } = TheId;
        public long CheckpointHeight { get; set; }
        public long TipHeight { get; set; }
        public string TipHash { get; set; } = "";
        /// <summary>Every Bitcoin block up to this height has had its vault events reported.</summary>
        public long EventsThroughHeight { get; set; }
        /// <summary>A multi-part forward report in progress: its Bitcoin block (0 when none).</summary>
        public long PendingPartBlockHeight { get; set; }
        /// <summary>The next part expected (0 when none).</summary>
        public int PendingNextPart { get; set; }
        /// <summary>The block position of the last event applied from the parts so far (parts continue in block order).</summary>
        public long PendingLastPosition { get; set; }
        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: where the passes over the waiting rows (a 30th block's retry) and over the held rows
        /// have got to, as the last key tried in index order. Null means idle. The retry pass starts at "0" before
        /// the first exit when a report leaves more exits to check. Rolled back with the state.
        /// </summary>
        public string? RetryPassAfter { get; set; }
        public string? HeldPassAfter { get; set; }
        /// <summary>
        /// From Globals.WithdrawalWorkInTurnsHeight: how far the running round of paying shares back has got (BtcWithdrawals.ShareTurns), as the
        /// last place done (<see cref="VaultWithdrawalRow.ShareTurnKey"/>), "0" before the first. Null when none is running, so the row reads,
        /// and commits, as it did.
        /// </summary>
        public string? ShareRoundAfter { get; set; }
        /// <summary>
        /// From Globals.CoinWaitsCountedHeight: the tag (BtcAttestStore.OrderTagOf) of the last vault that spent many coins to have had its turn
        /// among the held rows (BtcWithdrawals.TurnsForCoinReads); the next block goes on after it. Null until one has had one, so the row reads, and commits, as it did.
        /// </summary>
        public string? CoinTurnsAfter { get; set; }
        /// <summary>The same for the round of the vaults with exits held so, which have one of their own (BtcWithdrawals.TurnsForCoinReads).</summary>
        public string? ExitCoinTurnsAfter { get; set; }
        /// <summary>
        /// Where the vaults with few kept payments have got to that go on in the requests' round when one with many took a block's turns
        /// (BtcWithdrawals.TurnsForCoinReads): the tag of the last one looked at. Null until that has happened.
        /// </summary>
        public string? CoinTurnsAheadAfter { get; set; }
        /// <summary>From ExitFeeWorkHeight, the last fee raise tried in an unfinished pass. Null between passes.</summary>
        public FeeRaisePass? FeeRaises { get; set; }

        /// <summary>The unfinished pass over personal requests past their window, from Globals.WithdrawalMatchBudgetHeight.</summary>
        public WindowPass? Window { get; set; }
        /// <summary>
        /// From Globals.KeyClassRecordedHeight: where the count of the vault keys' holders has got to (BtcVaultKeys.CountHealthSlice).
        /// Null until the first block that counts any; rolled back with the state.
        /// </summary>
        public HealthPass? Health { get; set; }
        /// <summary>From Globals.SweepsInTurnHeight, the unfinished round, if any.</summary>
        public SweepPass? Sweeps { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// A count of every vault key's holders, from Globals.KeyClassRecordedHeight: begun in a block that counts the keys
    /// (BtcVaultKeys.IsHealthCheckBlock) when none is under way, and gone through in key script order, at most
    /// BtcVaultKeys.HealthRowsPerBlock keys a block, each written in the block that counts it.
    /// </summary>
    public sealed class HealthPass
    {
        /// <summary>The block the count under way began in; 0 when none is.</summary>
        public long Since { get; set; }
        /// <summary>The script of the last key counted in it; null before its first.</summary>
        public string? After { get; set; }
        /// <summary>The last block whose start counted keys.</summary>
        public long At { get; set; }
        /// <summary>The key off the pair this count makes due (BtcVaultKeys.SeatRooms.StaggerPick), as the count before it found it.</summary>
        public string? Pick { get; set; }
        /// <summary>What this count has found so far for the next one's pick: a key off the pair still due within its budget ...</summary>
        public bool PickHeld { get; set; }
        /// <summary>... and otherwise the key off the pair not yet due with the least room (then by script), and that room.</summary>
        public string? PickBest { get; set; }
        public int PickBestRoom { get; set; }
    }

    /// <summary>A vault can disappear from the key totals before its next turn. Only its own round can resume here.</summary>
    public sealed class SweepPosition
    {
        public long StartedAt { get; set; }
        public string AfterKey { get; set; } = "";
    }

    /// <summary>A thirtieth block's fee raises, by the height due and then the tag of the withdrawal.</summary>
    public sealed class FeeRaisePass
    {
        public long StartedAt { get; set; }
        public long DueAt { get; set; }
        public string AfterTag { get; set; } = "";
    }

    /// <summary>A first lap over all vaults, then laps over only those with keys left to visit.</summary>
    public sealed class SweepPass
    {
        public long StartedAt { get; set; }
        public string? AfterVault { get; set; }
        public bool Continuing { get; set; }
        public bool More { get; set; }
    }

    /// <summary>The original exclusive end of a pass and the last request examined, in request order.</summary>
    public sealed class WindowPass
    {
        public long Before { get; set; }
        public long Height { get; set; }
        public string After { get; set; } = "";
    }

    /// <summary>The validators whose signatures count in one epoch (plan 3.5). The id is the epoch number.</summary>
    public sealed class AttestationSignerSetRow
    {
        [BsonId(false)] public long Epoch { get; set; } // never auto-numbered: epoch 0 is a real id
        /// <summary>The VFX height at whose first moment the set was taken.</summary>
        public long AtVfxHeight { get; set; }
        /// <summary>Validator addresses, ordinal order.</summary>
        public List<string> Addresses { get; set; } = new();
        /// <summary>From <see cref="Globals.SignerEndorsementHeight"/>: eligible validators left out of this epoch's set for not taking part (<see cref="BtcSignerAttendance"/>).</summary>
        public List<string>? Benched { get; set; }
        /// <summary>The hashes of the reports and rewinds mined under this epoch's signatures.</summary>
        public List<string>? MinedReports { get; set; }
        /// <summary>The validators whose signatures those mined reports carried.</summary>
        public List<string>? SignedMined { get; set; }
        /// <summary>The reports its members (and benched validators) endorsed in their heartbeats, the newest few each.</summary>
        public Dictionary<string, List<ReportEndorsementEntry>>? Endorsements { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>One endorsement a heartbeat carried: a report hash and the endorser's signature over it, a report signature.</summary>
    public sealed class ReportEndorsementEntry
    {
        public string ReportHash { get; set; } = "";
        public string Signature { get; set; } = "";
        public long AtVfxHeight { get; set; }
    }

    public enum VaultWithdrawalState
    {
        /// <summary>Requested; the vault's free coins cannot pay it yet. No transaction is fixed and nothing is signed.</summary>
        Waiting = 0,
        /// <summary>Its Bitcoin transaction is fixed and its coins are held for it.</summary>
        Pinned = 1,
        /// <summary>Bitcoin shows its transaction: completed.</summary>
        Settled = 2,
        /// <summary>A pinned coin was spent by another transaction; closed and refunded.</summary>
        Void = 3,
        /// <summary>Never pinned within the window; closed and refunded.</summary>
        Expired = 4,
        /// <summary>Cancelled by its requester before it was pinned; refunded.</summary>
        Cancelled = 5,
        /// <summary>
        /// Its requester had its coins sent back to the vault, and Bitcoin shows that transaction: none of its payments
        /// can confirm any more. Closed and refunded, less the Bitcoin fee of sending the coins back.
        /// </summary>
        Released = 6,
        /// <summary>
        /// From Globals.SignedPaymentSettlesHeight: its coins were spent by a payment the chain never fixed, so signed on a chain that was
        /// left: for this withdrawal, or for another one, and then its own, signed there too, may still confirm. Not refunded yet:
        /// its own payment settles it, by what it pays or by a payment booking, and without one it is closed (Void) and
        /// refunded once <see cref="VaultWithdrawalRow.HeldUntilVfxHeight"/> has passed. It holds no coins. From
        /// Globals.PaymentsOnOtherCoinsHeight also one that waited for a coin of a transaction Bitcoin dropped, once another
        /// transaction has spent a coin that one needs: should Bitcoin drop that too, its own can confirm again.
        /// </summary>
        Held = 7,
    }

    /// <summary>One Bitcoin transaction fixed for a withdrawal.</summary>
    public sealed class VaultPin
    {
        public string Txid { get; set; } = "";
        /// <summary>
        /// From Globals.VaultAccountingV3Height or Globals.SignedPaymentSettlesHeight, whichever is first: true when the pin is a Bitcoin transaction the chain did not fix for the row,
        /// that paid it (BtcWithdrawals.SettleByPayment); its rate is the requested one. Null otherwise and before them.
        /// </summary>
        public bool? ByUnfixedPayment { get; set; }
        /// <summary>The unsigned transaction without witness data: what the vault's signers sign.</summary>
        public string TxHex { get; set; } = "";
        public List<string> Inputs { get; set; } = new();
        public long DestinationSats { get; set; }
        public long ChangeSats { get; set; }
        public long FeeSats { get; set; }
        /// <summary>The fee rate this transaction was built at, sat/vB: the request's, or a later fee bump's.</summary>
        public long FeeRate { get; set; }
        public long PinnedAtVfxHeight { get; set; }
        /// <summary>One of its coins was spent by another transaction: it can never confirm.</summary>
        public bool Dead { get; set; }
        /// <summary>
        /// A later transaction of the same withdrawal pays a higher fee. This one spends the same coins and is still
        /// valid: if Bitcoin confirms it instead, it settles the withdrawal all the same.
        /// </summary>
        public bool Superseded { get; set; }
        /// <summary>
        /// Pays nobody: it sends the withdrawal's coins back to the vault's own deposit script. Fixed at the requester's
        /// wish to end a withdrawal that is not confirming. When Bitcoin shows it the withdrawal is closed and refunded.
        /// </summary>
        public bool IsRelease { get; set; }
    }

    /// <summary>
    /// A withdrawal from a watched vault as consensus follows it (plan section 5). The id is the request's transaction
    /// hash and the contract ("hash|scUID"): a multi-vault request has one row per vault.
    /// </summary>
    public sealed class VaultWithdrawalRow
    {
        [BsonId] public string Ref { get; set; } = "";
        public string SmartContractUID { get; set; } = "";
        public string RequestHash { get; set; } = "";
        public string Requester { get; set; } = "";
        public long AmountSats { get; set; }
        public string DestinationScriptHex { get; set; } = "";
        public long FeeRate { get; set; }
        public long RequestVfxHeight { get; set; }
        public VaultWithdrawalState State { get; set; }
        /// <summary>
        /// One vault's part of a bridge exit rather than a withdrawal request. The id is then "exit:exitTx@height|scUID";
        /// <see cref="RequestHash"/> is the exit transaction and <see cref="RequestVfxHeight"/> its block, which the
        /// parts of one exit share.
        /// </summary>
        public bool IsBridgeExit { get; set; }
        /// <summary>For a bridge exit: the Base burn it pays, as its exit record holds it.</summary>
        public string? ExitBurnHash { get; set; }
        /// <summary>
        /// A sweep: the vault's coins moving from a replaced key to its current one (plan 8.8). No requester, nothing
        /// debited or refunded; the id is "sweep:scUID|gN@height#n" and <see cref="DestinationScriptHex"/> is the
        /// current key's script.
        /// </summary>
        public bool IsSweep { get; set; }
        /// <summary>For a sweep: the script of the key it moves coins from.</summary>
        public string? SweepFromScriptHex { get; set; }
        /// <summary>
        /// Sats of this withdrawal (or exit part) that stay in the vault to make good what the vault holds less than its
        /// holders are owed (BtcWithdrawals.ShortfallShare): its share of that shortfall, fixed when it was pinned, and for
        /// an exit part fixed again after its share was given back, that given-back share as well
        /// (BtcWithdrawals.ShareLeftUnpaid). Its Bitcoin transaction pays <see cref="AmountSats"/> less this.
        /// </summary>
        public long ShortfallShareSats { get; set; }
        /// <summary>
        /// From Globals.VaultShortfallSharedFromStartHeight: the part of <see cref="ShortfallShareSats"/> the transaction
        /// that settled this row did not pay, recorded as owed to who asked for the payment. A claim behind every
        /// holder's: it is paid back only once the vault holds more than it owes (BtcWithdrawals.PayBackShares), to a
        /// withdrawal's requester as vBTC, to a bridge exit's burner as a refund on Base. 0 when nothing is owed.
        /// </summary>
        public long ShareReturnSats { get; set; }
        /// <summary>
        /// The Bitcoin height the chain must have reported through before <see cref="ShareReturnSats"/> may be paid back:
        /// the settling transaction's block and <see cref="BtcAttestRules.ShareReturnBlocks"/> more. Also the order they
        /// are paid back in, oldest first. 0 when nothing is waiting.
        /// </summary>
        public long ShareReturnDueBitcoinHeight { get; set; }
        /// <summary>The block <see cref="ShareReturnSats"/> was paid back in; 0 while it has not been.</summary>
        public long ShareReturnedAtVfxHeight { get; set; }
        /// <summary>
        /// For a bridge exit part whose share was paid back (from Globals.ExitShareGivenBackHeight): what was given back on
        /// each of its locks, the same amount refunded to its burner. The part owes that much less from then on
        /// (BtcWithdrawals.ShareGivenBackSats). Null for any other row.
        /// </summary>
        public List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>? ShareGivenBackOnLocks { get; set; }
        /// <summary>
        /// A bridge exit part's share of its holder's least payout (Globals.ExitMinPayoutHeight): ceil(minimum x part / exit),
        /// what its first transaction must pay at least and what a fee raise does not go below. 0: none.
        /// </summary>
        public long MinPayoutShareSats { get; set; }
        /// <summary>
        /// The block a voided bridge exit part that its vault could not pay was closed in and refunded to the burner
        /// (Globals.ExitPartRefundHeight); 0 for any other row. Its exit counts it as done and as having paid.
        /// </summary>
        public long ExitRefundedAtVfxHeight { get; set; }
        public List<VaultPin> Pins { get; set; } = new();
        /// <summary>
        /// From Globals.CoinsInValueOrderHeight, while the row is fixed on coins: what each coin its live transactions spend is worth
        /// (in the order of <see cref="LiveCoins"/>), the Bitcoin height each was made at, and the key they are held under. A
        /// withdrawal that may take coins of stopped ones chooses from these, and reads only the coins it chooses
        /// (BtcWithdrawals.TakeableCoinsFor); what a vault's sweeps move and will cost is worked out from them too
        /// (BtcWithdrawals.CoinsOfFixed). The key is null when they are under more than one. Written at a block's start (BtcWithdrawals.NoteCoins); null before that, on any
        /// other row and before the height, so such a row reads, and commits, as it did.
        /// </summary>
        public List<long>? CoinSats { get; set; }
        /// <inheritdoc cref="CoinSats"/>
        public List<long>? CoinHeights { get; set; }
        /// <inheritdoc cref="CoinSats"/>
        public string? CoinsKeyScriptHex { get; set; }
        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: the block a waiting row was held back by the block's budget in, since it last
        /// waited for anything else (BtcWithdrawals.PinBudgetWaitingReason). Held rows are tried by turns the longest held first
        /// (BtcWithdrawals.HeldInTurn). Null on every other row and before the height, so such a row reads, and commits, as it did.
        /// </summary>
        public long? HeldSinceVfxHeight { get; set; }
        /// <summary>
        /// From Globals.CoinWaitsCountedHeight, on a held row: true when it waits for its vault's turn to have the coins read that the vault
        /// spent lately (BtcWithdrawals.WaitsForCoinReads). Null on every other row and before the height, so such a row reads, and commits, as it did.
        /// </summary>
        public bool? WaitsForCoinReads { get; set; }
        /// <summary>
        /// Its place in the round of the vaults whose rows wait so: its vault's tag ('2' before it on an exit's part, whose round is another), then since
        /// when it is held as 19 digits, then '1' and its own tag (a whole key: BtcAttestStore.CoinTurnKeyOf). Null on every row that does not wait so.
        /// </summary>
        public string? CoinTurnKey { get; set; }
        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight: the block its requester's cancel was taken in, for a held row
        /// (BtcWithdrawals.ApplyCancel). From then on it is never fixed on coins: at its vault's turn among the held rows it is matched
        /// to the vault's kept payments first, settled when one pays it, and otherwise cancelled and refunded in full. Null on every
        /// other row and before the height, so such a row reads, and commits, as it did.
        /// </summary>
        public long? CancelRequestedAtVfxHeight { get; set; }
        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight, on a large vault's row (BtcWithdrawals.IsLargeVault): matched in its vault's turn to every
        /// kept payment and not paid. While the vault is no shorter than <see cref="MatchMark.ShortSats"/> with no less backing than
        /// <see cref="MatchMark.BackingSats"/>, the same awaited payments, key rows and given back, only payments written after the mark's height
        /// are matched to it (none older can pay it then); otherwise it waits for its vault's next turn. Null elsewhere and below the height.
        /// </summary>
        public MatchMark? MatchMark { get; set; }
        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight, on a large vault's row that needs a part of its vault's pass (BtcWithdrawals.RunLargeVaultTurn):
        /// its place in the turns, the height it waits from as 19 digits, then '1' and its tag (a whole key: BtcAttestStore.TurnKeyOf). Null on every other row and below the height.
        /// </summary>
        public string? TurnKey { get; set; }
        /// <summary>
        /// From Globals.WithdrawalWorkInTurnsHeight, on a settled row whose share is still owed back: its place in the turns the shares are paid
        /// back in (BtcWithdrawals.ShareTurns), its vault's tag, then the Bitcoin height it is due at as 19 digits, then '1' and its own tag
        /// (a whole key: BtcAttestStore.ShareTurnKeyOf). Null on every other row and below the height.
        /// </summary>
        public string? ShareTurnKey { get; set; }
        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight, on every row written from then on: its place among rows whose order keys are otherwise
        /// equal (<see cref="BtcAttestStore.OrderTagOf"/> of its ref). Null on a row last written below the height, so such a row reads,
        /// and commits, as it did.
        /// </summary>
        public string? OrderTag { get; set; }
        /// <summary>The coins its live transactions spend, each once, in the order they name them.</summary>
        public List<string> LiveCoins() => Pins.Where(p => !p.Dead).SelectMany(p => p.Inputs).Distinct(StringComparer.Ordinal).ToList();
        public string? SettledTxid { get; set; }
        public long ClosedAtVfxHeight { get; set; }
        /// <summary>
        /// A bridge exit's part reopened after its transactions were voided (another part of its exit is paid): the Bitcoin
        /// height the voiding spend was reported through. It is fixed again on other coins only once that spend is buried
        /// <see cref="BtcAttestRules.ExitReopenBurialBlocks"/> deeper; 0 otherwise.
        /// </summary>
        public long ReopenedAtBitcoinHeight { get; set; }

        /// <summary>
        /// Transactions of this withdrawal that Bitcoin showed after it was already paid or closed: each paid its destination
        /// again from the vault, for nothing owed. Reached only when a Bitcoin reorganisation drops the spend that voided one
        /// of its transactions after it was fixed again on other coins (#262).
        /// </summary>
        public List<string>? UnowedPaymentTxids { get; set; }
        /// <summary>Why it is not pinned, or why it was closed. For people; of its text only whether it says the block's budget held it back is read (BtcWithdrawals.PinBudgetWaitingReason).</summary>
        public string? WaitingReason { get; set; }
        /// <summary>
        /// From <see cref="Globals.VaultFeesBookedHeight"/>, for an exit part whose transaction paid an address of its own vault
        /// (a re-key gave the vault that address after the part was fixed): the Bitcoin fee that transaction cost. It is booked
        /// so the owner does not bear it, and taken off the locks the part gives back and off its burner's refund.
        /// </summary>
        public long OwnVaultFeeSats { get; set; }
        /// <summary>For a held withdrawal (<see cref="VaultWithdrawalState.Held"/>): the last block a booking may settle it in; it is refunded at the start of the next. Null for any other row.</summary>
        public long? HeldUntilVfxHeight { get; set; }
        /// <summary>For a held withdrawal: the Bitcoin transaction that took its coins, its own payment or another's. Null for any other row.</summary>
        public string? HeldForTxid { get; set; }
        /// <summary>
        /// For a held withdrawal, from Globals.WithdrawalWorkInTurnsHeight: true until the coins that payment left it are freed, at the turn of one
        /// the payment spent (<see cref="VaultCoinRow.HoldersToClose"/>). Null once they are, and for any other row.
        /// </summary>
        public bool? CoinsToFree { get; set; }
        public long LastModifiedHeight { get; set; }
    }

    /// <summary>
    /// A vault's coins that left in a transaction the chain had not fixed and that paid no withdrawal or exit part open at
    /// the time (payment attribution, from the VREE height). Kept as consensus state so that a request or exit part applied
    /// later for that destination and amount is settled by it instead of being fixed on other coins: the chain the node is
    /// on after a deep VFX rewind has not seen the request whose payment this is. The id is "txid|scUID". Never deleted;
    /// one is claimable for <see cref="BtcAttestRules.RememberedPaymentBlocks"/> blocks after it was seen.
    /// </summary>
    /// <summary>What a large vault's turn found for a row it matched and nothing paid (VaultWithdrawalRow.MatchMark), all from the state.</summary>
    public sealed class MatchMark
    {
        /// <summary>The block of the turn: payments written after it are matched to the row as any are.</summary>
        public long Height { get; set; }
        /// <summary>The most the vault may be short (sats), and the least backing it may hold, for the mark to stand.</summary>
        public long ShortSats { get; set; }
        public long BackingSats { get; set; }
        /// <summary>How many key rows the vault had, and what the row had been given back, at the turn.</summary>
        public int KeyRows { get; set; }
        /// <summary>The scripts matched so far, in creation order. A different set can have the same count.</summary>
        public string? KeyStamp { get; set; }
        /// <summary>The payment IDs already included in the short vault's backing when matched.</summary>
        public string? AwaitedStamp { get; set; }
        public long GivenBackSats { get; set; }
        /// <summary>Since when the row has waited: kept when the mark falls void, so the row keeps its place.</summary>
        public long Since { get; set; }
        /// <summary>It no longer stands (the vault got shorter, its keys or the row's given back changed, or too much was written since): the row waits for its vault's turn.</summary>
        public bool Void { get; set; }
        /// <summary>
        /// Of a row in its vault's pass, not yet matched to every kept payment: the block the pass started in. Until the pass is complete the
        /// mark stands nowhere (BtcWithdrawals.MarkStands), and the row is neither fixed, closed nor cancelled.
        /// </summary>
        public long Pass { get; set; }
        /// <summary>
        /// How far the row has been matched: to every kept payment of its vault up to this place in the change index (the payment's last
        /// write's height, then its id). A pass's parts move it on; a figure outside the mark's cover takes it back to the start.
        /// </summary>
        public long UptoHeight { get; set; }
        public string? UptoId { get; set; }
        /// <summary>When even one key's unordered payment list does not fit in a turn, check earlier
        /// payments in change order. Keep progress in this second cursor until it catches Upto.</summary>
        public long? RecheckHeight { get; set; }
        public string? RecheckId { get; set; }
        /// <summary>Whether <see cref="ShortSats"/> and <see cref="BackingSats"/> hold the cover of the parts so far (none before the first).</summary>
        public bool Covered { get; set; }
    }

    /// <summary>A Bitcoin payment, and the reference of the withdrawal or exit part its key holders say they signed it for.</summary>
    public sealed class PaymentSignedFor
    {
        public string Txid { get; set; } = "";
        public string Ref { get; set; } = "";
    }

    public sealed class VaultPaymentRow
    {
        [BsonId] public string Id { get; set; } = "";
        public string Txid { get; set; } = "";
        public string SmartContractUID { get; set; } = "";
        public string TxHex { get; set; } = "";
        /// <summary>The vault coins it spent, and what they held.</summary>
        public List<string> Inputs { get; set; } = new();
        public long InputSats { get; set; }
        public List<BtcTxOutput> Outputs { get; set; } = new();
        public long BitcoinHeight { get; set; }
        public long SeenAtVfxHeight { get; set; }
        public string? ReportHash { get; set; }
        public long ReportTimestamp { get; set; }
        /// <summary>The withdrawal or exit part it settled, once one claimed it.</summary>
        public string? ClaimedByRef { get; set; }
        /// <summary>Bitcoin dropped the block it confirmed in (a rewind): not claimable until it confirms again.</summary>
        public bool Dropped { get; set; }
        /// <summary>
        /// From Globals.SignedExitPaymentSettlesHeight, by the word of its key holders: which withdrawal or exit part, settled by another's payment, this one was signed for,
        /// and then which one that other payment was, and so on (BtcWithdrawals.NoteSignedFor). Null while none is written down.
        /// </summary>
        public List<PaymentSignedFor>? SignedFor { get; set; }
        /// <summary>
        /// From Globals.WithdrawalMatchBudgetHeight, on every payment written from then on: its place among the vault's payments written in
        /// one block (<see cref="BtcAttestStore.OrderTagOf"/> of its id). Null on one last written below the height.
        /// </summary>
        public string? OrderTag { get; set; }
        public long LastModifiedHeight { get; set; }

        /// <summary>Node-local, never stored: a view of the payment as matching reads it (KeptPaymentsCache), not the payment whole.</summary>
        [BsonIgnore] internal bool IsMatchingView { get; set; }
        /// <summary>Node-local, never stored: of a matching view, how many outputs the payment has whole (what reading it counts).</summary>
        [BsonIgnore] internal int? WholeOutputCount { get; set; }
        /// <summary>Node-local, never stored: of a matching view, how many coins the payment spent (its view names none).</summary>
        [BsonIgnore] internal int? WholeInputCount { get; set; }
        /// <summary>Node-local, never stored: of a matching view of one destination, each output's place among the payment's outputs of at least dust (-1 for one it sums).</summary>
        [BsonIgnore] internal int[]? WholePlaces { get; set; }
        /// <summary>Node-local, never stored: of a matching view, the packed payment it was made from (a claim through the view is made there too).</summary>
        [BsonIgnore] internal object? PackedOrigin { get; set; }

        public static string IdOf(string txid, string scUID) => $"{txid}|{scUID}";
    }

    /// <summary>
    /// Reads and writes of the attestation tables. Every write goes through here and is stamped with the height of the
    /// block being applied (<see cref="StateWriteContext.StampHeight"/>), which is what the snapshot diff copies by.
    /// Methods take the database so a replay into a scratch database uses the same code as the live node.
    /// </summary>
    public static partial class BtcAttestStore
    {
        public const string Headers = "btc_attested_headers";
        public const string Scripts = "btc_vault_scripts";
        public const string Coins = "btc_vault_coins";
        public const string Totals = "btc_vault_totals";
        public const string Meta = "btc_attest_meta";
        public const string SignerSets = "btc_attest_signers";
        public const string Withdrawals = "btc_vault_withdrawals";
        public const string Payments = "btc_vault_payments";

        /// <summary>Every collection of this layer (state wipe, chain-reference migration, snapshot list).</summary>
        public static readonly string[] AllCollections = { Headers, Scripts, Coins, Totals, Meta, SignerSets, Withdrawals, Payments, VaultFigures.BlockCredits, VaultFigures.Completed, VaultFigures.SweepRates, VerifiedXCore.Services.ValidatorBond.Collection, VerifiedXCore.Services.ValidatorSeats.Collection, VerifiedXCore.Services.ValidatorSeats.SetsCollection, VerifiedXCore.Services.SlashingEvidence.Collection, VerifiedXCore.Services.SlashDigest.Collection, VerifiedXCore.Bitcoin.Services.BurnAttestations.Collection, VerifiedXCore.Services.CommitteeSeed.Collection, VerifiedXCore.Services.CommitteeSeed.EmergencyCollection, VerifiedXCore.Services.CheckpointCommitment.Collection, VerifiedXCore.Services.Finality.VotesCollection, VerifiedXCore.Services.Finality.CheckpointsCollection, BtcReportOutage.StalledReports, BtcReportOutage.Suspended, BtcWithdrawals.ExitControlCollection };

        public static LiteDatabase Db => DbContext.DB_BtcAttest;

        public static void EnsureIndexes(LiteDatabase db)
        {
            KeptPaymentsCache.ForgetAll(); // a store opened: nothing kept of one before it is used for it
            KeptFixedRows.Forget();
            db.GetCollection<AttestedHeaderRow>(Headers).EnsureIndex(x => x.LastModifiedHeight);
            var scripts = db.GetCollection<VaultDepositScriptRow>(Scripts);
            scripts.EnsureIndex(x => x.SmartContractUID);
            scripts.EnsureIndex(x => x.LastModifiedHeight);
            scripts.EnsureIndex(x => x.KeyUID);
            scripts.EnsureIndex(x => x.RetiredAtVfxHeight);
            try { scripts.EnsureIndex("VaultGeneration", GenerationExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Vault generation index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { scripts.EnsureIndex("NewestGeneration", NewestGenerationExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Newest generation index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { scripts.EnsureIndex("StrandedVault", StrandedVaultExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Stranded vault index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            var coins = db.GetCollection<VaultCoinRow>(Coins);
            coins.EnsureIndex(x => x.SmartContractUID);
            coins.EnsureIndex(x => x.FreeOf);
            try { coins.EnsureIndex(PlaceToCloseIndexName, PlaceToCloseIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Coins to close index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { coins.EnsureIndex(OrphanedHeldIndexName, OrphanedHeldIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Dropped coins still held index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { coins.EnsureIndex("SweepCoins", SweepCoinsExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Vault sweep coin index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            coins.EnsureIndex(x => x.CreatedInHeight);
            coins.EnsureIndex(x => x.SpentInHeight);
            coins.EnsureIndex(x => x.SpentByTxid); // the coins one transaction spent
            coins.EnsureIndex(x => x.LastModifiedHeight);
            // A vault's recent coins are read without every other vault's.
            try { coins.EnsureIndex(CoinVaultCreatedIndexName, CoinVaultCreatedIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Coin vault and height index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // And its recently spent ones.
            try { coins.EnsureIndex(CoinVaultSpentIndexName, CoinVaultSpentIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Coin vault and spent height index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // A key's free coins are read in the order withdrawals choose them, as many as one needs, without the rest.
            try
            {
                coins.EnsureIndex(FreeCoinsLargestIndexName, FreeCoinsLargestIndexExpression);
                coins.EnsureIndex(FreeCoinsSmallestIndexName, FreeCoinsSmallestIndexExpression);
            }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Free coin value indexes: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            db.GetCollection<VaultFigures.BlockCreditRow>(VaultFigures.BlockCredits).EnsureIndex(x => x.LastModifiedHeight);
            db.GetCollection<VaultFigures.CompletedRow>(VaultFigures.Completed).EnsureIndex(x => x.LastModifiedHeight);
            db.GetCollection<VaultFigures.SweepRateRow>(VaultFigures.SweepRates).EnsureIndex(x => x.LastModifiedHeight);
            db.GetCollection<VaultDepositTotalRow>(Totals).EnsureIndex(x => x.LastModifiedHeight);
            db.GetCollection<AttestationSignerSetRow>(SignerSets).EnsureIndex(x => x.LastModifiedHeight);
            var withdrawals = db.GetCollection<VaultWithdrawalRow>(Withdrawals);
            withdrawals.EnsureIndex(x => x.SmartContractUID);
            withdrawals.EnsureIndex(x => x.State);
            withdrawals.EnsureIndex(x => x.RequestHash);
            withdrawals.EnsureIndex(x => x.LastModifiedHeight);
            withdrawals.EnsureIndex(x => x.RequestVfxHeight); // the sweep rate reads the last thousand blocks' requests only
            withdrawals.EnsureIndex(x => x.ShareReturnDueBitcoinHeight); // 0 on every row with nothing owed: those are never read
            // A vault's rows in one state are read without its rows in every other state, which are never deleted.
            try { withdrawals.EnsureIndex(VaultStateIndexName, VaultStateIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal vault and state index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // A vault's shares still owed are read without every other vault's.
            // The rows the block's coin-read budget held back: tried again at the next block's start without reading every waiting row.
            try { withdrawals.EnsureIndex(PinBudgetHeldIndexName, PinBudgetHeldIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal held-back index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // And in the order they are tried in, and by vault: a block's start reads as many as it can try, not all there are.
            try { withdrawals.EnsureIndex(HeldOrderIndexName, HeldOrderIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal held order index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(HeldVaultIndexName, HeldVaultIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal held vault index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The same orders once kept without the rows' tags (keys not whole): no longer read.
            foreach (var old in new[] { "HeldOrder", "HeldVault", "RetryOrder" })
                try { withdrawals.DropIndex(old); }
                catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal index {old}: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // A large vault's rows in the turns, by their place and by vault, and the rows of each vault's pass.
            try { withdrawals.EnsureIndex(TurnIndexName, TurnIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal turn index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(TurnVaultIndexName, TurnVaultIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal turn vault index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(PassIndexName, PassIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal pass index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The shares owed back in the order they are paid back in, and those owed since before they had a place in it.
            try { withdrawals.EnsureIndex(ShareTurnIndexName, ShareTurnIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal share turn index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(ShareWithNoPlaceIndexName, ShareWithNoPlaceIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal share place index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The rows held for coin reads, vault by vault.
            try { withdrawals.EnsureIndex(CoinTurnIndexName, CoinTurnIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal coin turn index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The waiting rows in the order a 30th block's retry tries them in: it reads as many as it can try.
            try { withdrawals.EnsureIndex("ReportRetryOrder", ReportRetryExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Report retry order index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(RetryOrderIndexName, RetryOrderIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal retry order index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The rows fixed on coins whose values are not on them yet: noted at a block's start without reading every fixed row.
            try { withdrawals.EnsureIndex(CoinsToNoteIndexName, CoinsToNoteIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal coin values index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The fixed exit parts and sweeps: those whose fee is raised by rule are found without every other fixed row.
            try { withdrawals.EnsureIndex(FixedWithdrawal.RaisedByRuleIndexName, FixedWithdrawal.RaisedByRuleIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal raised-by-rule index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // And those of them the rule may still raise, by when.
            try { db.GetCollection<FixedFigures>(FixedFigures.Collection).EnsureIndex(f => f.RaiseOrder); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal raise order index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The rows still waiting, the oldest first: a block's start reads as many past their window as it closes, not all there are.
            try { withdrawals.EnsureIndex(WaitingSinceIndexName, WaitingSinceIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal waiting-since index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The rows held for a payment's booking, by the end of their wait: null on every other row.
            try { withdrawals.EnsureIndex(HeldUntilIndexName, HeldUntilIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal held-until index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // The rows with a transaction among their pins: a spend Bitcoin shows is matched to them, not to every row of its vault.
            try { withdrawals.EnsureIndex(PinTxidIndexName, PinTxidIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal pin index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(OwedShareIndexName, OwedShareIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal owed-share index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(SettledByUnfixedIndexName, SettledByUnfixedIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal unfixed-payment index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            try { withdrawals.EnsureIndex(OpenPayoutName, OpenPayoutExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Withdrawal open payout index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            var payments = db.GetCollection<VaultPaymentRow>(Payments);
            payments.EnsureIndex(x => x.SmartContractUID);
            // A vault's kept payments still claimable are read without the vault's older ones, which are kept for good.
            try { payments.EnsureIndex(PaymentSeenIndexName, PaymentSeenIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Payment vault and height index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            payments.EnsureIndex(x => x.SeenAtVfxHeight);
            payments.EnsureIndex(x => x.BitcoinHeight);
            payments.EnsureIndex(x => x.LastModifiedHeight);
            try { payments.EnsureIndex(PaymentChangedIndexName, PaymentChangedIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Payment vault and change index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // And by tag after the height: a large vault's pass reads its payments in parts, from where it stopped.
            try { payments.EnsureIndex(PaymentChangedIdIndexName, PaymentChangedIdIndexExpression); }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Payment vault and change index: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // Older builds indexed every output on the payment itself.
            payments.DropIndex("PaymentDestination");
            payments.DropIndex("PaymentKeyScripts");
            try { payments.DropIndex("PaymentVaultChangedId"); } // the same order once kept by id (not whole on every node): no longer read
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"Payment index PaymentVaultChangedId: {ex.Message}", "BtcAttestStore.EnsureIndexes()"); }
            // Built whole at every start, never in a block: a node that ran an older build kept payments without them, and a stop between a
            // payment's write and its sum's would leave them short with the marker in place. Read a short page at a time.
            RebuildPaymentSizes(db);
            RebuildKeyCoins(db);
            RebuildHeldByKey(db);
            VerifiedXCore.Services.ValidatorBond.EnsureIndexes(db); // validator bonds are kept with the other height-stamped tables
            VerifiedXCore.Services.ValidatorSeats.EnsureIndexes(db); // and the seats, which are read from them
            VerifiedXCore.Services.SlashingEvidence.EnsureIndexes(db); // and the evidence recorded against validators
            VerifiedXCore.Services.SlashDigest.EnsureIndexes(db); // and the slashing digest's entries, written with the evidence rows
            VerifiedXCore.Bitcoin.Services.BurnAttestations.EnsureIndexes(db); // and the burns the seats attested
            VerifiedXCore.Services.CommitteeSeed.EnsureIndexes(db); // and the seeds the committees are drawn with
            VerifiedXCore.Services.CheckpointCommitment.EnsureIndexes(db); // and the finality checkpoints' state commitments
            VerifiedXCore.Services.CheckpointAccumulator.EnsureIndexes(db); // and the set hash they take the state by
            BtcWithdrawals.EnsureExitControlIndexes(db); // and the holders' controls of their exits
            VerifiedXCore.Services.Finality.EnsureIndexes(db); // and the finality votes and checkpoints
        }

        // ── Meta ────────────────────────────────────────────────────────────────────────────────────────────

        public static AttestationMetaRow? GetMeta(LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<AttestationMetaRow>(Meta).FindById(AttestationMetaRow.TheId);

        /// <remarks><paramref name="placeOnly"/>: only how far a pass has got changed, which says nothing of a coin or Bitcoin's height (<see cref="CoinsVersion"/>).</remarks>
        public static void SaveMeta(AttestationMetaRow meta, LiteDatabase? db = null, bool placeOnly = false)
        {
            meta.Id = AttestationMetaRow.TheId;
            meta.LastModifiedHeight = StateWriteContext.WriteHeight;
            try { (db ?? Db).GetCollection<AttestationMetaRow>(Meta).Upsert(meta); }
            finally
            {
                if (placeOnly) NoteWrittenNotOfCoins(); else NoteWritten();
                VaultFigureReads.TransferInputsChanged(db ?? Db);
            }
        }

        // ── Headers ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>The attested, still active header at a Bitcoin height, parsed; null when there is none.</summary>
        public static BtcHeader? HeaderAt(long height, LiteDatabase? db = null)
        {
            var row = (db ?? Db).GetCollection<AttestedHeaderRow>(Headers).FindById(height);
            if (row == null || !row.Active) return null;
            return BtcHeader.TryParse(row.Hex, out var header) ? header : null;
        }

        public static void SaveHeader(long height, BtcHeader header, long attestedAtVfxHeight, LiteDatabase? db = null)
        {
            try
            {
                (db ?? Db).GetCollection<AttestedHeaderRow>(Headers).Upsert(new AttestedHeaderRow
                {
                    Height = height, Hash = header.Hash, Hex = header.Hex, Active = true,
                    AttestedAtVfxHeight = attestedAtVfxHeight, LastModifiedHeight = StateWriteContext.WriteHeight,
                });
            }
            finally { NoteWritten(); }
        }

        // ── Vault scripts ───────────────────────────────────────────────────────────────────────────────────

        public static VaultDepositScriptRow? ScriptRow(string? scriptHex, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scriptHex)) return null;
            Interlocked.Increment(ref _scriptRowCalls);
            return (db ?? Db).GetCollection<VaultDepositScriptRow>(Scripts).FindById(scriptHex.ToLowerInvariant());
        }
        private static long _scriptRowCalls;
        /// <summary>Tests only: how many times a script's key row was looked up.</summary>
        internal static long ScriptRowCallsForTests => Interlocked.Read(ref _scriptRowCalls);

        /// <summary>The vault's current key: its newest generation. Null when the chain does not watch the vault.</summary>
        public static VaultDepositScriptRow? ScriptRowForVault(string? scUID, LiteDatabase? db = null) =>
            string.IsNullOrEmpty(scUID) ? null : EndKey(scUID, true, db).Key;

        /// <summary>The first row in the vault's key order, including the tie order for a generation.</summary>
        public static VaultDepositScriptRow? FirstScriptRowForVault(string? scUID, LiteDatabase? db = null) =>
            string.IsNullOrEmpty(scUID) ? null : EndKey(scUID, false, db).Key;

        /// <summary>The script is compared as written. The vault name follows the store's collation, as in ScriptRowsForVault.</summary>
        internal static bool HasScript(string? scUID, string? scriptHex, LiteDatabase? db = null, bool ignoreCase = false)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(scriptHex)) return false;
            var d = db ?? Db;
            return ScriptRow(scriptHex, d) is { } key
                && string.Equals(key.ScriptHex, scriptHex, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                && d.Collation.Compare(key.SmartContractUID, scUID) == 0;
        }

        /// <summary>
        /// Every key the vault has had, oldest first. A key made on another branch for a replaced key comes before the key of
        /// its generation on this branch (<see cref="VaultDepositScriptRow.SiblingOfScriptHex"/>), so the last is always the
        /// vault's current key and the first its key of creation.
        /// </summary>
        public static List<VaultDepositScriptRow> ScriptRowsForVault(string? scUID, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID)) return new List<VaultDepositScriptRow>();
            Interlocked.Increment(ref _scriptRowsForVaultCalls);
            return InGenerationOrder((db ?? Db).GetCollection<VaultDepositScriptRow>(Scripts).Find(x => x.SmartContractUID == scUID));
        }

        private static List<VaultDepositScriptRow> InGenerationOrder(IEnumerable<VaultDepositScriptRow> keys) =>
            keys.OrderBy(r => r.Generation).ThenBy(r => r.SiblingOfScriptHex == null ? 1 : 0).ThenBy(r => r.ScriptHex, StringComparer.Ordinal).ToList();

        private static long _scriptRowsForVaultCalls;

        /// <summary>
        /// How many key rows the vault has (<see cref="ScriptRowsForVault"/>), counted through the index without reading the rows, and kept
        /// until a key of this vault changes, a commit or a restore.
        /// </summary>
        public static int ScriptRowCountForVault(string? scUID, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID)) return 0;
            var d = db ?? Db;
            var key = $"{StoreKey(d)}|{scUID}";
            var version = (KeysVersionOf(scUID, d), AllKeysVersion, Commits);
            lock (_scriptCounts)
                if (_scriptCounts.TryGetValue(key, out var known) && known.Version == version) return known.Count;
            var count = d.GetCollection<VaultDepositScriptRow>(Scripts).Count(x => x.SmartContractUID == scUID);
            lock (_scriptCounts)
            {
                if (_scriptCounts.Count > 100_000) _scriptCounts.Clear();
                _scriptCounts[key] = (version, count);
            }
            return count;
        }
        private static readonly Dictionary<string, ((long, long, long) Version, int Count)> _scriptCounts = new(StringComparer.Ordinal);
        /// <summary>Tests only: the key-row counts kept are let go (BtcWithdrawals.ForgetNodeMemoryForTests).</summary>
        internal static void ForgetKeptCountsForTests() { lock (_scriptCounts) _scriptCounts.Clear(); }

        /// <summary>
        /// A number for each store this node opens, never given to another (a hash of the object may be): what this node keeps of a store's
        /// rows in memory is kept under it, so a figure read of one store is never an answer for another.
        /// </summary>
        internal static long StoreKey(LiteDatabase d) => _storeKeys.GetValue(d, _ => new System.Runtime.CompilerServices.StrongBox<long>(Interlocked.Increment(ref _lastStoreKey))).Value;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase, System.Runtime.CompilerServices.StrongBox<long>> _storeKeys = new();
        private static long _lastStoreKey;

        /// <summary>Tests only: how many times every key of a vault was read.</summary>
        internal static long ScriptRowsForVaultCallsForTests => Interlocked.Read(ref _scriptRowsForVaultCalls);

        /// <summary>The vaults with a key made from <paramref name="from"/> on and before <paramref name="until"/>, their first or a later one.</summary>
        public static List<string> VaultsWithAKeyMadeBetween(long from, long until) =>
            Db.GetCollection<VaultDepositScriptRow>(Scripts).Find(x => x.CreatedAtVfxHeight >= from && x.CreatedAtVfxHeight < until)
                .Select(r => r.SmartContractUID).Where(uid => !string.IsNullOrEmpty(uid)).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>The key a coin is held under: the script it pays (the vault's first script for a coin recorded without one).</summary>
        public static VaultDepositScriptRow? ScriptRowOfCoin(VaultCoinRow? coin, LiteDatabase? db = null)
        {
            Interlocked.Increment(ref _scriptRowOfCoinCalls);
            return coin == null ? null : (coin.ScriptHex != null ? ScriptRow(coin.ScriptHex, db) : EndKey(coin.SmartContractUID, newest: false, db).Key);
        }
        private static long _scriptRowOfCoinCalls;
        /// <summary>Tests only: how many times a coin's key was looked up.</summary>
        internal static long ScriptRowOfCoinCallsForTests => Interlocked.Read(ref _scriptRowOfCoinCalls);

        public static void SaveScript(VaultDepositScriptRow row, LiteDatabase? db = null)
        {
            row.ScriptHex = row.ScriptHex.ToLowerInvariant();
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            var store = db ?? Db;
            var before = BtcVaultKeys.KeyHolderIndex.BeforeSave(store);
            var changedStranding = false;
            try
            {
                VaultDepositScriptRow? prior = null;
                var ownTransaction = WithKeyCoins(store, () =>
                {
                    var scripts = store.GetCollection<VaultDepositScriptRow>(Scripts);
                    prior = scripts.FindById(row.ScriptHex);
                    changedStranding = (prior?.StrandedSinceVfxHeight > 0) != (row.StrandedSinceVfxHeight > 0);
                    scripts.Upsert(row);
                    SaveRekeyTarget(store, prior, row);
                    // A new holder count alone changes neither KeyCoinRow.SetKey nor the stranded amount.
                    if (prior != null && prior.SmartContractUID == row.SmartContractUID && prior.ScriptHex == row.ScriptHex
                        && prior.Generation == row.Generation && (prior.SiblingOfScriptHex == null) == (row.SiblingOfScriptHex == null)
                        && (prior.RetiredAtVfxHeight > 0) == (row.RetiredAtVfxHeight > 0)
                        && (prior.StrandedSinceVfxHeight > 0) == (row.StrandedSinceVfxHeight > 0)
                        && (prior.RekeyDueSinceVfxHeight > 0) == (row.RekeyDueSinceVfxHeight > 0)) return;
                    RefreshKeyCoins(store, row);
                    RefreshStranded(store, row, prior);
                });
                BtcVaultKeys.KeyHolderIndex.Saved(store, prior, row, before, ownTransaction);
            }
            finally
            {
                BtcVaultKeys.KeyHolderIndex.SaveEnded(store, before);
                if (changedStranding)
                {
                    Interlocked.Increment(ref _strandedKeysVersion);
                    _coinWritesOnThisThread++;
                }
                NoteScriptsWritten(row.SmartContractUID, db);
            }
        }

        /// <summary>
        /// Moves on after every key saved that is stranded now and was not before, or the other way round: which of a vault's coins count
        /// (BtcDepositMaturity.YoungSats) changes with that alone. What may change every key moves <see cref="CoinsVersion"/>. Node-local; never stored.
        /// </summary>
        internal static long StrandedKeysVersion => Interlocked.Read(ref _strandedKeysVersion);
        private static long _strandedKeysVersion;

        /// <summary>
        /// Moves on after every write that can change the vault key rows of any database: a key saved (<see cref="SaveScript"/>),
        /// the tables wiped (<see cref="WipeAll"/>), a snapshot slot copied back (StateSnapshotService.RestoreSlotToLive) and
        /// a rollback of the databases' open writes (DbContext.Rollback). The holder index of the keys
        /// (BtcVaultKeys.FirstBlockNotListing) is built again from the rows once it has moved. Node-local; never stored.
        /// </summary>
        public static long ScriptsVersion => Interlocked.Read(ref _scriptsVersion);
        private static long _scriptsVersion;

        /// <summary>
        /// Moves on after every commit of the store's writes (DbContext.Commit). Another thread's writes are counted in
        /// <see cref="ScriptsVersion"/> when made, before they are committed; a reader that read the rows in between read the
        /// committed ones, so it reads them again once this has moved too (VaultKeyCheckReads). Node-local; never stored.
        /// </summary>
        public static long Commits => Interlocked.Read(ref _commits);
        private static long _commits;

        internal static void NoteCommitted() => Interlocked.Increment(ref _commits);

        /// <summary>
        /// The vault key rows may have changed: read after the write, so a reader that saw the old number reads the rows again.
        /// <paramref name="vault"/>: the one vault whose key was written (<see cref="KeysVersionOf"/>); none for every vault's (a
        /// wipe, a restore, a rollback: <see cref="AllKeysVersion"/>).
        /// <paramref name="nothingTakenBack"/>: a rollback that found nothing written, as when a block is refused. What admissions keep of vaults
        /// stands then: it was read from committed rows, and those are the same.
        /// </summary>
        internal static void NoteScriptsWritten(string? vault = null, LiteDatabase? db = null, bool nothingTakenBack = false)
        {
            if (vault == null || (db ?? Db) == null)
            {
                Interlocked.Increment(ref _withdrawalWrites); // a wipe, a restore, a rollback: the withdrawal rows too may have changed
                Interlocked.Increment(ref _allKeysVersion); // before the per-vault counts are let go: a reader that saw them sees this moved
                _keysVersionOf.Clear();
            }
            else KeyVersions(db ?? Db).AddOrUpdate(vault, 1, (_, n) => n + 1);
            Interlocked.Increment(ref _scriptsVersion);
            Interlocked.Increment(ref _heldKeyVersion);
            var written = Interlocked.Increment(ref _payoutWrites);
            // After the counts: whoever asks once this is let go takes nothing that went by the old ones.
            if (vault != null) VaultFigureReads.TransferInputsChanged(db ?? Db, vault);
            else if (!nothingTakenBack) VaultFigureReads.EveryVaultChanged(db ?? Db);
            if (vault != null && (db ?? Db) is { } store) BtcWithdrawals.PayoutRows.NoteKeySaved(written, store, vault);
            NoteWritten(keepsHeldCoins: false, ofCoins: vault == null);
        }

        /// <summary>
        /// Moves on before and after every write of a withdrawal row (a waiting reason alone included) or a kept payment, after every write
        /// of a vault's key, and with every rollback, wipe and restore: what one operation keeps of those rows (BtcWithdrawals.PayoutRows)
        /// is read again once it has moved by any write but the operation's own, which it takes over. Node-local; never stored.
        /// </summary>
        internal static long PayoutWrites => Interlocked.Read(ref _payoutWrites);
        private static long _payoutWrites;

        /// <summary>Moves on when the key rows of every vault may have changed (a wipe, a snapshot restore, a rollback). Node-local.</summary>
        public static long AllKeysVersion => Interlocked.Read(ref _allKeysVersion);
        private static long _allKeysVersion;

        /// <summary>
        /// A write under another spelling of a vault can change either end of its keys. Use the same equality
        /// as the store even when no row bearing that spelling was present at the time of the earlier read.
        /// </summary>
        public static long KeysVersionOf(string vault) => KeysVersionOf(vault, Db);

        internal static long KeysVersionOf(string vault, LiteDatabase? db) =>
            db != null && KeyVersions(db).TryGetValue(vault, out var n) ? n : 0;

        private static System.Collections.Concurrent.ConcurrentDictionary<string, long> KeyVersions(LiteDatabase db) =>
            _keysVersionOf.GetValue(db, d => new(StringComparer.Create(d.Collation.Culture, d.Collation.SortOptions)));

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiteDatabase,
            System.Collections.Concurrent.ConcurrentDictionary<string, long>> _keysVersionOf = new();

        /// <summary>
        /// Moves on after every write to the coins, totals, keys, meta, withdrawals or kept payments, through this class (and
        /// with <see cref="ScriptsVersion"/>), and to a vault's ledger entries and completed total (VaultLedgerStore, VaultFigures). A figure read once and kept for several rows (BtcWithdrawals' retry passes)
        /// is read again once it has moved, so what is kept is always what a read now would return. A waiting row whose
        /// reason alone is saved does not move it (<see cref="SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?, bool)"/>).
        /// Node-local; never stored.
        /// </summary>
        public static long WritesVersion => Interlocked.Read(ref _writesVersion);
        private static long _writesVersion;

        internal static long LedgerWrites => Interlocked.Read(ref _ledgerWrites);
        private static long _ledgerWrites;

        /// <summary>A vault's ledger entry is written: it says nothing of a coin, so <see cref="CoinsVersion"/> stays, and every other version moves.</summary>
        internal static void NoteLedgerWritten()
        {
            NotePaymentWrite();
            Interlocked.Increment(ref _ledgerWrites);
        }

        /// <summary>
        /// Moves with <see cref="WritesVersion"/>, except for the writes no figure of a vault's held coins reads: a coin saved
        /// with nothing changed but its pins (unspent and pinned are both held), and a withdrawal row. A vault's backing
        /// (BtcVaultKeys.BackingSats) is kept under it: kept under every write, a block's pins read it again for each
        /// withdrawal the block fixed. Accounting alone also leaves this version unchanged.
        /// Node-local; never stored.
        /// </summary>
        public static long HeldCoinsVersion => Interlocked.Read(ref _heldCoinsVersion);
        private static long _heldCoinsVersion;

        /// <summary>
        /// Moves with <see cref="HeldCoinsVersion"/>, except for the writes that say nothing of a coin or Bitcoin's height: a vault's
        /// ledger entries, its totals other than what its coins move, its kept payments, a key of one vault, and a spent coin of which
        /// only the holders changed (a withdrawal settled by the payment that spent it). How long coins wait (BtcDepositMaturity) is kept
        /// under it, and with <see cref="StrandedKeysVersion"/> a vault's young sats: kept under the others, a block read the same coins again after
        /// each transfer, each key it kept and each withdrawal it fixed or settled, and a node after each block with a transfer of any vault.
        /// Node-local; never stored.
        /// </summary>
        public static long CoinsVersion => Interlocked.Read(ref _coinsVersion);
        private static long _coinsVersion;

        /// <summary>
        /// How many times this thread has moved <see cref="WritesVersion"/>: a reader that keeps something across writes of its
        /// own tells them from any other writer's (BtcWithdrawals' retry passes, across a fix). Node-local; never stored.
        /// </summary>
        internal static long WritesOnThisThread => _writesOnThisThread;
        [ThreadStatic] private static long _writesOnThisThread;

        /// <summary>How many times this thread has moved <see cref="CoinsVersion"/> or <see cref="StrandedKeysVersion"/>. Node-local; never stored.</summary>
        internal static long CoinWritesOnThisThread => _coinWritesOnThisThread;
        [ThreadStatic] private static long _coinWritesOnThisThread;

        // Both counters only increase. A pin changes the coins available to a sweep.
        // An open bridge lock changes the fee ceiling, even without a coin or key write.
        private static long _sweepWrites;
        internal static long SweepFiguresVersion =>
            unchecked(Interlocked.Read(ref _sweepWrites) + VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.Changes);

        internal static void NoteWritten() => NoteWritten(keepsHeldCoins: false);

        /// <summary>A write that says nothing of a coin or Bitcoin's height (<see cref="CoinsVersion"/>).</summary>
        internal static void NoteWrittenNotOfCoins() => NoteWritten(keepsHeldCoins: false, ofCoins: false);

        private static void NoteWritten(bool keepsHeldCoins, bool ofCoins = true)
        {
            if (!keepsHeldCoins && ofCoins)
            {
                Interlocked.Increment(ref _coinsVersion);
                _coinWritesOnThisThread++;
            }
            if (!keepsHeldCoins) Interlocked.Increment(ref _heldCoinsVersion);
            Interlocked.Increment(ref _sweepWrites);
            NoteAccountingWrite();
        }

        private static void NotePaymentWrite()
        {
            NoteWrittenNotOfCoins();
            if (VaultFigureReads.CurrentBooking is { } booking) booking.PaymentWrites++;
        }

        private static void NoteWithdrawalWrite(string reference)
        {
            NoteWritten(keepsHeldCoins: true);
            if (VaultFigureReads.CurrentBooking is { } booking && booking.Reference == reference) booking.RequestWrites++;
        }

        // Ledger and accounting writes still invalidate figures that depend on balances.
        internal static void NoteAccountingWrite()
        {
            _writesOnThisThread++;
            Interlocked.Increment(ref _writesVersion);
        }

        /// <summary>The fields a pin or its release changes on a held coin, and the write height.</summary>
        private static readonly string[] PinFields =
            { nameof(VaultCoinRow.Status), nameof(VaultCoinRow.PinnedToRef), nameof(VaultCoinRow.AlsoPinnedTo), nameof(VaultCoinRow.FreeOf), nameof(VaultCoinRow.LastModifiedHeight) };

        private static bool Held(VaultCoinStatus s) => s is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned;

        /// <summary>Whether <paramref name="coin"/> differs from <paramref name="previous"/> only in its pins, held before and after.</summary>
        private static bool PinsOnly(VaultCoinRow coin, VaultCoinRow? previous, LiteDatabase d) => Held(coin.Status) && HoldersOnly(coin, previous, d);

        /// <summary>The same, or not held before nor after (<see cref="CoinsVersion"/>).</summary>
        private static bool HoldersOnly(VaultCoinRow coin, VaultCoinRow? previous, LiteDatabase d)
        {
            if (previous == null || coin.Status != previous.Status && !(Held(previous.Status) && Held(coin.Status))) return false;
            if (previous.Status == VaultCoinStatus.Unspent && (previous.FreeOf == null || d.Collation.Compare(previous.FreeOf, previous.SmartContractUID) != 0))
                return false;
            return SameApartFromPins(coin, previous, d);
        }

        private static bool SameApartFromPins(VaultCoinRow coin, VaultCoinRow previous, LiteDatabase d)
        {
            var before = d.Mapper.ToDocument(previous);
            var after = d.Mapper.ToDocument(coin);
            foreach (var field in PinFields) { before.Remove(field); after.Remove(field); }
            return LiteDB.JsonSerializer.Serialize(before) == LiteDB.JsonSerializer.Serialize(after);
        }

        // ── Coins and totals ────────────────────────────────────────────────────────────────────────────────

        public static string OutpointKey(string txid, long vout) => $"{txid}:{vout}".ToLowerInvariant();

        public static VaultCoinRow? Coin(string? outpoint, LiteDatabase? db = null) =>
            string.IsNullOrEmpty(outpoint) ? null : (db ?? Db).GetCollection<VaultCoinRow>(Coins).FindById(outpoint.ToLowerInvariant());

        /// <summary>The coins at these outpoints that the store has, each as <see cref="Coin"/> reads it; many are read at once, not one search of the store each.</summary>
        public static Dictionary<string, VaultCoinRow> CoinsAt(IEnumerable<string> outpoints, LiteDatabase? db = null)
        {
            var col = (db ?? Db).GetCollection<VaultCoinRow>(Coins);
            var found = new Dictionary<string, VaultCoinRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var some in outpoints.Where(o => !string.IsNullOrEmpty(o)).Select(o => o.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Chunk(1_000))
                foreach (var coin in col.Find(DbQuery.In("_id", some.Select(o => new BsonValue(o)))))
                    found[coin.Outpoint] = coin;
            return found;
        }

        public static List<VaultCoinRow> CoinsOf(string scUID, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultCoinRow>(Coins).Find(x => x.SmartContractUID == scUID).ToList();

        /// <summary>Every coin created or spent by a Bitcoin block above <paramref name="bitcoinHeight"/> (what a rewind to that height takes back).</summary>
        public static List<VaultCoinRow> CoinsTouchedAbove(long bitcoinHeight, LiteDatabase? db = null)
        {
            var coins = (db ?? Db).GetCollection<VaultCoinRow>(Coins);
            return coins.Find(x => x.CreatedInHeight > bitcoinHeight)
                .Concat(coins.Find(x => x.SpentInHeight > bitcoinHeight))
                .GroupBy(c => c.Outpoint, StringComparer.Ordinal).Select(g => g.First()).ToList();
        }

        /// <summary>Every vault's coins made in the Bitcoin block at <paramref name="bitcoinHeight"/> (indexed).</summary>
        public static List<VaultCoinRow> CoinsCreatedIn(long bitcoinHeight, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultCoinRow>(Coins).Find(x => x.CreatedInHeight == bitcoinHeight).Where(c => c.CreatedInHeight == bitcoinHeight).ToList();

        /// <summary>The vault's Unspent coins (not pinned, not spent).</summary>
        public static List<VaultCoinRow> FreeCoinsOf(string scUID, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultCoinRow>(Coins).Find(x => x.FreeOf == scUID).Where(c => c.Status == VaultCoinStatus.Unspent && c.SmartContractUID == scUID).ToList();

        // The key of a free coin's place among the free coins of its script: the script (a coin with none: '?' and its vault), the
        // value, the Bitcoin height it was made in and its outpoint. Null, so out of the way, for a coin that is not free. The
        // outpoint's characters are written with digits alone, keeping their order (no code begins another): the database compares
        // text by the language of the machine it was made on, and digits are in one order in all of them.
        private const string FreeCoinScript = "IIF($.ScriptHex = null, IIF(LENGTH($.FreeOf) <= 200, '?' + $.FreeOf, '?|long'), IIF(LENGTH($.ScriptHex) <= 200, $.ScriptHex, '|long'))";
        private const string OutpointInDigits = "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE($._id, '9', '90'), 'a', '91'), 'b', '92'), 'c', '93'), 'd', '94'), 'e', '95'), 'f', '96')";
        private const string FreeCoinOrderStart = "IIF($.FreeOf = null OR $.ValueSats <= 0, null, " + FreeCoinScript + " + '|' + FORMAT(";
        private const string FreeCoinOrderEnd = ", 'D19') + '|' + FORMAT($.CreatedInHeight, 'D19') + '|' + " + OutpointInDigits + ")";
        /// <summary>A script's free coins, the largest first, then the older, then the lower outpoint: the order a withdrawal takes several in.</summary>
        internal const string FreeCoinsLargestIndexExpression = FreeCoinOrderStart + "9000000000000000000 - $.ValueSats" + FreeCoinOrderEnd;
        internal const string FreeCoinsLargestIndexName = "FreeCoinsLargest";
        /// <summary>A script's free coins, the smallest first, then the older, then the lower outpoint: the order one coin that covers an amount is chosen in.</summary>
        internal const string FreeCoinsSmallestIndexExpression = FreeCoinOrderStart + "$.ValueSats" + FreeCoinOrderEnd;
        internal const string FreeCoinsSmallestIndexName = "FreeCoinsSmallest";

        /// <summary>
        /// A vault's free coins of at least <paramref name="fromSats"/> under one script, the largest first, and no smaller one read.
        /// <paramref name="withScriptless"/>: also the coins recorded without a script, which are its first key's.
        /// </summary>
        public static List<VaultCoinRow> FreeCoinsWorth(string scUID, string scriptHex, bool withScriptless, long fromSats, LiteDatabase? db = null) =>
            FreeCoinsFrom(scUID, scriptHex, withScriptless, fromSats, db)
                .OrderByDescending(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).ToList();

        // The same coins one after the other, for a caller that needs only something of each: a key can have a million.
        private static IEnumerable<VaultCoinRow> FreeCoinsFrom(string scUID, string scriptHex, bool withScriptless, long fromSats, LiteDatabase? db)
        {
            var col = (db ?? Db).GetCollection<VaultCoinRow>(Coins);
            var last = (9_000_000_000_000_000_000 - Math.Max(1, fromSats)).ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            IEnumerable<VaultCoinRow> Of(string key, string? script) =>
                col.Find(DbQuery.Between(FreeCoinsLargestIndexExpression, key + "|", key + "|" + last + "|" + new string('9', 20)))
                    .Where(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats >= fromSats && c.SmartContractUID == scUID && string.Equals(c.ScriptHex, script, StringComparison.Ordinal));
            var found = Of(scriptHex.Length <= 200 ? scriptHex : "|long", scriptHex);
            return withScriptless ? found.Concat(Of(scUID.Length <= 200 ? "?" + scUID : "?|long", null)) : found;
        }

        /// <summary>
        /// The first <paramref name="want"/> of a vault's free coins under one script that <paramref name="usable"/> takes, the
        /// largest first, or the smallest of at least <paramref name="fromSats"/> first; of equal ones the older, then the lower
        /// outpoint. Read in that order through an index and only until it has them, whatever else the vault holds.
        /// <paramref name="withScriptless"/>: also the coins recorded without a script, which are its first key's.
        /// It stops after <paramref name="most"/> coins of the script looked at (and as many without one).
        /// Read: the coins it looked at, the same on every node, whether or not this node's index exists. StoppedEarly: it stopped at
        /// <paramref name="most"/>, so there may be usable ones it did not reach.
        /// </summary>
        public static (List<VaultCoinRow> Coins, int Read, bool StoppedEarly) FreeCoinsInValueOrder(string scUID, string scriptHex, bool withScriptless,
            bool largestFirst, long fromSats, int want, int most, Func<VaultCoinRow, bool> usable, LiteDatabase? db = null)
        {
            var col = (db ?? Db).GetCollection<VaultCoinRow>(Coins);
            var expression = largestFirst ? FreeCoinsLargestIndexExpression : FreeCoinsSmallestIndexExpression;
            var start = largestFirst ? "" : fromSats.ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            var found = new List<VaultCoinRow>();
            var read = 0;
            var stoppedEarly = false;
            void Look(string key, string? script)
            {
                int looked = 0, taken = 0, seen = 0;
                // In batches, each query closed before a coin is judged (which reads the store). A coin of another vault or script
                // whose key the database takes for this one is passed over and not counted.
                for (long limit = Math.Max(want, 4); ; limit = limit <= most && limit * 8 > most ? most + 1L : limit * 8)
                {
                    var rows = col.Query().Where(DbQuery.Between(expression, key + "|" + start, key + "|" + new string('9', 20)))
                        .OrderBy(BsonExpression.Create(expression)).Limit((int)Math.Min(limit, int.MaxValue)).ToList();
                    foreach (var coin in rows.Skip(seen))
                    {
                        if (coin.Status != VaultCoinStatus.Unspent || coin.ValueSats <= 0 || coin.SmartContractUID != scUID
                            || !string.Equals(coin.ScriptHex, script, StringComparison.Ordinal)) continue;
                        if (looked == most) { stoppedEarly = true; return; }
                        looked++;
                        read++;
                        if (!usable(coin)) continue;
                        found.Add(coin);
                        if (++taken == want) return;
                    }
                    if (rows.Count < limit) return;
                    seen = rows.Count;
                }
            }
            Look(scriptHex.Length <= 200 ? scriptHex : "|long", scriptHex);
            if (withScriptless) Look(scUID.Length <= 200 ? "?" + scUID : "?|long", null);
            var inOrder = largestFirst ? found.OrderByDescending(c => c.ValueSats) : found.OrderBy(c => c.ValueSats);
            return (inOrder.ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).Take(want).ToList(), read, stoppedEarly);
        }

        /// <summary>
        /// Coins a Bitcoin reorganisation put in another block: the rows of the withdrawals fixed on them say their new heights too
        /// (<see cref="VaultWithdrawalRow.CoinHeights"/>), each row read and written once for all of its coins. A coin's value and
        /// script are its transaction's, and never change.
        /// </summary>
        internal static void NoteCoinHeights(IReadOnlyCollection<VaultCoinRow> coins, LiteDatabase? db)
        {
            foreach (var ofRow in coins.SelectMany(c => (c.AlsoPinnedTo ?? new List<string>()).Prepend(c.PinnedToRef ?? "").Where(r => r != "")
                         .Distinct(StringComparer.Ordinal).Select(r => (Ref: r, Coin: c))).GroupBy(x => x.Ref, StringComparer.Ordinal))
            {
                if (Withdrawal(ofRow.Key, db) is not { CoinHeights: { } heights } row) continue;
                var placeOf = row.LiveCoins().Select((outpoint, at) => (outpoint, at)).ToDictionary(x => x.outpoint, x => x.at, StringComparer.Ordinal);
                var changed = false;
                foreach (var (_, coin) in ofRow)
                {
                    if (!placeOf.TryGetValue(coin.Outpoint, out var at) || at >= heights.Count || heights[at] == coin.CreatedInHeight) continue;
                    heights[at] = coin.CreatedInHeight;
                    changed = true;
                }
                if (changed) SaveWithdrawal(row, db);
            }
        }

        public static VaultDepositTotalRow Total(string scUID, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultDepositTotalRow>(Totals).FindById(scUID) ?? new VaultDepositTotalRow { SmartContractUID = scUID };

        /// <summary>
        /// Writes a coin and moves its vault's totals by the difference between the coin's previous and new status, so the
        /// totals can never drift from the coins. <paramref name="previous"/> is the row as read before the change (null
        /// for a new coin). <paramref name="newHeights"/>: a coin now made in another Bitcoin block is added to it, for a caller that
        /// writes several and then calls <see cref="NoteCoinHeights"/> for all of them; without it that is done here.
        /// </summary>
        public static void SaveCoin(VaultCoinRow coin, VaultCoinRow? previous, LiteDatabase? db = null, List<VaultCoinRow>? newHeights = null) =>
            SaveCoin(coin, previous, db, newHeights, null);

        internal static void SaveCoin(VaultCoinRow coin, VaultCoinRow? previous, LiteDatabase? db, List<VaultCoinRow>? newHeights, VaultDepositScriptRow? depositKey)
        {
            var d = db ?? Db;
            coin.Outpoint = coin.Outpoint.ToLowerInvariant();
            coin.FreeOf = coin.Status == VaultCoinStatus.Unspent ? coin.SmartContractUID : null;
            coin.LastModifiedHeight = StateWriteContext.WriteHeight;
            GiveBackLocks.CoinWritten(coin, previous);
            var holdersOnly = HoldersOnly(coin, previous, d);
            var pinsOnly = holdersOnly && Held(coin.Status);
            var spentHolder = holdersOnly && coin.Status == VaultCoinStatus.Spent && VaultFigureReads.CurrentBooking != null;
            if (spentHolder) NotePaymentWrite(); else NoteWritten(pinsOnly, ofCoins: !holdersOnly);
            WithKeyCoins(d, () =>
            {
                var changes = new Dictionary<(string Vault, string? Script), KeyCoinRow>();
                CountKeyCoin(changes, previous, -1);
                CountKeyCoin(changes, coin, 1);
                WriteHeldCoin(d, coin, previous, depositKey);
                ApplyKeyCoins(d, changes, depositKey);
            });
            VaultFigures.OnCoinSaved(coin, previous, d);
            VaultFigureReads.TransferInputsChanged(d, coin.SmartContractUID);
            if (previous != null && previous.SmartContractUID != coin.SmartContractUID)
                VaultFigureReads.TransferInputsChanged(d, previous.SmartContractUID);
            if (spentHolder) NotePaymentWrite(); else NoteWritten(pinsOnly, ofCoins: !holdersOnly); // and after: a figure read meanwhile by another flow is read again
            if (previous != null && previous.CreatedInHeight != coin.CreatedInHeight)
            {
                if (newHeights != null) newHeights.Add(coin);
                else NoteCoinHeights(new[] { coin }, d);
            }

            long unspent = 0, pinned = 0, unbacked = 0;
            if (previous != null)
            {
                if (previous.Status == VaultCoinStatus.Unspent) unspent -= previous.ValueSats;
                else if (previous.Status == VaultCoinStatus.Pinned) pinned -= previous.ValueSats;
                if (previous.BacksNothing && previous.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned) unbacked -= previous.ValueSats;
            }
            if (coin.Status == VaultCoinStatus.Unspent) unspent += coin.ValueSats;
            else if (coin.Status == VaultCoinStatus.Pinned) pinned += coin.ValueSats;
            if (coin.BacksNothing && coin.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned) unbacked += coin.ValueSats;
            if (unspent != 0 || pinned != 0 || unbacked != 0)
            {
                var total = Total(coin.SmartContractUID, d);
                total.UnspentSats += unspent;
                total.PinnedSats += pinned;
                total.UnbackedSats += unbacked;
                total.LastModifiedHeight = StateWriteContext.WriteHeight;
                NoteWritten(pinsOnly);
                d.GetCollection<VaultDepositTotalRow>(Totals).Upsert(total);
                NoteWritten(pinsOnly); // and after: a figure read meanwhile by another flow is read again
                VaultFigureReads.TransferInputsChanged(d, coin.SmartContractUID);
            }
            if (coin.HoldersToClose != previous?.HoldersToClose)
            {
                Interlocked.Increment(ref _placesToCloseWrites);
                VaultFigureReads.PayoutRowsChanged(d, coin.SmartContractUID);
            }
            _coinsTogether?.Wrote(coin, previous, holdersOnly && coin.Status == VaultCoinStatus.Spent);
        }

        /// <summary>
        /// Writes coins of which only the holders changed (a closed withdrawal's, freed), as <see cref="SaveCoin"/> writes each:
        /// the same rows and the same totals, the coins in one write and each vault's totals in one. Written one by one, every
        /// coin wrote its vault's totals again. A coin with more changed than who holds it is written by SaveCoin.
        /// </summary>
        internal static void SaveCoinHolders(IEnumerable<(VaultCoinRow Coin, VaultCoinRow Previous)> changes, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var coins = new List<VaultCoinRow>();
            var moved = new SortedDictionary<string, (long Unspent, long Pinned)>(StringComparer.Ordinal);
            var byKey = new Dictionary<(string Vault, string? Script), KeyCoinRow>();
            foreach (var (coin, previous) in changes)
            {
                if (!PinsOnly(coin, previous, d))
                {
                    SaveCoin(coin, previous, d);
                    continue;
                }
                coin.Outpoint = coin.Outpoint.ToLowerInvariant();
                coin.FreeOf = coin.Status == VaultCoinStatus.Unspent ? coin.SmartContractUID : null;
                coin.LastModifiedHeight = StateWriteContext.WriteHeight;
                GiveBackLocks.CoinWritten(coin, previous);
                CountKeyCoin(byKey, previous, -1);
                CountKeyCoin(byKey, coin, 1);
                coins.Add(coin);
                if (coin.Status == previous.Status || coin.ValueSats == 0) continue; // both held: the totals move only between free and pinned
                var freed = coin.Status == VaultCoinStatus.Unspent ? coin.ValueSats : -coin.ValueSats;
                var (unspent, pinned) = moved.GetValueOrDefault(coin.SmartContractUID);
                moved[coin.SmartContractUID] = (unspent + freed, pinned - freed);
            }
            if (coins.Count == 0) return;
            NoteWritten(keepsHeldCoins: true);
            WithKeyCoins(d, () =>
            {
                d.GetCollection<VaultCoinRow>(Coins).Upsert(coins);
                ApplyKeyCoins(d, byKey);
            });
            foreach (var (vault, by) in moved)
            {
                var total = Total(vault, d);
                total.UnspentSats += by.Unspent;
                total.PinnedSats += by.Pinned;
                total.LastModifiedHeight = StateWriteContext.WriteHeight;
                d.GetCollection<VaultDepositTotalRow>(Totals).Upsert(total);
            }
            NoteWritten(keepsHeldCoins: true); // and after, as for a coin
            foreach (var vault in coins.Select(c => c.SmartContractUID).Distinct()) VaultFigureReads.TransferInputsChanged(d, vault);
        }

        /// <summary>The index on a coin's place among those whose withdrawals are still to be closed (<see cref="VaultCoinRow.HoldersToClose"/>); 0 for every other coin.</summary>
        internal const string PlaceToCloseIndexExpression = "IIF($.HoldersToClose = null, 0, $.HoldersToClose)";
        internal const string PlaceToCloseIndexName = "PlaceToClose";

        /// <summary>The coins whose withdrawals are still to be closed, the first places after <paramref name="after"/> first, at most <paramref name="most"/>.</summary>
        internal static List<VaultCoinRow> CoinsToClose(int most, LiteDatabase? db = null, long after = 0) =>
            (db ?? Db).GetCollection<VaultCoinRow>(Coins).Query().Where(DbQuery.Between(PlaceToCloseIndexExpression, after + 1, long.MaxValue))
                .OrderBy(BsonExpression.Create(PlaceToCloseIndexExpression)).Limit(most).ToList();

        /// <summary>The last place given to a coin whose withdrawals are still to be closed; null when there is none.</summary>
        internal static long? LastPlaceToClose(LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultCoinRow>(Coins).Query().Where(DbQuery.Between(PlaceToCloseIndexExpression, 1L, long.MaxValue))
                .OrderByDescending(BsonExpression.Create(PlaceToCloseIndexExpression)).Limit(1).ToList().FirstOrDefault()?.HoldersToClose;

        /// <summary>The index on the coins a Bitcoin rewind dropped that are still written down for a withdrawal: 1 for those, 0 for every other coin.</summary>
        internal const string OrphanedHeldIndexExpression = "IIF($.Status = 'Orphaned' AND $.PinnedToRef != null, 1, 0)";
        internal const string OrphanedHeldIndexName = "OrphanedHeld";

        /// <summary>The coins of every vault that a Bitcoin rewind dropped and that are still written down for a withdrawal, by outpoint. Nearly always none.</summary>
        internal static List<VaultCoinRow> OrphanedCoinsHeld(LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultCoinRow>(Coins).Find(DbQuery.EQ(OrphanedHeldIndexExpression, 1))
                .Where(c => c.Status == VaultCoinStatus.Orphaned && c.PinnedToRef != null).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();

        /// <summary>Moves on after every write of a coin's place (<see cref="VaultCoinRow.HoldersToClose"/>). Node-local; never stored.</summary>
        internal static long PlacesToCloseWrites => Interlocked.Read(ref _placesToCloseWrites);
        private static long _placesToCloseWrites;

        /// <summary>
        /// Gives these coins the places from <paramref name="first"/> on, in their order, or takes their places away (null), in one write.
        /// Nothing else of them changes: each is spent, so no total moves, and what the parts it paid give back stays as it was.
        /// </summary>
        internal static void SavePlacesToClose(IReadOnlyList<string> outpoints, long? first, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var stored = CoinsAt(outpoints, d);
            var coins = new List<VaultCoinRow>();
            foreach (var outpoint in outpoints)
            {
                if (!stored.TryGetValue(outpoint, out var coin)) continue;
                coin.HoldersToClose = first + coins.Count;
                coin.LastModifiedHeight = StateWriteContext.WriteHeight;
                coins.Add(coin);
            }
            NoteWritten(keepsHeldCoins: true);
            d.GetCollection<VaultCoinRow>(Coins).Update(coins);
            Interlocked.Increment(ref _placesToCloseWrites);
            foreach (var vault in coins.Select(c => c.SmartContractUID).Distinct()) VaultFigureReads.PayoutRowsChanged(d, vault);
            NoteWritten(keepsHeldCoins: true); // and after, as for a coin
        }

        public static void AddSettledExit(string scUID, long sats, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var total = Total(scUID, d);
            total.SettledExitSats += sats;
            total.LastModifiedHeight = StateWriteContext.WriteHeight;
            NoteWrittenNotOfCoins();
            d.GetCollection<VaultDepositTotalRow>(Totals).Upsert(total);
            NoteWrittenNotOfCoins(); // and after: a figure read meanwhile by another flow is read again
        }

        public static void AddReleaseFee(string scUID, long sats, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var total = Total(scUID, d);
            total.ReleaseFeeSats += sats;
            total.LastModifiedHeight = StateWriteContext.WriteHeight;
            NoteWrittenNotOfCoins();
            d.GetCollection<VaultDepositTotalRow>(Totals).Upsert(total);
            NoteWrittenNotOfCoins(); // and after: a figure read meanwhile by another flow is read again
        }

        public static void AddShareReturn(string scUID, long sats, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var total = Total(scUID, d);
            total.ShareReturnSats += sats;
            total.LastModifiedHeight = StateWriteContext.WriteHeight;
            NotePaymentWrite();
            d.GetCollection<VaultDepositTotalRow>(Totals).Upsert(total);
            NotePaymentWrite(); // and after: a figure read meanwhile by another flow is read again
        }

        public static void AddShareOwed(string scUID, long sats, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var total = Total(scUID, d);
            total.ShareOwedSats += sats;
            total.LastModifiedHeight = StateWriteContext.WriteHeight;
            NotePaymentWrite();
            d.GetCollection<VaultDepositTotalRow>(Totals).Upsert(total);
            NotePaymentWrite(); // and after: a figure read meanwhile by another flow is read again
        }

        /// <summary>Settled rows with a share recorded as owed whose wait is over now that Bitcoin is reported through <paramref name="bitcoinHeight"/>.</summary>
        public static List<VaultWithdrawalRow> ShareReturnsDue(long bitcoinHeight, LiteDatabase? db = null) =>
            // One range on the indexed field: the rows with nothing waiting (0, nearly all of them) are never read.
            bitcoinHeight < 1 ? new List<VaultWithdrawalRow>()
                : (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals)
                    .Find(DbQuery.Between(nameof(VaultWithdrawalRow.ShareReturnDueBitcoinHeight), 1L, bitcoinHeight)).ToList();

        public static void AddSweepFee(string scUID, long sats, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var total = Total(scUID, d);
            total.SweepFeeSats += sats;
            SaveSweepTotal(total, d);
        }

        // A fix moves free coins into the pinned total. Read again after the visit before saving its place.
        internal static void SaveSweepPlace(string vault, SweepPosition? place, LiteDatabase? db)
        {
            var d = db ?? Db;
            var total = Total(vault, d);
            total.SweepPlace = place;
            SaveSweepTotal(total, d);
        }

        private static void SaveSweepTotal(VaultDepositTotalRow total, LiteDatabase d)
        {
            total.LastModifiedHeight = StateWriteContext.WriteHeight;
            NoteWrittenNotOfCoins();
            d.GetCollection<VaultDepositTotalRow>(Totals).Upsert(total);
            NoteWrittenNotOfCoins(); // and after: a figure read meanwhile by another flow is read again
        }

        // ── Signer sets ─────────────────────────────────────────────────────────────────────────────────────

        public static AttestationSignerSetRow? SignerSet(long epoch, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<AttestationSignerSetRow>(SignerSets).FindById(epoch);

        public static void SaveSignerSet(AttestationSignerSetRow row, LiteDatabase? db = null)
        {
            row.Addresses = row.Addresses.Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            (db ?? Db).GetCollection<AttestationSignerSetRow>(SignerSets).Upsert(row);
            BtcReportSignatures.ForgetSignerSets();
        }

        // ── Withdrawals ─────────────────────────────────────────────────────────────────────────────────────

        public static VaultWithdrawalRow? Withdrawal(string? reference, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(reference)) return null;
            Interlocked.Increment(ref _withdrawalReads);
            return (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).FindById(reference);
        }
        private static long _withdrawalReads;
        /// <summary>Tests only: how many withdrawal rows were read, one by one or through the pin index (<see cref="WithdrawalsPinnedBy"/>).</summary>
        internal static long WithdrawalReadsForTests => Interlocked.Read(ref _withdrawalReads);

        public static void SaveWithdrawal(VaultWithdrawalRow row, LiteDatabase? db = null) => SaveWithdrawal(row, db, reasonOnly: false);

        /// <summary>
        /// Moves on with every withdrawal row written, a waiting reason alone included (unlike <see cref="WritesVersion"/>): a list of
        /// rows read while it has not moved is what a read now would give. Node-local; never stored.
        /// </summary>
        public static long WithdrawalWritesVersion => Interlocked.Read(ref _withdrawalWrites);
        private static long _withdrawalWrites;

        /// <summary>
        /// Saves a withdrawal row. <paramref name="reasonOnly"/>: a waiting row saved with nothing changed but why it waits and
        /// the share it would be fixed with, as a retry that could not fix it saves it; no read kept by a retry pass reads a
        /// waiting row, so <see cref="WritesVersion"/> does not move for it.
        /// </summary>
        public static void SaveWithdrawal(VaultWithdrawalRow row, LiteDatabase? db, bool reasonOnly)
        {
            if (row.Pins == null) throw new ArgumentException($"Withdrawal {row.Ref} was read without its transactions; saved, it would lose them."); // WithdrawalsInShort
            Interlocked.Increment(ref _withdrawalWrites);
            var began = Interlocked.Increment(ref _payoutWrites);
            GiveBackLocks.PartWritten(row);
            if (!reasonOnly) BtcWithdrawals.DropNote(row.Ref);
            if (row.State != VaultWithdrawalState.Waiting) (row.HeldSinceVfxHeight, row.WaitsForCoinReads) = (null, null); // held only while waiting (set from Globals.WithdrawalMatchBudgetHeight)
            if (row.State != VaultWithdrawalState.Waiting) row.MatchMark = null; // and marked: a row reopened is matched at its vault's next turn
            if (row.State != VaultWithdrawalState.Waiting) row.TurnKey = null; // and out of the turns
            BtcWithdrawals.RowSaved(row);
            // No figure of a vault's held coins reads a withdrawal row (HeldCoinsVersion).
            if (!(reasonOnly && row.State == VaultWithdrawalState.Waiting)) NoteWithdrawalWrite(row.Ref);
            // What is noted of its coins goes when it is no longer fixed on them, and is noted again when it is again.
            if (row.CoinSats != null && (row.State != VaultWithdrawalState.Pinned || row.CoinSats.Count != row.LiveCoins().Count))
            {
                row.CoinSats = row.CoinHeights = null;
                row.CoinsKeyScriptHex = null;
            }
            if (row.State != VaultWithdrawalState.Held) (row.HeldUntilVfxHeight, row.HeldForTxid, row.CoinsToFree) = (null, null, null); // whatever ended the wait
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            TagFromTheHeight(row);
            var col = (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals);
            var before = VaultFigures.Built(db) ? col.FindById(row.Ref) : null; // what it claimed, for the holder count (VaultClaims)
            var stillWaits = reasonOnly && row.State == VaultWithdrawalState.Waiting; // nothing is kept in short of a waiting row
            var ofVault = stillWaits ? default : KeptFixedRows.Writing(row, db);
            try
            {
                var inStep = !stillWaits && FixedFigures.RowChanges(row.Ref);
                col.Upsert(row);
                if (!stillWaits) KeptFixedRows.Written(ofVault, row, wasFixed: FixedFigures.RowWritten(row, inStep, db), db);
            }
            catch
            {
                KeptFixedRows.Failed(ofVault);
                throw;
            }
            VaultClaims.OnWithdrawalSaved(before, row);
            BtcWithdrawals.NoteRowSaved(row, db); // the open rows a report being applied keeps take it as saved
            var ended = Interlocked.Increment(ref _payoutWrites);
            BtcWithdrawals.PayoutRows.NoteSaved((began, ended), db ?? Db, new[] { row }); // and those the operation keeps
            if (!stillWaits)
            {
                NoteWithdrawalWrite(row.Ref);
                VaultFigureReads.TransferInputsChanged(db ?? Db, row.SmartContractUID);
            }
        }

        /// <summary>
        /// Saves withdrawal rows as <see cref="SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?)"/> of each in turn, in one transaction: committed one
        /// by one, the thousands a single payment may have wait longer took seconds. All of them are saved, or none.
        /// </summary>
        internal static void SaveWithdrawals(IReadOnlyList<VaultWithdrawalRow> rows, LiteDatabase? db)
        {
            var store = db ?? Db;
            var began = rows.Count > 1 && store.BeginTrans();
            try
            {
                foreach (var row in rows) SaveWithdrawal(row, db);
                if (began) store.Commit();
            }
            catch
            {
                if (began)
                {
                    try { store.Rollback(); }
                    finally { KeptFixedRows.RolledBack(); }
                }
                throw;
            }
            if (!began) return;
            // Until now another thread read the rows as they were before: whatever it kept of them is read again.
            Interlocked.Increment(ref _withdrawalWrites);
            var written = Interlocked.Increment(ref _payoutWrites);
            BtcWithdrawals.PayoutRows.NoteSaved((written, written), store, rows);
            NoteWritten(keepsHeldCoins: true);
        }

        /// <summary>
        /// Saves waiting rows with nothing changed but why they wait and the share they would be fixed with, all in one write: the
        /// same rows, stamped with the same height, as <see cref="SaveWithdrawal(VaultWithdrawalRow, LiteDatabase?, bool)"/> of
        /// each with reasonOnly. Neither what a waiting row claims (VaultClaims) nor <see cref="WritesVersion"/> moves for it.
        /// </summary>
        internal static void SaveWaitingReasons(IReadOnlyCollection<VaultWithdrawalRow> rows, LiteDatabase? db)
        {
            Interlocked.Increment(ref _withdrawalWrites);
            var began = Interlocked.Increment(ref _payoutWrites);
            foreach (var row in rows) { row.LastModifiedHeight = StateWriteContext.WriteHeight; TagFromTheHeight(row); }
            BtcWithdrawals.RowsSaved();
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Update(rows);
            BtcWithdrawals.NoteRowsWritten(); // the open rows a report being applied keeps are read again
            var ended = Interlocked.Increment(ref _payoutWrites);
            BtcWithdrawals.PayoutRows.NoteSaved((began, ended), db ?? Db, rows);
        }

        /// <summary>
        /// The index on a withdrawal's vault and state together: "vault|state" for a vault UID of at most 200 characters,
        /// the UID alone for a longer one (LiteDB refuses a key over 1,023 bytes).
        /// </summary>
        internal const string VaultStateIndexExpression = "IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID + '|' + $.State, $.SmartContractUID)";
        internal const string VaultStateIndexName = "VaultState";

        /// <summary>
        /// The vault's withdrawals in one state: the rows whose vault UID equals <paramref name="scUID"/> as the database
        /// compares it. Read through <see cref="VaultStateIndexExpression"/>, so the vault's rows in other states are not
        /// loaded: the rows indexed under the vault and the state, and those indexed under the vault alone (long UIDs),
        /// each checked against the vault and the state. In no particular order, as before: callers that need one sort.
        /// </summary>
        public static List<VaultWithdrawalRow> WithdrawalsOf(string scUID, VaultWithdrawalState state, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var col = d.GetCollection<VaultWithdrawalRow>(Withdrawals);
            if (string.IsNullOrEmpty(scUID)) return col.Find(x => x.SmartContractUID == scUID && x.State == state).ToList();
            var collation = d.Collation;
            // A row without a UID is stored without the field, and never equalled a UID asked for.
            return col.Find(DbQuery.EQ(VaultStateIndexExpression, scUID + "|" + state))
                .Concat(col.Find(DbQuery.EQ(VaultStateIndexExpression, scUID)))
                .Where(x => x.State == state && !string.IsNullOrEmpty(x.SmartContractUID) && collation.Compare(x.SmartContractUID, scUID) == 0)
                .GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First())
                .ToList();
        }

        /// <summary>
        /// The index on a row settled by a transaction the chain never fixed for it: "vault|script"; null for every other row, and for a vault UID over 200 characters. Such a
        /// transaction is marked (<see cref="VaultPin.ByUnfixedPayment"/>) from a height on only; before, it is one written in the block that settled the row, which none the chain fixes is.
        /// Settled again after a Bitcoin reorganisation, the row shows it by its own transactions on other coins, which it gave up then.
        /// </summary>
        internal const string SettledByUnfixedIndexExpression = "IIF($.State = 'Settled' AND (($.Pins[*].ByUnfixedPayment ANY = true) OR ($.Pins[*].PinnedAtVfxHeight ANY = $.ClosedAtVfxHeight) OR ($.Pins[*].Dead ANY = true)) AND LENGTH($.SmartContractUID) <= 200, $.SmartContractUID + '|' + $.DestinationScriptHex, null)";
        internal const string SettledByUnfixedIndexName = "SettledByUnfixed";

        /// <summary>
        /// The vault's withdrawals and exit parts to one address, by its script as the rows spell it, that a transaction the chain never fixed for them settled.
        /// Only a rewind makes them, so there are few; read through <see cref="SettledByUnfixedIndexExpression"/>, none of the vault's other settled rows, which are kept for good, are loaded.
        /// </summary>
        public static List<VaultWithdrawalRow> SettledByUnfixedTo(string scUID, string scriptHex, LiteDatabase? db = null)
        {
            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(scriptHex)) return new List<VaultWithdrawalRow>();
            var d = db ?? Db;
            var rows = scUID.Length > 200 ? WithdrawalsOf(scUID, VaultWithdrawalState.Settled, db)
                : d.GetCollection<VaultWithdrawalRow>(Withdrawals).Find(DbQuery.EQ(SettledByUnfixedIndexExpression, scUID + "|" + scriptHex)).ToList();
            return rows.Where(x => x.State == VaultWithdrawalState.Settled && x.Pins.Any(p => p.Txid == x.SettledTxid ? p.ByUnfixedPayment == true || p.PinnedAtVfxHeight == x.ClosedAtVfxHeight : p.Dead) && d.Collation.Compare(x.SmartContractUID, scUID) == 0
                && x.DestinationScriptHex == scriptHex).ToList();
        }

        /// <summary>
        /// The index on a withdrawal whose share is still owed back (<see cref="VaultWithdrawalRow.ShareReturnDueBitcoinHeight"/>
        /// above 0): its vault UID when that is at most 200 characters, '|long' for a longer one; every row with nothing
        /// owed under '|none'. A vault's owed shares are then read without stepping through every other row.
        /// </summary>
        internal const string OwedShareIndexExpression = "IIF($.ShareReturnDueBitcoinHeight > 0, IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long'), '|none')";
        internal const string OwedShareIndexName = "OwedShareVault";

        /// <summary>
        /// The vault's settled withdrawals whose share is still owed back (recorded, not yet paid back). Read through
        /// <see cref="OwedShareIndexExpression"/>: the rows keyed under the vault, and those of a UID too long to key, each
        /// checked against the vault. Rows with nothing owed (nearly all of them) and other vaults' owed rows are never
        /// loaded. A UID asked for that the index does not key (empty, or over 200 characters) is read as before.
        /// </summary>
        public static List<VaultWithdrawalRow> SharesStillOwed(string scUID, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var collation = d.Collation;
            var col = d.GetCollection<VaultWithdrawalRow>(Withdrawals);
            var candidates = string.IsNullOrEmpty(scUID) || scUID.Length > 200
                ? col.Find(DbQuery.GT(nameof(VaultWithdrawalRow.ShareReturnDueBitcoinHeight), 0L))
                : col.Find(DbQuery.EQ(OwedShareIndexExpression, scUID)).Concat(col.Find(DbQuery.EQ(OwedShareIndexExpression, "|long")));
            return candidates
                .GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First())
                .Where(x => StillOwesAShare(x)
                    && (string.IsNullOrEmpty(scUID) ? string.IsNullOrEmpty(x.SmartContractUID) : !string.IsNullOrEmpty(x.SmartContractUID) && collation.Compare(x.SmartContractUID, scUID) == 0))
                .ToList();
        }

        /// <summary>Whether a settled withdrawal's share of its vault's shortfall is recorded as owed back and not yet paid back.</summary>
        internal static bool StillOwesAShare(VaultWithdrawalRow row) =>
            row.ShareReturnDueBitcoinHeight > 0 && row.State == VaultWithdrawalState.Settled && row.ShareReturnSats > 0 && row.ShareReturnedAtVfxHeight == 0;

        /// <summary>
        /// The index on whether a withdrawal waits because its block's coin-read budget held it back
        /// (BtcWithdrawals.PinBudgetWaitingReason): 'held' for those, '' for every other row. A short key whatever the reason says.
        /// </summary>
        internal const string PinBudgetHeldIndexExpression = "IIF($.WaitingReason = '" + BtcWithdrawals.PinBudgetWaitingReason + "', 'held', '')";
        internal const string PinBudgetHeldIndexName = "PinBudgetHeld";

        /// <summary>
        /// The waiting withdrawals the coin-read budget held back, read through <see cref="PinBudgetHeldIndexExpression"/>:
        /// no other row is loaded. The same rows whether or not this node's index exists.
        /// </summary>
        /// <summary>Tests only: how many times the rows held back by the budget were read.</summary>
        internal static long HeldReadsForTests => Interlocked.Read(ref _heldReads);
        private static long _heldReads;

        public static List<VaultWithdrawalRow> WithdrawalsHeldByPinBudget(LiteDatabase? db = null)
        {
            Interlocked.Increment(ref _heldReads);
            return HeldByPinBudget(db);
        }

        /// <summary>
        /// The index on a held row's place in the order the held rows are tried in from Globals.WithdrawalMatchBudgetHeight: since when it is
        /// held (0 for one held before the height, which wrote no height), when it was asked for, its tag (a whole key, <see cref="InKeyOrder"/>);
        /// '' for every other row.
        /// </summary>
        internal const string HeldOrderIndexExpression = "IIF($.State = 'Waiting' AND $.WaitingReason = '" + BtcWithdrawals.PinBudgetWaitingReason
            + "', FORMAT(IIF($.HeldSinceVfxHeight = null, 0, $.HeldSinceVfxHeight), 'D19') + '|' + FORMAT($.RequestVfxHeight, 'D19') + '|' + " + TagEndExpression + ", '')";
        internal const string HeldOrderIndexName = "HeldOrderTag";

        /// <summary>
        /// The index on a held row's vault and since when it is held: the vault UID (at most 200 characters, '|long' for a longer one), then
        /// that height as 19 digits, then its tag (a whole key, <see cref="InKeyOrder"/>); '' for every other row. Whether a vault has a row held
        /// since an earlier block is one look-up.
        /// </summary>
        internal const string HeldVaultIndexExpression = "IIF($.State = 'Waiting' AND $.WaitingReason = '" + BtcWithdrawals.PinBudgetWaitingReason
            + "', IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long') + '|' + FORMAT(IIF($.HeldSinceVfxHeight = null, 0, $.HeldSinceVfxHeight), 'D19') + '|' + "
            + TagEndExpression + ", '')";
        internal const string HeldVaultIndexName = "HeldVaultTag";

        /// <summary>
        /// One row per held vault for a block's draw when the age page is incomplete. Seek past
        /// each vault's entire range. The number of seeks is independent of the rows in that range.
        /// </summary>
        internal static IEnumerable<VaultWithdrawalRow> FirstHeldRowsByVault(int most, LiteDatabase? db)
        {
            var store = db ?? Db;
            var col = store.GetCollection<VaultWithdrawalRow>(Withdrawals);
            var order = BsonExpression.Create(HeldVaultIndexExpression);
            var after = "";
            for (var i = 0; i < most; i++)
            {
                var first = col.Query().Where(DbQuery.GT(HeldVaultIndexExpression, after)).OrderBy(order).FirstOrDefault();
                if (first == null) yield break;
                var key = VaultKeyOf(first.SmartContractUID);
                // Older rows can have no tag. Break a tie on the stored key by ordinal UID,
                // including equivalent spellings and the shared prefix of long names.
                if (first.OrderTag == null)
                {
                    var at = key + "|" + D19(first.HeldSinceVfxHeight ?? 0) + "|0";
                    first = col.Find(DbQuery.EQ(HeldVaultIndexExpression, at))
                        .OrderBy(r => r.SmartContractUID, StringComparer.Ordinal).ThenBy(r => r.Ref, StringComparer.Ordinal).First();
                }
                yield return first;
                after = AboveAll(key + "|" + D19(long.MaxValue));
            }
        }

        /// <summary>Tests only: how many held rows were read in order (<see cref="HeldInOrder"/>).</summary>
        internal static long HeldRowsReadForTests => Interlocked.Read(ref _heldRowsRead);
        private static long _heldRowsRead;

        /// <summary>
        /// The first <paramref name="most"/> held rows in the order they are tried in (held since, asked at, ref), read through
        /// <see cref="HeldOrderIndexExpression"/>: no other held row is loaded. The same rows whether or not this node's index exists.
        /// </summary>
        internal static List<VaultWithdrawalRow> HeldInOrder(int most, LiteDatabase? db = null) => HeldInOrderAfter(null, most, db).Rows;

        /// <summary>The held rows in order after the key <paramref name="after"/> (<see cref="InKeyOrder"/>), at most <paramref name="most"/>; whether the end was reached.</summary>
        internal static (List<VaultWithdrawalRow> Rows, bool End) HeldInOrderAfter(string? after, int most, LiteDatabase? db = null) =>
            HeldPage(InKeyOrder((db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals), HeldOrderIndexExpression, after == null ? "0" : IndexKeyAt(after, 2),
                AboveAll(D19(long.MaxValue) + "|" + D19(long.MaxValue)), HeldOrderKeys, after, () => Interlocked.Increment(ref _heldRowsRead)), most);

        /// <summary>A held row's key in the held rows' order, as the index holds it and as this node orders it (<see cref="InKeyOrder"/>); null for any other row.</summary>
        private static (string Index, string Order)? HeldOrderKeys(VaultWithdrawalRow x) =>
            x.State == VaultWithdrawalState.Waiting && x.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason
                ? Keys($"{D19(x.HeldSinceVfxHeight ?? 0)}|{D19(x.RequestVfxHeight)}", x.OrderTag, x.Ref) : null;

        internal static string? HeldOrderKey(VaultWithdrawalRow x) => HeldOrderKeys(x)?.Order;

        /// <summary>
        /// Whether the vault <paramref name="scUID"/> (as stored on its rows) has a row the budget holds since before <paramref name="vfxHeight"/>,
        /// read through <see cref="HeldVaultIndexExpression"/>.
        /// </summary>
        internal static bool HasRowHeldBefore(string scUID, long vfxHeight, LiteDatabase? db = null)
        {
            var col = (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals);
            var key = scUID.Length <= 200 ? scUID : "|long";
            return col.Find(DbQuery.Between(HeldVaultIndexExpression, key + "|" + D19(0), AboveAll(key + "|" + D19(vfxHeight - 1))))
                .Any(x => x.State == VaultWithdrawalState.Waiting && string.Equals(x.SmartContractUID, scUID, StringComparison.Ordinal)
                    && BtcWithdrawals.HeldSince(x) is { } since && since < vfxHeight);
        }

        /// <summary>
        /// The index on a waiting row's place in the order a 30th block's retry tries waiting rows in from Globals.WithdrawalMatchBudgetHeight
        /// (BtcWithdrawals.ExitsFirst over BtcWithdrawals.InTurn): exit parts first, then the higher fee rate, the earlier request, the ref;
        /// '' for every row not waiting.
        /// </summary>
        internal const string RetryOrderIndexExpression = "IIF($.State = 'Waiting', IIF($.IsBridgeExit = true, '0', '1') + '|' + FORMAT(1000000000000000 - $.FeeRate, 'D19')"
            + " + '|' + FORMAT($.RequestVfxHeight, 'D19') + '|' + " + TagEndExpression + ", '')";
        internal const string RetryOrderIndexName = "RetryOrderTag";

        // A Bitcoin report retries one vault at a time, in fee order without putting exit parts first.
        private const string ReportRetryExpression = "IIF($.State = 'Waiting', " + VaultKeyExpression
            + " + '|' + FORMAT(1000000000000000 - $.FeeRate, 'D19') + '|' + FORMAT($.RequestVfxHeight, 'D19') + '|' + " + TagEndExpression + ", '')";

        internal static List<(VaultWithdrawalRow Row, string Order)> ReportRetryPage(string vault, string? after, int most, LiteDatabase? db)
        {
            var d = db ?? Db;
            var prefix = VaultKeyOf(vault) + "|";
            var from = prefix + (after == null ? D19(0) : IndexKeyAt(after, 2));
            var to = AboveAll(prefix + D19(long.MaxValue) + "|" + D19(long.MaxValue));
            (string Index, string Order)? Place(VaultWithdrawalRow row) =>
                row.State == VaultWithdrawalState.Waiting && d.Collation.Compare(row.SmartContractUID, vault) == 0
                ? Keys(D19(1_000_000_000_000_000 - row.FeeRate) + "|" + D19(row.RequestVfxHeight), row.OrderTag, row.Ref) : null;
            var rows = new List<(VaultWithdrawalRow Row, string Order)>();
            // As in the periodic retry, a tie from below the height has no tags. The store gives the tie in
            // one group, ordered here by ref. Finish that group so the next page does not sort it all again.
            string? tied = null;
            foreach (var row in InKeyOrder(d.GetCollection<VaultWithdrawalRow>(Withdrawals), ReportRetryExpression, from, to,
                         Place, after, () => Interlocked.Increment(ref _waitingRowsRead)))
            {
                var place = Place(row)!.Value;
                if (tied != null && tied != place.Index) break;
                rows.Add((row, place.Order));
                if (rows.Count < most) continue;
                if (row.OrderTag != null) break;
                tied = place.Index;
            }
            return rows;
        }

        /// <summary>Tests only: how many waiting rows were read in the retry's order (<see cref="WaitingInRetryOrder"/>).</summary>
        internal static long WaitingRowsReadForTests => Interlocked.Read(ref _waitingRowsRead);
        private static long _waitingRowsRead;

        /// <summary>
        /// The first <paramref name="most"/> waiting rows in the order a 30th block's retry tries them in, read through
        /// <see cref="RetryOrderIndexExpression"/>: no other waiting row is loaded.
        /// </summary>
        internal static List<VaultWithdrawalRow> WaitingInRetryOrder(int most, LiteDatabase? db = null) => WaitingInRetryOrderAfter(null, most, _ => true, most, db).Rows;

        /// <summary>
        /// The waiting rows in the retry's order after the key <paramref name="after"/> (<see cref="InKeyOrder"/>): at most <paramref name="most"/>
        /// that <paramref name="take"/> accepts, no more than <paramref name="mostRead"/> given; whether the end was reached.
        /// </summary>
        internal static (List<VaultWithdrawalRow> Rows, bool End) WaitingInRetryOrderAfter(string? after, int most, Func<VaultWithdrawalRow, bool> take, int mostRead, LiteDatabase? db = null)
        {
            // The decision can ask the store about a payment. Close the page
            // before calling it. Only the rows considered advance the pass.
            var col = (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals);
            var given = new List<VaultWithdrawalRow>();
            var accepted = 0;
            while (given.Count < mostRead && accepted < most)
            {
                var size = Math.Min(most, mostRead - given.Count);
                var page = InKeyOrder(col, RetryOrderIndexExpression, after == null ? "0" : IndexKeyAt(after, 3),
                    AboveAll("1|" + D19(long.MaxValue) + "|" + D19(long.MaxValue)), RetryOrderKeys, after,
                    () => Interlocked.Increment(ref _waitingRowsRead)).Take(size).ToList();
                foreach (var row in page)
                {
                    given.Add(row);
                    if (take(row) && ++accepted == most) return (given, false);
                }
                if (page.Count < size) return (given, true);
                after = RetryOrderKey(page[^1]);
            }
            return (given, false);
        }

        private static (string Index, string Order)? RetryOrderKeys(VaultWithdrawalRow x) => x.State == VaultWithdrawalState.Waiting
            ? Keys($"{(x.IsBridgeExit ? "0" : "1")}|{D19(1_000_000_000_000_000 - x.FeeRate)}|{D19(x.RequestVfxHeight)}", x.OrderTag, x.Ref) : null;

        internal static string? RetryOrderKey(VaultWithdrawalRow x) => RetryOrderKeys(x)?.Order;

        private const string VaultKeyExpression = "IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long')";
        private static string VaultKeyOf(string scUID) => scUID.Length <= 200 ? scUID : "|long";
        private static string D19(long n) => Math.Max(0, n).ToString("D19", System.Globalization.CultureInfo.InvariantCulture);

        // ── Whole order keys ─────────────────────────────────────────────────────────────────────────────────────────────────
        //
        // An order a consensus step reads only the start of must be the same on every node. The store gives rows of equal keys in the order
        // it holds them, which a snapshot restore, a rollback or a rebuilt index changes; and it orders text by the language of the machine
        // it was made on (punctuation, letters and pairs of letters sort differently between them). So each such key is whole, one row's
        // alone, and after its vault (where it has one) made of digits and '|' at the same places in every key: fixed-width numbers, then
        // '1' and the row's tag, forty digits of a hash of its ref (a payment's: of its id). Every node orders those as their characters do.
        // A row last written below Globals.WithdrawalMatchBudgetHeight has no tag: its key ends in '0', shared by every such row with the
        // same numbers. Those few are read together and ordered by their refs here (InKeyOrder); no row gets such a key from the height on,
        // so no such group grows.

        /// <summary>Forty digits of the SHA-256 of a ref or id (its first sixteen bytes as two numbers of twenty digits): its place among equal keys.</summary>
        public static string OrderTagOf(string id)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id));
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(0, 8)).ToString("D20", System.Globalization.CultureInfo.InvariantCulture)
                + System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash.AsSpan(8, 8)).ToString("D20", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static void TagFromTheHeight(VaultWithdrawalRow row)
        {
            if (row.LastModifiedHeight >= Globals.WithdrawalMatchBudgetHeight) row.OrderTag ??= OrderTagOf(row.Ref);
            // Whatever wrote it: it has a place among the shares owed back while one of its own is, and none otherwise.
            if (row.LastModifiedHeight >= Globals.WithdrawalWorkInTurnsHeight) row.ShareTurnKey = StillOwesAShare(row) ? ShareTurnKeyOf(row) : null;
            row.CoinTurnKey = row.WaitsForCoinReads == true && BtcWithdrawals.HeldSince(row) != null ? CoinTurnKeyOf(row) : null; // the mark is set from its height only
        }

        /// <summary>The end of a whole key in an index: '1' and the tag, or '0' for a row with none.</summary>
        private const string TagEndExpression = "IIF($.OrderTag = null, '0', '1' + $.OrderTag)";

        /// <summary>
        /// A row's key after <paramref name="numbers"/> as the index holds it ('1' and its tag, or '0') and as this node orders it (the same,
        /// or '0|' and its ref for a row with no tag, among the others with none).
        /// </summary>
        private static (string Index, string Order) Keys(string numbers, string? tag, string id) =>
            tag != null ? (numbers + "|1" + tag, numbers + "|1" + tag) : (numbers + "|0", numbers + "|0|" + id);

        /// <summary>The index's key of an order key whose first <paramref name="fields"/> fields are fixed-width numbers: '0|' and a ref is '0'.</summary>
        private static string IndexKeyAt(string order, int fields)
        {
            var at = -1;
            for (var f = 0; f < fields; f++) at = order.IndexOf('|', at + 1);
            return at >= 0 && order.Length > at + 1 && order[at + 1] == '0' ? order[..(at + 2)] : order;
        }

        /// <summary>A key above every whole key that begins with <paramref name="numbers"/>: a digit above '0' and '1' after them.</summary>
        private static string AboveAll(string numbers) => numbers + "|2";

        /// <summary>
        /// The rows of a whole-key index from <paramref name="from"/> to <paramref name="to"/> (keys as the index holds them, after a vault's
        /// where the index has one), in this node's order (<paramref name="keysOf"/>; null for a row not in it), those at or before
        /// <paramref name="after"/> passed over. The store's order is followed: for whole keys it is this one on every node. A row with no
        /// tag is read with its contiguous group of equal index keys, then ordered here by reference.
        /// Every row read from the store is counted (<paramref name="read"/>), as many times as it is read.
        /// </summary>
        private static IEnumerable<T> InKeyOrder<T>(ILiteCollection<T> col, string expression, string from, string to, Func<T, (string Index, string Order)?> keysOf,
            string? after, Action read)
        {
            string? group = null;
            var tied = new List<(T Row, string Order)>();
            foreach (var x in col.Query().Where(DbQuery.Between(expression, from, to)).OrderBy(BsonExpression.Create(expression)).ToEnumerable())
            {
                read();
                if (keysOf(x) is not { } keys) continue;
                if (tied.Count > 0 && keys.Index != group)
                {
                    foreach (var t in tied.OrderBy(t => t.Order, StringComparer.Ordinal)) yield return t.Row;
                    tied.Clear();
                }
                if (after != null && string.CompareOrdinal(keys.Order, after) <= 0) continue;
                if (keys.Index == keys.Order) yield return x;
                else
                {
                    group = keys.Index;
                    tied.Add((x, keys.Order));
                }
            }
            foreach (var t in tied.OrderBy(t => t.Order, StringComparer.Ordinal)) yield return t.Row;
        }

        private static (List<VaultWithdrawalRow> Rows, bool End) HeldPage(IEnumerable<VaultWithdrawalRow> rows, int most)
        {
            var page = rows.Take(most).ToList();
            return (page, page.Count < most);
        }

        /// <summary>The index on a row's place in the large vaults' turns (<see cref="VaultWithdrawalRow.TurnKey"/>); '' for every other row.</summary>
        internal const string TurnIndexExpression = "IIF($.TurnKey = null, '', $.TurnKey)";
        internal const string TurnIndexName = "Turn";
        /// <summary>The same by vault: whether a vault has a row in the turns is one look-up.</summary>
        internal const string TurnVaultIndexExpression = "IIF($.TurnKey = null, '', " + VaultKeyExpression + ")";
        internal const string TurnVaultIndexName = "TurnVault";
        /// <summary>The index on the rows of a vault's pass (<see cref="MatchMark.Pass"/>): the vault UID; '' for every other row.</summary>
        internal const string PassIndexExpression = "IIF($.MatchMark.Pass > 0, " + VaultKeyExpression + ", '')";
        internal const string PassIndexName = "VaultPass";

        /// <summary>
        /// The first waiting rows in the turns, in their order (<see cref="TurnIndexExpression"/>: whole keys, the height and '1' and the row's
        /// tag, <see cref="InKeyOrder"/>), at most <paramref name="most"/>.
        /// </summary>
        internal static List<VaultWithdrawalRow> FirstInTurns(int most, LiteDatabase? db = null) =>
            InKeyOrder((db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals), TurnIndexExpression, "0", AboveAll(D19(long.MaxValue)),
                x => x.TurnKey is { } key ? (key, key) : null, null, () => { }).Where(x => x.State == VaultWithdrawalState.Waiting).Take(most).ToList();

        /// <summary>A row's place in the turns from <paramref name="height"/>: that height as 19 digits, then '1' and its tag (a whole key).</summary>
        internal static string TurnKeyOf(long height, VaultWithdrawalRow row) => D19(height) + "|1" + (row.OrderTag ?? OrderTagOf(row.Ref));

        /// <summary>The index on a row's place among the shares owed back (<see cref="VaultWithdrawalRow.ShareTurnKey"/>); '' for every other row.</summary>
        internal const string ShareTurnIndexExpression = "IIF($.ShareTurnKey = null, '', $.ShareTurnKey)";
        internal const string ShareTurnIndexName = "ShareTurn";
        /// <summary>
        /// The index on the rows whose share is owed back (<see cref="StillOwesAShare"/>) since before Globals.WithdrawalWorkInTurnsHeight and that
        /// have no place yet: the Bitcoin height it is due at, then the row's tag; '' for every other row.
        /// </summary>
        internal const string ShareWithNoPlaceIndexExpression = "IIF($.ShareReturnDueBitcoinHeight > 0 AND $.ShareReturnSats > 0 AND $.ShareReturnedAtVfxHeight = 0 AND $.State = 'Settled' AND $.ShareTurnKey = null, "
            + "FORMAT($.ShareReturnDueBitcoinHeight, 'D19') + '|' + " + TagEndExpression + ", '')";
        internal const string ShareWithNoPlaceIndexName = "ShareWithNoPlace";

        /// <summary>A row's place among the shares owed back: vault by vault (the tag of its UID), in each the one due first, then by the rows' tags.</summary>
        internal static string ShareTurnKeyOf(VaultWithdrawalRow row) =>
            OrderTagOf(row.SmartContractUID) + "|" + D19(row.ShareReturnDueBitcoinHeight) + "|1" + (row.OrderTag ?? OrderTagOf(row.Ref));

        /// <summary>The place after every share owed by the vault of <paramref name="key"/> (<see cref="ShareTurnKeyOf"/>), and before the next vault's first.</summary>
        internal static string AfterItsVaultsShares(string key) => AboveAll(key[..key.IndexOf('|')]);

        /// <summary>The index on a held row's place in the round of the vaults that wait for coin reads (<see cref="VaultWithdrawalRow.CoinTurnKey"/>); '' for every other row.</summary>
        internal const string CoinTurnIndexExpression = "IIF($.CoinTurnKey = null, '', $.CoinTurnKey)";
        internal const string CoinTurnIndexName = "CoinTurn";

        internal static string CoinTurnKeyOf(VaultWithdrawalRow row) =>
            RoundOf(row.IsBridgeExit) + OrderTagOf(row.SmartContractUID) + "|" + D19(row.HeldSinceVfxHeight ?? 0) + "|1" + (row.OrderTag ?? OrderTagOf(row.Ref));

        /// <summary>What the keys of a round begin with before the vault's tag, itself 0 or 1 first: the exits' round is apart from the requests'.</summary>
        private static string RoundOf(bool exits) => exits ? "2" : "";

        /// <summary>
        /// The next vaults with requests (or, with <paramref name="exits"/>, with exits' parts) held for coin reads, from the one after the tag
        /// <paramref name="after"/> on and round to it, each once, at most <paramref name="most"/>: each one's tag, and of its
        /// <paramref name="looked"/> such rows held longest the first that <paramref name="take"/> accepts. Tags are digits alone, which every
        /// node's store orders alike; the UIDs are not: a creator chooses their length, and where ':' comes among digits is up to the machine.
        /// Each is looked up when it is asked for: a caller that stops reads no further.
        /// </summary>
        internal static IEnumerable<(string Tag, VaultWithdrawalRow? Row)> CoinTurns(bool exits, string? after, int most, int looked, Func<VaultWithdrawalRow, bool> take, LiteDatabase? db)
        {
            var col = (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals);
            IEnumerable<VaultWithdrawalRow> Rows(string from, string to) =>
                InKeyOrder(col, CoinTurnIndexExpression, from, to, x => x.CoinTurnKey is { } key ? (key, key) : null, null, () => { });
            var turns = 0;
            var round = RoundOf(exits);
            var (from, to) = (round + (after == null ? "0" : AboveAll(after)), round + "2"); // a tag begins with 0 or 1
            var wrapped = after == null;
            while (turns < most)
            {
                if (Rows(from, to).FirstOrDefault() is not { } first)
                {
                    if (wrapped) break;
                    (from, to, wrapped) = (round + "0", round + AboveAll(after!), true);
                    continue;
                }
                var tag = OrderTagOf(first.SmartContractUID);
                turns++;
                yield return (tag, Rows(round + tag, round + AboveAll(tag)).Take(looked).FirstOrDefault(take));
                from = round + AboveAll(tag);
            }
        }

        /// <summary>The next shares owed back after the place <paramref name="after"/> (null: from the first), at most <paramref name="most"/>.</summary>
        internal static List<VaultWithdrawalRow> SharesInTurn(string? after, int most, LiteDatabase? db = null) =>
            InKeyOrder((db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals), ShareTurnIndexExpression, after ?? "0", "2", // a tag begins with 0 or 1
                x => x.ShareTurnKey is { } key ? (key, key) : null, after, () => Interlocked.Increment(ref _sharesRead)).Take(most).ToList();

        /// <summary>The first shares owed back that have no place yet, at most <paramref name="most"/>, the same on every node.</summary>
        internal static List<VaultWithdrawalRow> SharesWithNoPlace(int most, LiteDatabase? db = null) =>
            InKeyOrder((db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals), ShareWithNoPlaceIndexExpression, "0", AboveAll(D19(long.MaxValue)),
                x => x.ShareTurnKey == null && StillOwesAShare(x) ? Keys(D19(x.ShareReturnDueBitcoinHeight), x.OrderTag, x.Ref) : null, null, () => { }).Take(most).ToList();

        /// <summary>Tests only: how many rows were read in the shares' order (<see cref="SharesInTurn"/>).</summary>
        internal static long SharesReadForTests => Interlocked.Read(ref _sharesRead);
        private static long _sharesRead;

        /// <summary>Whether the vault (as stored on its rows) has a row in the turns.</summary>
        internal static bool HasRowInTurns(string scUID, LiteDatabase? db = null)
        {
            TurnLookupsForTests++;
            return (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(DbQuery.EQ(TurnVaultIndexExpression, VaultKeyOf(scUID)))
                .Any(x => x.TurnKey != null && string.Equals(x.SmartContractUID, scUID, StringComparison.Ordinal));
        }

        internal static long TurnLookupsForTests;

        /// <summary>The rows of the vault's pass, by ref (at most a pass's rows).</summary>
        internal static List<VaultWithdrawalRow> PassRowsOf(string scUID, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(DbQuery.EQ(PassIndexExpression, VaultKeyOf(scUID)))
                .Where(x => x.MatchMark is { Pass: > 0 } && x.State == VaultWithdrawalState.Waiting && string.Equals(x.SmartContractUID, scUID, StringComparison.Ordinal))
                .GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First()).OrderBy(x => x.Ref, StringComparer.Ordinal).ToList();

        /// <summary>
        /// The vault's oldest held rows by since when they are held, then their tags (<see cref="HeldVaultIndexExpression"/>, whole keys:
        /// <see cref="InKeyOrder"/>), at most <paramref name="most"/> that <paramref name="take"/> accepts, no more than <paramref name="mostRead"/>
        /// of the index's rows under the vault's key gone through (the same rows on every node).
        /// </summary>
        internal static List<VaultWithdrawalRow> OldestHeldOf(string scUID, int most, Func<VaultWithdrawalRow, bool> take, LiteDatabase? db = null, int mostRead = int.MaxValue)
        {
            var key = VaultKeyOf(scUID);
            (string Index, string Order)? KeysOf(VaultWithdrawalRow x) =>
                x.State == VaultWithdrawalState.Waiting && x.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason ? Keys(D19(x.HeldSinceVfxHeight ?? 0), x.OrderTag, x.Ref) : null;
            var found = new List<VaultWithdrawalRow>();
            var gone = 0;
            foreach (var x in InKeyOrder((db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals), HeldVaultIndexExpression, key + "|" + D19(0), AboveAll(key + "|" + D19(long.MaxValue)),
                         KeysOf, null, () => { }))
            {
                if (++gone > mostRead) break;
                if (!string.Equals(x.SmartContractUID, scUID, StringComparison.Ordinal) || !take(x)) continue;
                found.Add(x);
                if (found.Count >= most) break;
            }
            return found;
        }

        private static List<VaultWithdrawalRow> HeldByPinBudget(LiteDatabase? db) =>
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(DbQuery.EQ(PinBudgetHeldIndexExpression, "held"))
                .Where(x => x.State == VaultWithdrawalState.Waiting && x.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason)
                .GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First())
                .ToList();

        /// <summary>
        /// The index on the withdrawals fixed on coins whose values are not on their rows (<see cref="VaultWithdrawalRow.CoinSats"/>):
        /// the block each was requested in, -1 for every other row.
        /// </summary>
        internal const string CoinsToNoteIndexExpression = "IIF($.State = 'Pinned' AND $.CoinSats = null, $.RequestVfxHeight, -1)";
        internal const string CoinsToNoteIndexName = "CoinsToNote";

        /// <summary>
        /// The first <paramref name="most"/> or more of the fixed withdrawals, exit parts and sweeps whose coins' values are not on their
        /// rows, the oldest first, then by reference: read in that order through <see cref="CoinsToNoteIndexExpression"/>, all
        /// that were requested in the block of the last one with it, and no others. The same rows whether or not this node's index exists.
        /// </summary>
        internal static List<VaultWithdrawalRow> WithdrawalsWithCoinsToNote(int most, LiteDatabase? db = null)
        {
            var col = (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals);
            var due = col.Query().Where(DbQuery.GTE(CoinsToNoteIndexExpression, 0L)).OrderBy(BsonExpression.Create(CoinsToNoteIndexExpression)).Limit(most).ToList();
            if (due.Count == most) due.AddRange(col.Find(DbQuery.EQ(CoinsToNoteIndexExpression, due[^1].RequestVfxHeight)));
            return due.Where(x => x.State == VaultWithdrawalState.Pinned && x.CoinSats == null)
                .GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First())
                .OrderBy(x => x.RequestVfxHeight).ThenBy(x => x.Ref, StringComparer.Ordinal).ToList();
        }

        /// <summary>The index on every transaction id among a withdrawal's pins (one key per pin).</summary>
        internal const string PinTxidIndexExpression = "$.Pins[*].Txid";
        internal const string PinTxidIndexName = "PinTxid";

        /// <summary>
        /// The withdrawals of the vault <paramref name="scUID"/> (as the database compares it) with a pin of
        /// <paramref name="txid"/>, whatever their state. Read through <see cref="PinTxidIndexExpression"/>: rows without such
        /// a pin, the vault's or any other's, are never loaded.
        /// </summary>
        public static List<VaultWithdrawalRow> WithdrawalsPinnedBy(string scUID, string txid, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var collation = d.Collation;
            var found = d.GetCollection<VaultWithdrawalRow>(Withdrawals)
                .Find(BsonExpression.Create(PinTxidIndexExpression + " ANY = @0", new BsonValue(txid)))
                .Where(x => x.Pins.Any(p => p.Txid == txid)
                    && (string.IsNullOrEmpty(scUID) ? string.IsNullOrEmpty(x.SmartContractUID) && scUID == x.SmartContractUID
                        : !string.IsNullOrEmpty(x.SmartContractUID) && collation.Compare(x.SmartContractUID, scUID) == 0))
                .GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First())
                .ToList();
            Interlocked.Add(ref _withdrawalReads, found.Count);
            return found;
        }

        /// <summary>
        /// The coins a Bitcoin transaction spends, of whichever vault: as a withdrawal, exit part or sweep there has it, or as it was kept with none that did.
        /// None for a transaction of nobody's vault.
        /// </summary>
        internal static List<string> InputsOf(string txid, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var rows = d.GetCollection<VaultWithdrawalRow>(Withdrawals).Find(DbQuery.AnyEQ(PinTxidIndexExpression, txid)).ToList();
            var kept = d.GetCollection<VaultPaymentRow>(Payments).Find(DbQuery.StartsWith("_id", VaultPaymentRow.IdOf(txid, ""))).ToList();
            Interlocked.Add(ref _withdrawalReads, rows.Count);
            Interlocked.Add(ref _paymentReads, kept.Count);
            return rows.SelectMany(r => r.Pins).Where(p => p.Txid == txid).SelectMany(p => p.Inputs)
                .Concat(kept.Where(p => p.Txid == txid).SelectMany(p => p.Inputs)).Distinct(StringComparer.Ordinal).ToList();
        }

        public static List<VaultWithdrawalRow> WithdrawalsInState(VaultWithdrawalState state, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(x => x.State == state).ToList();

        /// <summary>How many there are, none of them read.</summary>
        public static int CountInState(VaultWithdrawalState state) => Db.GetCollection<VaultWithdrawalRow>(Withdrawals).Count(x => x.State == state);

        // ── Payments nothing was open for ───────────────────────────────────────────────────────────────────

        public static VaultPaymentRow? Payment(string txid, string scUID, LiteDatabase? db = null)
        {
            Interlocked.Increment(ref _paymentReads);
            return (db ?? Db).GetCollection<VaultPaymentRow>(Payments).FindById(VaultPaymentRow.IdOf(txid, scUID));
        }
        private static long _paymentReads;
        /// <summary>Tests only: how many kept payments were read one by one.</summary>
        internal static long PaymentReadsForTests => Interlocked.Read(ref _paymentReads);

        public static void SavePayment(VaultPaymentRow row, LiteDatabase? db = null) => SavePayment(row, db, null);

        /// <summary>
        /// What the store held of a payment before it is saved, as its writer knows it: none (a new one), or one seen at
        /// <paramref name="SeenAtVfxHeight"/> (its outputs and coins never change). Keeps the vaults' sums in step without reading it again.
        /// </summary>
        internal readonly record struct PaymentWas(bool New, long SeenAtVfxHeight);

        internal static void SavePayment(VaultPaymentRow row, LiteDatabase? db, PaymentWas? was)
        {
            var beganPayout = BeforePaymentWritten(row, db);
            var store = db ?? Db;
            var built = PaymentSizesBuilt(store);
            (string Vault, long SeenAt, long Items)? stored = !built ? null
                : was is { } known ? (known.New ? null : (row.SmartContractUID, known.SeenAtVfxHeight, PaymentItems(row)))
                : store.GetCollection<VaultPaymentRow>(Payments).FindById(row.Id) is { } before ? (before.SmartContractUID, before.SeenAtVfxHeight, PaymentItems(before)) : null;
            bool added;
            var began = stored == null && store.BeginTrans();
            try
            {
                added = WritePayment(row, stored, built, store);
                if (began) store.Commit();
            }
            catch
            {
                if (began) store.Rollback();
                throw;
            }
            AfterPaymentWritten(row, db, added, beganPayout,
                sameWindow: stored is { } earlier && earlier.Vault == row.SmartContractUID && earlier.SeenAt == row.SeenAtVfxHeight && earlier.Items == PaymentItems(row));
        }

        /// <summary>What <see cref="PayoutWrites"/> is as the write begins, for <see cref="AfterPaymentWritten"/>.</summary>
        private static long BeforePaymentWritten(VaultPaymentRow row, LiteDatabase? db)
        {
            if (row.IsMatchingView) throw new InvalidOperationException($"Kept payment {row.Id}: a matching view is never written (read it whole).");
            KeptPaymentsCache.NoteWriting(row, db);
            var began = Interlocked.Increment(ref _payoutWrites);
            row.Id = VaultPaymentRow.IdOf(row.Txid, row.SmartContractUID);
            row.LastModifiedHeight = StateWriteContext.WriteHeight;
            if (row.LastModifiedHeight >= Globals.WithdrawalMatchBudgetHeight) row.OrderTag = OrderTagOf(row.Id); // the same at every write
            NotePaymentWrite();
            return began;
        }

        /// <summary>The payment's row and what is counted of it; whether it is a new one.</summary>
        private static bool WritePayment(VaultPaymentRow row, (string Vault, long SeenAt, long Items)? stored, bool built, LiteDatabase store)
        {
            var added = store.GetCollection<VaultPaymentRow>(Payments).Upsert(row);
            if (added) KeepPaymentKeys(row.Txid, row.Outputs, store);
            if (built) NotePaymentSize(store, stored, (row.SmartContractUID, row.SeenAtVfxHeight, PaymentItems(row)));
            return added;
        }

        /// <remarks>Of payments written together none begins and ends without another in between: what an operation keeps is then read again (BtcWithdrawals.PayoutRows).</remarks>
        private static void AfterPaymentWritten(VaultPaymentRow row, LiteDatabase? db, bool added, long began, bool sameWindow)
        {
            BtcWithdrawals.NoteReportPaymentWritten(row, db);
            KeptPaymentsCache.NoteWritten(row, db, added); // and after: a read between the two is not kept, and what is kept of it changes
            Interlocked.Increment(ref _paymentSizesVersion); // the sums too were committed only now
            // Only then is what was worked out from them let go: whoever asks from here on reads the payment as it is written.
            var ended = Interlocked.Increment(ref _payoutWrites);
            BtcWithdrawals.PayoutRows.NoteSaved((began, ended), db ?? Db, row, sameWindow);
            NotePaymentWrite(); // and after, as for a coin
        }

        /// <summary>
        /// The index on a coin's vault and the Bitcoin height it was made in: the vault UID (at most 200 characters, '|long'
        /// for a longer one), then the height as 19 digits, so one vault's coins sort by height.
        /// </summary>
        internal const string CoinVaultCreatedIndexExpression = "IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long') + '|' + FORMAT($.CreatedInHeight, 'D19')";
        internal const string CoinVaultCreatedIndexName = "CoinVaultCreated";

        /// <summary>
        /// The coins whose vault UID is <paramref name="scUID"/> (compared ordinally, as the maturity read does) made in a
        /// Bitcoin block above <paramref name="aboveHeight"/>: read through <see cref="CoinVaultCreatedIndexExpression"/>, so
        /// other vaults' recent coins are not loaded. A UID the index does not key (empty, or over 200 characters) is read
        /// as before.
        /// </summary>
        public static List<VaultCoinRow> CoinsOfVaultMadeAbove(string scUID, long aboveHeight, LiteDatabase? db = null)
        {
            var col = (db ?? Db).GetCollection<VaultCoinRow>(Coins);
            if (string.IsNullOrEmpty(scUID) || scUID.Length > 200 || aboveHeight < 0)
                return col.Find(c => c.CreatedInHeight > aboveHeight).Where(c => string.Equals(c.SmartContractUID, scUID, StringComparison.Ordinal)).ToList();
            // A range from just below the first height to past every height: a UID equal to this one only as the database
            // compares it can sort just outside exact bounds; the vault and the height are checked row by row.
            static string To(string vault) => vault + "|" + new string('9', 20);
            var from = scUID + "|" + aboveHeight.ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            var fromLong = "|long|" + aboveHeight.ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            return col.Find(DbQuery.Between(CoinVaultCreatedIndexExpression, from, To(scUID)))
                .Concat(col.Find(DbQuery.Between(CoinVaultCreatedIndexExpression, fromLong, To("|long"))))
                .GroupBy(c => c.Outpoint, StringComparer.Ordinal).Select(g => g.First())
                .Where(c => c.CreatedInHeight > aboveHeight && string.Equals(c.SmartContractUID, scUID, StringComparison.Ordinal))
                .ToList();
        }

        /// <summary>
        /// The index on a spent coin's vault and the Bitcoin height it was spent in, as <see cref="CoinVaultCreatedIndexExpression"/>
        /// for the height it was made in; null for a coin no Bitcoin transaction has spent.
        /// </summary>
        internal const string CoinVaultSpentIndexExpression = "IIF($.SpentByTxid = null, null, IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long') + '|' + FORMAT($.SpentInHeight, 'D19'))";
        internal const string CoinVaultSpentIndexName = "CoinVaultSpent";

        /// <summary>
        /// The coins of the vault <paramref name="scUID"/> (as the database compares it) spent by a Bitcoin transaction in a
        /// block above <paramref name="aboveHeight"/>: read through <see cref="CoinVaultSpentIndexExpression"/>, so neither the
        /// vault's older spends nor other vaults' are loaded. A UID the index does not key (empty, or over 200 characters) is
        /// found among all coins spent above the height.
        /// </summary>
        public static List<VaultCoinRow> CoinsOfVaultSpentAbove(string scUID, long aboveHeight, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var col = d.GetCollection<VaultCoinRow>(Coins);
            var collation = d.Collation;
            var spent = string.IsNullOrEmpty(scUID) || scUID.Length > 200
                ? col.Find(DbQuery.GT(nameof(VaultCoinRow.SpentInHeight), aboveHeight))
                : col.Find(DbQuery.Between(CoinVaultSpentIndexExpression, SpentFrom(scUID, aboveHeight), SpentTo(scUID)))
                    .Concat(col.Find(DbQuery.Between(CoinVaultSpentIndexExpression, SpentFrom("|long", aboveHeight), SpentTo("|long"))));
            return spent.GroupBy(c => c.Outpoint, StringComparer.Ordinal).Select(g => g.First())
                .Where(c => c.SpentByTxid != null && c.SpentInHeight > aboveHeight && !string.IsNullOrEmpty(c.SmartContractUID) && collation.Compare(c.SmartContractUID, scUID) == 0)
                .ToList();
        }

        /// <summary>
        /// Whether Bitcoin transactions above <paramref name="aboveHeight"/> spent more than <paramref name="few"/> coins of the vault, as far as
        /// <see cref="CoinsOfVaultSpentAbove"/> reads them; no more of them are looked at than it takes to tell. A UID the index does not key has.
        /// The range starts at the first height that counts: the coins spent before it are never among those looked at.
        /// </summary>
        internal static bool SpentMoreAbove(string scUID, int few, long aboveHeight, LiteDatabase? db, out int looked)
        {
            looked = 0;
            if (string.IsNullOrEmpty(scUID) || scUID.Length > 200) return true;
            var d = db ?? Db;
            looked = d.GetCollection(Coins).Query().Where(DbQuery.Between(CoinVaultSpentIndexExpression, SpentFrom(scUID, aboveHeight + 2), SpentTo(scUID))).Limit(few + 1).ToEnumerable().Count();
            return looked > few;
        }

        // The range starts a height below and ends past every height, as in PaymentsOfSeenSince: each coin is judged once it is read.
        private static string SpentFrom(string vault, long height) =>
            height <= 0 ? vault + "|" : vault + "|" + (height - 1).ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
        private static string SpentTo(string vault) => vault + "|" + new string('9', 20);

        /// <summary>The coins, of any vault, that the Bitcoin transaction <paramref name="txid"/> spent (indexed).</summary>
        internal static List<VaultCoinRow> CoinsSpentBy(string txid, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultCoinRow>(Coins).Find(c => c.SpentByTxid == txid).Where(c => c.SpentByTxid == txid).ToList();

        public static List<VaultPaymentRow> PaymentsOf(string scUID, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultPaymentRow>(Payments).Find(x => x.SmartContractUID == scUID).ToList();

        /// <summary>
        /// Every vault's kept payments seen at or above <paramref name="seenFrom"/> that settled nothing yet and are on Bitcoin, the
        /// oldest first.
        /// </summary>
        public static List<VaultPaymentRow> UnclaimedPaymentsSeenSince(long seenFrom) =>
            Db.GetCollection<VaultPaymentRow>(Payments).Find(DbQuery.GTE(nameof(VaultPaymentRow.SeenAtVfxHeight), seenFrom))
                .Where(x => x.ClaimedByRef == null && !x.Dropped)
                .OrderBy(x => x.SeenAtVfxHeight).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();

        /// <summary>
        /// The index on a kept payment's vault and the VFX height it was seen at: the vault UID (at most 200 characters,
        /// '|long' for a longer one), then the height as 19 digits, so one vault's payments sort by height.
        /// </summary>
        internal const string PaymentSeenIndexExpression = "IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long') + '|' + FORMAT($.SeenAtVfxHeight, 'D19')";
        internal const string PaymentSeenIndexName = "PaymentVaultSeen";

        /// <summary>Size of a whole kept payment for matching from the budget height (the vaults' sums, <see cref="PaymentSizes"/>).</summary>
        // Count a coin or output once, including an address script. Each further 32 bytes of script, or part of
        // them, counts as another item. Use the whole outputs, even when the matching view keeps just their amounts.
        internal static long PaymentItems(VaultPaymentRow row)
        {
            long items = row.Inputs?.Count ?? 0;
            if (row.Outputs != null)
                foreach (var output in row.Outputs)
                {
                    var chars = output.ScriptHex?.Length ?? 0;
                    items += 1 + (Math.Max(0L, chars - AddressScriptChars) + 63) / 64;
                }
            // The store also reads the entire transaction, including the bytes in its inputs.
            // Count at least one item per 32 bytes of that transaction. Taking the larger measure
            // preserves the cost of many small outputs without counting long output scripts twice.
            return Math.Max(items, ((row.TxHex?.Length ?? 0) + 63L) / 64);
        }

        // Up to a 40-byte witness program, with its version and length. Two hex characters per byte.
        internal const int AddressScriptChars = 2 * (2 + 40);

        // Charge each script link before looking up the vault's payment, including a miss.
        // If the turn stops the scan, its caller must discard the partial answer.
        internal static IEnumerable<VaultPaymentRow> PaymentsPayingKeyScript(string vault, string script, LiteDatabase? db = null, Func<bool>? takeLink = null)
        {
            var store = db ?? Db;
            foreach (var txid in TransactionsPayingKeyScript(script, store))
            {
                if (takeLink != null && !takeLink()) yield break;
                if (Payment(txid, vault, store) is { } payment) yield return payment;
            }
        }

        // Rebuild beside the payment totals, closing the reader before writing
        // the links. A store opened after an interrupted build starts over.
        private static IEnumerable<VaultPaymentRow> PaymentsForRebuild(LiteDatabase db)
        {
            var payments = db.GetCollection<VaultPaymentRow>(Payments);
            const int pageSize = 16;
            BsonValue after = BsonValue.MinValue;
            while (true)
            {
                var rows = payments.Find(DbQuery.GT("_id", after), 0, pageSize).ToList();
                foreach (var row in rows)
                {
                    KeepPaymentKeys(row.Txid, row.Outputs, db);
                    yield return row;
                }
                if (rows.Count < pageSize) yield break;
                after = rows[^1].Id;
            }
        }

        /// <summary>Every kept payment's vault, when it was seen and how many outputs and coins it holds: what the vaults' sums are built from.</summary>
        private static IEnumerable<(string Vault, long SeenAt, long Items)> EachPaymentSize(LiteDatabase d) =>
            d.GetCollection<VaultPaymentRow>(Payments).FindAll().Where(p => !string.IsNullOrEmpty(p.SmartContractUID)).Select(p => (p.SmartContractUID, p.SeenAtVfxHeight, PaymentItems(p)));

        /// <summary>The index on a payment's vault and the block it was last written in (as <see cref="PaymentSeenIndexExpression"/>): those changed since a height.</summary>
        internal const string PaymentChangedIndexExpression = "IIF(LENGTH($.SmartContractUID) <= 200, $.SmartContractUID, '|long') + '|' + FORMAT($.LastModifiedHeight, 'D19')";
        internal const string PaymentChangedIndexName = "PaymentVaultChanged";
        /// <summary>
        /// The same, then the payment's tag: one place for every payment, in the order a large vault's pass reads them in (whole keys,
        /// <see cref="InKeyOrder"/>).
        /// </summary>
        internal const string PaymentChangedIdIndexExpression = PaymentChangedIndexExpression + " + '|' + " + TagEndExpression;
        internal const string PaymentChangedIdIndexName = "PaymentVaultChangedTag";

        /// <summary>A kept payment's place in the change index (<see cref="EachPaymentChangedAfter"/>): its last write's height, then its tag.</summary>
        internal static (long Height, string Key) ChangePlaceOf(VaultPaymentRow payment) =>
            (payment.LastModifiedHeight, payment.OrderTag != null ? "1" + payment.OrderTag : "0|" + payment.Id);

        /// <summary>
        /// The vault's kept payments after the place (<paramref name="afterHeight"/>, <paramref name="afterKey"/>) in the change index (the
        /// height of their last write, then their tag: '1' and it, or '0|' and the id of one with none), in that order, one at a time, with
        /// each one's place. Those seen before <paramref name="seenFrom"/> are passed over but their place is given (a pass moves past them).
        /// </summary>
        internal static IEnumerable<(VaultPaymentRow? Row, long Height, string Key)> EachPaymentChangedAfter(string scUID, long afterHeight, string? afterKey, long seenFrom, LiteDatabase? db = null)
        {
            // From the window's first block at the earliest: a payment last written before it was seen before it too (a write never comes
            // before its sight), so it is none of the window's.
            if (afterHeight < seenFrom) (afterHeight, afterKey) = (seenFrom, null);
            var d = db ?? Db;
            var collation = d.Collation;
            var vaultKey = VaultKeyOf(scUID);
            var after = afterKey == null ? null : D19(afterHeight) + "|" + afterKey;
            (string Index, string Order)? KeysOf(VaultPaymentRow p) => Keys(D19(p.LastModifiedHeight), p.OrderTag, p.Id);
            var from = vaultKey + "|" + (after == null ? D19(afterHeight) : IndexKeyAt(after, 1));
            foreach (var row in InKeyOrder(d.GetCollection<VaultPaymentRow>(Payments), PaymentChangedIdIndexExpression, from, AboveAll(vaultKey + "|" + D19(long.MaxValue)),
                         KeysOf, after, () => { }))
            {
                if (string.IsNullOrEmpty(row.SmartContractUID) || collation.Compare(row.SmartContractUID, scUID) != 0) continue;
                var key = KeysOf(row)!.Value.Order;
                yield return (row.SeenAtVfxHeight >= seenFrom ? row : null, row.LastModifiedHeight, key[(key.IndexOf('|') + 1)..]);
            }
        }

        /// <summary>
        /// The vault's kept payments written after <paramref name="afterHeight"/> and seen from <paramref name="seenFrom"/>, one at a time as
        /// the index on the vault and the block a payment was last written in gives them: new ones, ones confirmed again, claimed, dropped or
        /// no longer dropped. Only those are read.
        /// </summary>
        internal static IEnumerable<VaultPaymentRow> EachPaymentChangedSince(string scUID, long afterHeight, long seenFrom, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var collation = d.Collation;
            var vaultKey = scUID.Length <= 200 ? scUID : "|long";
            var from = vaultKey + "|" + Math.Max(0, afterHeight + 1).ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            var to = vaultKey + "|" + long.MaxValue.ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            foreach (var row in d.GetCollection<VaultPaymentRow>(Payments).Find(DbQuery.Between(PaymentChangedIndexExpression, from, to)))
                if (row.LastModifiedHeight > afterHeight && row.SeenAtVfxHeight >= seenFrom && !string.IsNullOrEmpty(row.SmartContractUID)
                    && collation.Compare(row.SmartContractUID, scUID) == 0)
                    yield return row;
        }



        /// <summary>
        /// The vault's kept payments seen at or above <paramref name="seenFrom"/>: those <see cref="PaymentsOf"/> returns
        /// with <see cref="VaultPaymentRow.SeenAtVfxHeight"/> at or above it, read through
        /// <see cref="PaymentSeenIndexExpression"/>, so the vault's older payments are not loaded. A UID the index does not
        /// key (empty, or over 200 characters) is read as before.
        /// </summary>
        public static List<VaultPaymentRow> PaymentsOfSeenSince(string scUID, long seenFrom, LiteDatabase? db = null)
        {
            var rows = EachPaymentSeenSince(scUID, seenFrom, db).ToList();
            if (!InSeenOrder(scUID, seenFrom)) rows.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            return rows;
        }

        // An equality seek on the vault alone can start at any equal key. Order those results by ID once
        // materialized, after packing for a kept read, so the store never has to sort whole payments.
        internal static bool InSeenOrder(string uid, long from) => uid is { Length: > 0 and <= 200 } && from >= 0;

        /// <summary>
        /// <see cref="PaymentsOfSeenSince"/> one row at a time, before any sort by ID: nothing holds the rows read before the one given
        /// (KeptPaymentsCache keeps what matching needs of each and lets the row go).
        /// </summary>
        internal static IEnumerable<VaultPaymentRow> EachPaymentSeenSince(string scUID, long seenFrom, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            var col = d.GetCollection<VaultPaymentRow>(Payments);
            if (!InSeenOrder(scUID, seenFrom))
                return col.Find(x => x.SmartContractUID == scUID).Where(x => x.SeenAtVfxHeight >= seenFrom);
            var collation = d.Collation;
            // The range starts a height below and ends past every height: a UID equal to this one only as the database
            // compares it (another case, a character it passes over) can sort just outside exact bounds. The window itself is
            // applied below, row by row.
            static string From(string vault, long height) => height <= 0 ? vault + "|" : vault + "|" + (height - 1).ToString("D19", System.Globalization.CultureInfo.InvariantCulture);
            static string To(string vault) => vault + "|" + new string('9', 20);
            // The first row of each id, as grouping by id and taking the first gave, without holding the rows.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            return col.Find(DbQuery.Between(PaymentSeenIndexExpression, From(scUID, seenFrom), To(scUID)))
                .Concat(col.Find(DbQuery.Between(PaymentSeenIndexExpression, From("|long", seenFrom), To("|long"))))
                .Where(x => ids.Add(x.Id))
                .Where(x => x.SeenAtVfxHeight >= seenFrom && !string.IsNullOrEmpty(x.SmartContractUID) && collation.Compare(x.SmartContractUID, scUID) == 0);
        }

        /// <summary>The kept payments confirmed above a Bitcoin height and not yet marked dropped (what a rewind to that height drops).</summary>
        public static List<VaultPaymentRow> PaymentsConfirmedAbove(long bitcoinHeight, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultPaymentRow>(Payments).Find(x => x.BitcoinHeight > bitcoinHeight).Where(x => !x.Dropped).ToList();

        /// <summary>Every vault's part of one bridge exit (the exit transaction, and the block it was applied in).</summary>
        public static List<VaultWithdrawalRow> ExitParts(string exitTxHash, long exitVfxHeight, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(x => x.RequestHash == exitTxHash)
                .Where(x => x.IsBridgeExit && x.RequestVfxHeight == exitVfxHeight).ToList();

        /// <summary>The requests still waiting for a pin that were mined before <paramref name="vfxHeight"/>.</summary>
        /// <summary>The withdrawals requested in one block that are still waiting.</summary>
        public static List<VaultWithdrawalRow> WaitingWithdrawalsRequestedAt(long vfxHeight, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(x => x.State == VaultWithdrawalState.Waiting && x.RequestVfxHeight == vfxHeight).ToList();

        public static List<VaultWithdrawalRow> WaitingWithdrawalsRequestedBefore(long vfxHeight, LiteDatabase? db = null) =>
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(x => x.State == VaultWithdrawalState.Waiting && x.RequestVfxHeight < vfxHeight).ToList();

        /// <summary>
        /// The index on the rows still waiting: for a request the block it was made in, for a bridge exit's part -1 less its block
        /// (so each kind is read without the other), null for every row that waits for nothing.
        /// </summary>
        internal const string WaitingSinceIndexExpression = "IIF($.State = 'Waiting', IIF($.IsBridgeExit = true, -1 - $.RequestVfxHeight, $.RequestVfxHeight), null)";
        internal const string WaitingSinceIndexName = "WaitingSince";

        /// <summary>
        /// The first <paramref name="most"/> or more of the requests still waiting that were made from <paramref name="fromVfxHeight"/>
        /// on and before <paramref name="vfxHeight"/>, the oldest first, then by reference: read in that order through
        /// <see cref="WaitingSinceIndexExpression"/>, all that were made in the block of the last one with it, and no others. The
        /// same rows whether or not this node's index exists. Bridge exits are not among them (<see cref="WaitingExitPartsBefore"/>).
        /// </summary>
        internal static List<VaultWithdrawalRow> OldestWaitingRequests(long fromVfxHeight, long vfxHeight, int most, LiteDatabase? db = null)
        {
            if (vfxHeight <= Math.Max(0, fromVfxHeight)) return new List<VaultWithdrawalRow>();
            var col = (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals);
            var rows = col.Query().Where(DbQuery.Between(WaitingSinceIndexExpression, Math.Max(0, fromVfxHeight), vfxHeight - 1))
                .OrderBy(BsonExpression.Create(WaitingSinceIndexExpression)).Limit(most).ToList();
            if (rows.Count == most) rows.AddRange(col.Find(DbQuery.EQ(WaitingSinceIndexExpression, rows[^1].RequestVfxHeight)));
            return InRequestOrder(rows);
        }

        internal static bool AnyWaitingRequests(long from, long before, LiteDatabase? db) =>
            (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Exists(DbQuery.Between(WaitingSinceIndexExpression, from, before - 1));

        /// <summary>The index on the withdrawals held for a payment's booking: the last block one may settle it in, null for every other row.</summary>
        internal const string HeldUntilIndexExpression = "$.HeldUntilVfxHeight";
        internal const string HeldUntilIndexName = "HeldUntil";

        /// <summary>
        /// The first <paramref name="most"/> or more of the withdrawals held for a payment's booking whose wait ended before
        /// <paramref name="vfxHeight"/>, the oldest wait first, then by reference; all whose wait ended with the last one's are among
        /// them, and no others are read. The same rows whether or not this node's index exists.
        /// </summary>
        internal static List<VaultWithdrawalRow> HeldPastTheirWait(long vfxHeight, int most, LiteDatabase? db = null)
        {
            if (vfxHeight <= 1) return new List<VaultWithdrawalRow>();
            var col = (db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals);
            var rows = col.Query().Where(DbQuery.Between(HeldUntilIndexExpression, 1L, vfxHeight - 1))
                .OrderBy(BsonExpression.Create(HeldUntilIndexExpression)).Limit(most).ToList();
            if (rows.Count == most) rows.AddRange(col.Find(DbQuery.EQ(HeldUntilIndexExpression, rows[^1].HeldUntilVfxHeight!.Value)));
            return rows.GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First())
                .OrderBy(x => x.HeldUntilVfxHeight).ThenBy(x => x.Ref, StringComparer.Ordinal).ToList();
        }

        /// <summary>Every bridge exit's part still waiting whose exit was made before <paramref name="vfxHeight"/>, in the same order, read without the requests.</summary>
        internal static List<VaultWithdrawalRow> WaitingExitPartsBefore(long vfxHeight, LiteDatabase? db = null) =>
            vfxHeight <= 0 ? new List<VaultWithdrawalRow>()
                : InRequestOrder((db ?? Db).GetCollection<VaultWithdrawalRow>(Withdrawals).Find(DbQuery.Between(WaitingSinceIndexExpression, -vfxHeight, -1L)));

        private static List<VaultWithdrawalRow> InRequestOrder(IEnumerable<VaultWithdrawalRow> rows) =>
            rows.GroupBy(x => x.Ref, StringComparer.Ordinal).Select(g => g.First())
                .OrderBy(x => x.RequestVfxHeight).ThenBy(x => x.Ref, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Whether any row of this layer was written by a block above <paramref name="vfxHeight"/>. Every write here
        /// is stamped with its block's height, and some are made by a block that carries no transaction of this layer:
        /// at the start of a block an unpinned withdrawal or bridge exit past its window is closed, and at the start of
        /// an epoch the signer set is stored. A rollback that undoes blocks one transaction at a time would leave those
        /// writes behind; it asks this first. The evidence table and the slashing digest are not asked here: their rows are
        /// written only by the evidence a block carries, and the rollback removes them itself (SlashingEvidence.UndoAbove).
        /// </summary>
        public static bool ChangedAbove(long vfxHeight, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return false;
            return d.GetCollection<AttestationMetaRow>(Meta).Exists(x => x.LastModifiedHeight > vfxHeight)
                || d.GetCollection<VaultWithdrawalRow>(Withdrawals).Exists(x => x.LastModifiedHeight > vfxHeight)
                || d.GetCollection<VaultPaymentRow>(Payments).Exists(x => x.LastModifiedHeight > vfxHeight)
                || d.GetCollection<VaultCoinRow>(Coins).Exists(x => x.LastModifiedHeight > vfxHeight)
                || d.GetCollection<VaultDepositTotalRow>(Totals).Exists(x => x.LastModifiedHeight > vfxHeight)
                || d.GetCollection<VaultDepositScriptRow>(Scripts).Exists(x => x.LastModifiedHeight > vfxHeight)
                || d.GetCollection<AttestationSignerSetRow>(SignerSets).Exists(x => x.LastModifiedHeight > vfxHeight)
                || d.GetCollection<AttestedHeaderRow>(Headers).Exists(x => x.LastModifiedHeight > vfxHeight)
                || VaultFigures.ChangedAbove(vfxHeight, d)
                || VaultClaims.ChangedAbove(vfxHeight)
                || VerifiedXCore.Services.ValidatorBond.ChangedAbove(vfxHeight, d)
                || VerifiedXCore.Services.ValidatorSeats.ChangedAbove(vfxHeight, d)
                || VerifiedXCore.Bitcoin.Services.BurnAttestations.ChangedAbove(vfxHeight, d)
                || VerifiedXCore.Services.CommitteeSeed.ChangedAbove(vfxHeight, d)
                || VerifiedXCore.Services.CheckpointCommitment.ChangedAbove(vfxHeight, d)
                || VerifiedXCore.Services.Finality.ChangedAbove(vfxHeight, d);
        }

        /// <summary>Empties every table of this layer (state wipe before a replay; chain-reference migration).</summary>
        /// <summary>
        /// At node start, before any block is applied. Everything in this database is written by blocks at or after the
        /// height the validator bonds start and the height Bitcoin recording starts. While the chain's tip is below
        /// both, nothing can rightly be here: rows found are left from a release whose heights were lower and have
        /// passed (the heights were moved on 13 October 2026). With them a node would not start the bonds or the
        /// Bitcoin view at the new heights, and would hold other signer sets and other watched vaults than the nodes
        /// that never ran that release. They are removed. Returns how many rows were.
        /// </summary>
        public static int ClearIfBeforeItsStart(long tipHeight, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return 0;
            var starts = Math.Min(Globals.ValidatorBondHeight, Globals.BitcoinAttestationRecordHeight);
            if (tipHeight >= starts) return 0;
            var rows = AllCollections.Sum(name => d.GetCollection(name).Count());
            if (rows == 0) return 0;
            WipeAll(d);
            // The snapshot slots copy these tables by row and never record a removal: a restore from one would bring
            // the removed rows back. They are all marked unusable; new ones are taken as blocks arrive.
            try { VerifiedXCore.Services.StateSnapshotService.InvalidateAbove(-1); } catch { }
            VerifiedXCore.Utilities.ErrorLogUtility.LogError($"The Bitcoin attestation and validator bond tables held {rows} row(s) although the chain's tip ({tipHeight}) is below the height they start at ({starts}). They were left by a release with earlier heights and have been removed.", "BtcAttestStore.ClearIfBeforeItsStart()");
            return rows;
        }

        /// <summary>
        /// At node start: why this database cannot be the one the present settings build, or null. Past the start
        /// heights it must have been started at them: the bonds seeded at the bond height, the Bitcoin view at the
        /// configured checkpoint. Anything else was built under other settings and can only be rebuilt from the chain.
        /// </summary>
        public static string? BuiltUnderOtherSettings(long tipHeight, LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return null;
            if (tipHeight >= Globals.ValidatorBondHeight)
            {
                var marker = d.GetCollection<VerifiedXCore.Services.ValidatorBondRow>(VerifiedXCore.Services.ValidatorBond.Collection).FindById("#seeded");
                if (marker == null)
                    return $"the validator bonds start at block {Globals.ValidatorBondHeight} and this node's state (tip {tipHeight}) has none";
                if (marker.BondedAtHeight != Globals.ValidatorBondHeight)
                    return $"this node's validator bonds were started at block {marker.BondedAtHeight}; this release starts them at {Globals.ValidatorBondHeight}";
            }
            var seats = VerifiedXCore.Services.ValidatorSeats.BuiltUnderOtherSettings(tipHeight, d);
            if (seats != null) return seats;
            if (tipHeight >= Globals.BitcoinAttestationRecordHeight)
            {
                var meta = GetMeta(d);
                var checkpoint = BtcCheckpoint.Configured(out _);
                if (meta != null && checkpoint != null && meta.CheckpointHeight != checkpoint.Height)
                    return $"this node's Bitcoin view was started at Bitcoin block {meta.CheckpointHeight}; this release starts it at {checkpoint.Height}";
            }
            return null;
        }

        public static void WipeAll(LiteDatabase? db = null)
        {
            var d = db ?? Db;
            if (d == null) return;
            WipeTables(name => d.GetCollection(name).DeleteAll(), () => VerifiedXCore.Services.CheckpointAccumulator.Wipe(d));
            RebuildPaymentSizes(d);
            RebuildHeldByKey(d);
        }

        internal static void WipeForReplay(LiteDatabase d, Action<string> clear)
        {
            WipeTables(clear, () => VerifiedXCore.Services.CheckpointAccumulator.WipeForReplay(d, clear));
            clear(PaymentSizes);
            clear(PaymentHeights);
            clear(PaymentKeyScripts);
            clear(HeldByKey);
        }

        private static void WipeTables(Action<string> clear, Action clearCheckpoint)
        {
            try
            {
                foreach (var name in AllCollections) clear(name);
                clear(FixedFigures.Collection);
                clear(KeptFixedRows.Marks);
                clearCheckpoint();
                clear(KeyCoins);
                clear(RekeyTargets);
            }
            finally { NoteScriptsWritten(); GiveBackLocks.Forget(); BtcReportSignatures.ForgetSignerSets(); KeptFixedRows.Forget(); }
        }
    }
}
