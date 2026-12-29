using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The daily clean-up of key shares leaves alone the shares of a key the chain may yet record: one that a block a rewind
    /// removed had recorded (its re-key, or the creation of its vault, is held: SignedRequestCarry), and one of a re-key's
    /// ceremony, which has no latest time. A share that is deleted cannot be had back, nor the Bitcoin paid to its key.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private const long LongAgo = (FrostKeyBackupService.AbandonedShareDays + 10) * 86_400L;

        /// <summary>This node's share of a ceremony's key, made well over a month ago.</summary>
        private void OldShareOf(string uid, string groupKey) =>
            DbContext.DB_vBTC.GetCollection<FrostValidatorKeyStore>("rsrv_frost_validator_keys").Insert(new FrostValidatorKeyStore
                { SmartContractUID = uid, ValidatorAddress = Signers[0].Address, KeyPackage = "share", GroupPublicKey = groupKey, CreatedTimestamp = TimeUtil.GetTime() - LongAgo });

        private void OldShareOf((string KeyUid, string Address, NBitcoin.Script Script, string Proof) ceremony) =>
            OldShareOf(ceremony.KeyUid, FrostDkgAttestation.ParseProof(ceremony.Proof)!.GroupPublicKey);

        private static string RandomKey() => new NBitcoin.Key().PubKey.TaprootInternalKey.ToString();
        private static string[] SharesLeft() => FrostValidatorKeyStore.GetAllKeyPackages().Select(s => s.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal).ToArray();
        private static string[] Sorted(params string[] uids) => uids.OrderBy(u => u, StringComparer.Ordinal).ToArray();

        /// <summary>The day's clean-up on a node at the network's height. Returns how many ids' shares it deleted.</summary>
        private static async Task<int> CleanUp()
        {
            var (synced, resyncing) = (Globals.IsChainSynced, Globals.IsResyncing);
            try
            {
                (Globals.IsChainSynced, Globals.IsResyncing) = (true, false);
                Assert.InRange(TimeUtil.GetTime() - Globals.LastBlock.Timestamp, 0, 600);
                return await FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync(TimeUtil.GetTime(), askAgainMs: 5);
            }
            finally { (Globals.IsChainSynced, Globals.IsResyncing) = (synced, resyncing); }
        }

        /// <summary>Stores every block applied so far, and a snapshot of the state at the last.</summary>
        private static async Task<long> SnapshotHere()
        {
            StoreApplied(0);
            StateTreiStatusService.SetSynced(Tip);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            Assert.Equal(Tip, StateSnapshotService.PickVerifiedSlotForRestore(Tip)?.Height);
            return Tip;
        }

        private static void StoreApplied(long above)
        {
            foreach (var block in AppliedBlocks.Where(b => b.Height > above)) BlockchainData.GetBlocks().InsertSafe(block);
        }

        /// <summary>The node goes back to the snapshot: the blocks applied since are stored, as the node stores them, and removed by the restore.</summary>
        /// <param name="snapshot">The height of the snapshot, for one below <paramref name="slot"/>: the restore runs the stored blocks between them again.</param>
        private static async Task GoBackTo(long slot, long? snapshot = null)
        {
            StoreApplied(snapshot ?? slot);
            AppliedBlocks.Clear();
            try { Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot)); }
            finally { SnapshotRestoreUtility.ClearStateDestroyed(); }
            Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
        }

        /// <summary>What is held now was held well over a month ago.</summary>
        private static void HeldLongAgo()
        {
            var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
            foreach (var row in rows.FindAll().ToList())
            {
                row.HeldAt = TimeUtil.GetTime() - LongAgo;
                rows.Update(row);
            }
        }

        /// <summary>
        /// A vault's key fell due and was replaced on a branch the node leaves again: on the branch it ends up on, the key is
        /// not due and nothing names the new key. The node goes back as an operator starts it to, before it has read which
        /// validator it is, and holds the re-key all the same. Over a month later the clean-up leaves the key's share alone, and
        /// the re-key is still held (the operator is told that it is not recorded). Once the key falls due here too, the
        /// re-key is mined, and its share is there to sign with.
        /// </summary>
        [Fact]
        public async Task TheShareOfAReKeysKey_IsKept_WhileItsReKeyIsHeldOverARewind_AndItIsHeldUntilTheKeyIsRecorded()
        {
            var prior = (Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast, Globals.ReplacedKeyCoinsHeight);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                Globals.ReplacedKeyCoinsHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var slot = await SnapshotHere();

                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var dueAt = BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight;
                Assert.True(dueAt > 0);
                var made = Ceremony(vault.Uid, stillHere, 2, stillHere[0].Address);
                await Mine(RekeyTx(vault.Uid, made.Proof));
                Assert.Equal(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);

                // That key falls due there as well, and the ceremony for the one after it ends just before the node goes back.
                var madeKey = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                madeKey.RekeyDueSinceVfxHeight = Tip;
                var theOneAfter = BtcVaultKeys.NewKeyUid(madeKey, Signers[1].Address);
                madeKey.Generation++;
                var twoAfter = BtcVaultKeys.NewKeyUid(madeKey, Signers[1].Address);

                Globals.ValidatorAddress = "";
                await GoBackTo(slot);
                Assert.NotEqual(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);
                Assert.Equal(0, BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight);
                Assert.Single(SignedRequestCarry.Held());
                Globals.ValidatorAddress = Signers[0].Address;

                // Over a month on this branch.
                HeldLongAgo();
                OldShareOf(made);
                OldShareOf(theOneAfter, RandomKey());
                OldShareOf(twoAfter, RandomKey());                                            // of no key held or recorded
                OldShareOf("an abandoned one", RandomKey());
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                var held = Assert.Single(SignedRequestCarry.Held());
                Assert.True(held.Reported, held.LastRefusal);
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());                    // and on every pass after it
                Assert.Equal(2, Assert.Single(SignedRequestCarry.Held()).Attempts);
                Assert.Equal(2, await CleanUp());
                Assert.Equal(Sorted(made.KeyUid, theOneAfter), SharesLeft());

                // The key falls due here too, and the re-key is recorded.
                BlockchainData.GetBlocks().DeleteManySafe(x => x.Height > slot);
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                Assert.Equal(dueAt, BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight);
                var put = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());                    // waiting to be mined: nothing more to try
                Assert.Equal(2, Assert.Single(SignedRequestCarry.Held()).Attempts);
                await Mine(TransactionData.GetPool().FindOne(x => x.Hash == put));
                Assert.Equal(made.KeyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);

                // Recorded or not, it is not let go while a restore is about to take the record away again.
                try
                {
                    SnapshotRestoreUtility.SetRestoreRunningForTests(true);
                    await SignedRequestCarry.ResubmitDueAsync();
                    Assert.Single(SignedRequestCarry.Held());
                }
                finally { SnapshotRestoreUtility.SetRestoreRunningForTests(false); }
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
                Assert.Equal(0, await CleanUp());
                Assert.Equal(Sorted(made.KeyUid, theOneAfter), SharesLeft());
            }
            finally
            {
                (Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast, Globals.ReplacedKeyCoinsHeight) = prior;
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// A re-key's ceremony proof can be sent long after the ceremony ran: for the key it was made for while that is still
        /// due, and beside its successor once it is replaced (SiblingKeyHeight). The shares of such a ceremony are kept, whether
        /// the id's first part is the one that names the block the key fell due or, from ReplacedKeyCoinsHeight, not; those
        /// of any other id are not.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheSharesOfAReKeysCeremony_AreKept_WhileTheChainCanStillRecordItsKey(bool ofAnyBranch)
        {
            var prior = (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                Globals.SiblingKeyHeight = 1;
                Globals.ReplacedKeyCoinsHeight = ofAnyBranch ? 1 : long.MaxValue;
                var (vault, k0, _, ceremonies) = await DueWithCeremonies(2);
                var (recordedFirst, heldBack) = (ceremonies[0], ceremonies[1]);
                OldShareOf(recordedFirst);
                OldShareOf(heldBack);
                OldShareOf(new string('a', 32) + ":" + heldBack.KeyUid.Split(':')[1], RandomKey());                  // no key's successor
                OldShareOf(BtcVaultKeys.NextKeyHex(k0)[..31] + ":1", RandomKey());                                  // nor this
                OldShareOf($"{BtcVaultKeys.NextKeyHex(k0)}:{TimeUtil.GetTime() - LongAgo}", RandomKey());           // nor of a re-key's ceremony
                Assert.Equal(3, await CleanUp());
                Assert.Equal(Sorted(recordedFirst.KeyUid, heldBack.KeyUid), SharesLeft());

                await Mine(RekeyTx(vault, recordedFirst.Proof));
                Assert.Equal(0, await CleanUp());

                // The one held back is recorded now, and what is paid to its key can be moved: this node has its share.
                await Mine(RekeyTx(vault, heldBack.Proof));
                Assert.Equal(k0.ScriptHex, BtcAttestStore.ScriptRowsForVault(vault).Single(k => k.KeyUID == heldBack.KeyUid).SiblingOfScriptHex);
                Assert.Equal(0, await CleanUp());
                Assert.Equal(Sorted(recordedFirst.KeyUid, heldBack.KeyUid), SharesLeft());
            }
            finally { (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = prior; }
        }

        /// <summary>
        /// From ReplacedKeyCoinsHeight the successor of a key is named without the block it fell due at, so one made where the
        /// key fell due can be recorded here once it falls due here: its shares are kept while the key is not due yet.
        /// </summary>
        [Fact]
        public async Task TheSharesOfAReKeysCeremony_AreKept_WhileItsKeyIsNotDueHere()
        {
            var prior = Globals.ReplacedKeyCoinsHeight;
            try
            {
                Globals.ReplacedKeyCoinsHeight = 1;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                Assert.Equal(0, BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight);
                var madeElsewhere = Ceremony(vault.Uid, Signers.Take(3), 2, Signers[0].Address, dueOnOtherBranch: Tip + 50);
                OldShareOf(madeElsewhere);
                OldShareOf("an abandoned one", RandomKey());
                Assert.Equal(1, await CleanUp());
                Assert.Equal(new[] { madeElsewhere.KeyUid }, SharesLeft());
            }
            finally { Globals.ReplacedKeyCoinsHeight = prior; }
        }

        /// <summary>
        /// As the share of every ceremony that finished for a due key is kept, a leader that never sends its re-keys can have only
        /// so many kept: a validator joins no more of its ceremonies for that key. Other leaders' ceremonies it joins as before.
        /// Through POST /frost/dkg/start.
        /// </summary>
        [Fact]
        public async Task ALeaderWithTheMostFinishedCeremoniesForAKey_IsJoinedInNoMore_AndOthersAre()
        {
            var prior = (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress, BtcVaultKeys.MaxFinishedPerLeader);
            var opened = new List<string>();
            try
            {
                BtcVaultKeys.MaxFinishedPerLeader = 3;
                var (vault, key, order) = await DueVaultWithTurns();
                var (leader, other) = (order[0], order[1]);
                (Globals.IsChainSynced, Globals.ValidatorAddress) = (true, order[2]);
                VBTCValidatorRegistry.InvalidateCache();
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();
                using var server = new Microsoft.AspNetCore.TestHost.TestServer(new Microsoft.AspNetCore.Hosting.WebHostBuilder().UseStartup<FrostStartup>());
                using var client = server.CreateClient();

                for (var i = 0; i < 2; i++) OldShareOf(BtcVaultKeys.NewKeyUid(key, leader), RandomKey());
                for (var i = 0; i < 2; i++) OldShareOf(BtcVaultKeys.NewKeyUid(key, other), RandomKey());
                var (joined, body) = await PostRekeyStart(client, key, vault, Signer(leader), order, opened);
                Assert.True(joined == System.Net.HttpStatusCode.OK, body);

                OldShareOf(BtcVaultKeys.NewKeyUid(key, leader), RandomKey());
                var (refused, why) = await PostRekeyStart(client, key, vault, Signer(leader), order, opened);
                Assert.Equal(System.Net.HttpStatusCode.Conflict, refused);
                Assert.Contains("has finished 3 key ceremonies", why);
                (joined, body) = await PostRekeyStart(client, key, vault, Signer(other), order, opened);
                Assert.True(joined == System.Net.HttpStatusCode.OK, body);
                Assert.Equal(0, await CleanUp());
            }
            finally
            {
                (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress, BtcVaultKeys.MaxFinishedPerLeader) = prior;
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// Anyone may lead the ceremony of a creation. Under the UID a vault's next key will have, its share would be kept as a
        /// re-key's and count against the validator whose digits the UID carries, so no creation runs under a UID of that form,
        /// also while no key is due. Nor does a re-key run under the UID of another vault's next key. Through POST /frost/dkg/start.
        /// </summary>
        [Fact]
        public async Task NoOtherCeremony_RunsUnderTheUidOfAVaultsNextKey()
        {
            var prior = (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress, Globals.ReplacedKeyCoinsHeight);
            var opened = new List<string>();
            try
            {
                Globals.ReplacedKeyCoinsHeight = 1;
                var (vault, key, order) = await DueVaultWithTurns();
                var notDue = await CreateVault(Tip + 1, keyHolders: Signers.Take(3));
                var itsKey = BtcAttestStore.ScriptRowForVault(notDue.Uid)!;
                Assert.Equal(0, itsKey.RekeyDueSinceVfxHeight);
                itsKey.RekeyDueSinceVfxHeight = Tip;                                           // as anyone can work its next UID out
                var (stranger, victim) = (Signer(order[0]), order[1]);
                (Globals.IsChainSynced, Globals.ValidatorAddress) = (true, order[2]);
                VBTCValidatorRegistry.InvalidateCache();
                FrostSessionStorage.ForgetDkgStarts();
                FrostSessionStorage.DKGSessions.Clear();
                using var server = new Microsoft.AspNetCore.TestHost.TestServer(new Microsoft.AspNetCore.Hosting.WebHostBuilder().UseStartup<FrostStartup>());
                using var client = server.CreateClient();

                var (status, why) = await PostRekeyStart(client, key, vault, stranger, order, opened, BtcVaultKeys.NewKeyUid(itsKey, victim), creation: true);
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, status);
                Assert.Contains("has the form of a re-key's", why);
                (_, why) = await PostRekeyStart(client, key, vault, stranger, order, opened, FrostDkgAttestation.NewContractUid(stranger.Address), creation: true);
                Assert.DoesNotContain("has the form of a re-key's", why);
                (_, why) = await PostRekeyStart(client, key, vault, stranger, order, opened, FrostDkgAttestation.NewContractUid(), creation: true);
                Assert.DoesNotContain("has the form of a re-key's", why);

                (status, why) = await PostRekeyStart(client, key, vault, stranger, order, opened, BtcVaultKeys.NewKeyUid(itsKey, stranger.Address));
                Assert.Equal(System.Net.HttpStatusCode.Conflict, status);
                Assert.Contains($"not the one fixed for vault {vault}'s next key", why);
                (status, why) = await PostRekeyStart(client, key, vault, stranger, order, opened);
                Assert.True(status == System.Net.HttpStatusCode.OK, why);
            }
            finally
            {
                (BtcVaultKeyService.Eligible, Globals.IsChainSynced, Globals.ValidatorAddress, Globals.ReplacedKeyCoinsHeight) = prior;
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetDkgStarts();
                VBTCValidatorRegistry.InvalidateCache();
            }
        }

        /// <summary>
        /// A vault created in a block that a rewind removes: Bitcoin may have been paid to its address. A node with a share of
        /// its key holds the creation and keeps the share, also when no block takes the creation any more, and lets it go once
        /// the vault is there again. The creation of a vault it has no share of, it does not hold.
        /// </summary>
        [Fact]
        public async Task TheShareOfAVaultWhoseCreationARewindRemoves_IsKept()
        {
            var prior = (SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => throw new InvalidOperationException("a creation that no block takes is sent");
                await Start();
                var slot = await SnapshotHere();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var creation = AppliedBlocks.Last().Transactions.Single();
                await CreateVault(Tip + 1, keyHolders: Signers);                               // another's: no share of it here
                OldShareOf(vault.Uid, RandomKey());
                OldShareOf("an abandoned one", RandomKey());

                await GoBackTo(slot);
                Assert.Null(SmartContractStateTrei.GetSmartContractState(vault.Uid));
                Assert.Equal(creation.Hash, Assert.Single(SignedRequestCarry.Held()).TxHash);
                HeldLongAgo();
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Single(SignedRequestCarry.Held());
                Assert.Equal(1, await CleanUp());
                Assert.Equal(new[] { vault.Uid }, SharesLeft());

                await Apply(Tip + 1, creation);
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
                Assert.Equal(0, await CleanUp());
                Assert.Equal(new[] { vault.Uid }, SharesLeft());
            }
            finally { (SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior; }
        }

        /// <summary>
        /// While a held row cannot be read, or the key a held re-key made, nothing says whose shares it is held for: no share is
        /// taken for abandoned. The passes that send what is held again run every few minutes, the clean-up once a day: they
        /// leave the row, and tell the operator. Held again by another rewind, it is written anew and can be read.
        /// </summary>
        [Theory]
        [InlineData("{")]
        [InlineData("{}")]
        [InlineData("{\"Hash\":\"unreadable\",\"TransactionType\":\"rekey\",\"Data\":\"no re-key\"}")]
        public async Task NoShareIsDeleted_WhileWhatIsHeldCannotBeRead(string text)
        {
            var prior = SignedRequestCarry.AtNetworkHeight;
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                await Start();
                OldShareOf("an abandoned one", RandomKey());
                var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
                rows.Insert(new SignedRequestCarry.Carried
                    { TxHash = "unreadable", TxJson = text.Replace("\"rekey\"", ((int)TransactionType.VBTC_V2_VAULT_REKEY).ToString()), HeldAt = TimeUtil.GetTime() - LongAgo });
                for (var pass = 0; pass < 2; pass++)
                {
                    Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                    Assert.True(Assert.Single(SignedRequestCarry.Held()).ReportedUnreadable);
                    Assert.Equal(0, await CleanUp());
                    Assert.Single(SharesLeft());
                }

                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var made = RekeyTx(vault.Uid, Ceremony(vault.Uid, Signers.Take(3), 2, Signers[0].Address, dueOnOtherBranch: Tip).Proof);
                made.Hash = "unreadable";
                Assert.Equal(1, SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { made } } }));
                Assert.False(Assert.Single(SignedRequestCarry.Held()).ReportedUnreadable);
                Assert.Equal(1, await CleanUp());
                Assert.Empty(SharesLeft());
            }
            finally { SignedRequestCarry.AtNetworkHeight = prior; }
        }

        /// <summary>Every stored block above the height is read, however they are spread over the heights, and none at it or below.</summary>
        [Fact]
        public async Task EveryBlockAboveTheHeight_IsReadForWhatIsHeld()
        {
            await Start();
            var heights = Enumerable.Range(1, 23).Select(i => Tip + i).Concat(new[] { Tip + 47, Tip + 88 }).ToList();
            foreach (var h in heights)
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = h, Hash = $"s{h}", Transactions = new List<VfxTx> { new() { Hash = $"rekey-{h}", TransactionType = TransactionType.VBTC_V2_VAULT_REKEY, Data = "x" } } });
            Assert.Equal(heights.Count - 4, SignedRequestCarry.HoldAbove(Tip + 4));
            Assert.Equal(heights.Skip(4).Select(h => $"rekey-{h}").OrderBy(h => h, StringComparer.Ordinal), SignedRequestCarry.Held().Select(r => r.TxHash).OrderBy(h => h, StringComparer.Ordinal));
            Assert.Equal(0, SignedRequestCarry.HoldAbove(Tip + 88));
        }

        // ── What a rewind takes with its blocks ─────────────────────────────────────────────────────────────

        /// <summary>The types held when their block is removed: this node has given a signature or a key share for what they record.</summary>
        private static readonly TransactionType[] HeldTypes =
        {
            TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_PAYMENT_BOOKED, TransactionType.VBTC_V2_VAULT_REKEY, TransactionType.VBTC_V2_CONTRACT_CREATE,
            TransactionType.VBTC_V2_COIN_PIN, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND,
            TransactionType.VBTC_V2_BURN_ATTESTATION, TransactionType.VBTC_V2_S3C_VAULT_MOVE, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC,
        };

        /// <summary>The types that go with their block today. Being here does not say that nothing is lost with one, only that it is not held.</summary>
        private static readonly TransactionType[] NotHeldTypes =
        {
            TransactionType.TX, TransactionType.NODE, TransactionType.NFT_MINT, TransactionType.NFT_TX, TransactionType.NFT_BURN, TransactionType.NFT_SALE,
            TransactionType.ADNR, TransactionType.DSTR, TransactionType.VOTE_TOPIC, TransactionType.VOTE, TransactionType.RESERVE,
            TransactionType.SC_MINT, TransactionType.SC_TX, TransactionType.SC_BURN, TransactionType.FTKN_MINT, TransactionType.FTKN_TX, TransactionType.FTKN_BURN,
            TransactionType.TKNZ_MINT, TransactionType.TKNZ_TX, TransactionType.TKNZ_BURN, TransactionType.TKNZ_WD_ARB, TransactionType.TKNZ_WD_OWNER,
            TransactionType.VBTC_V2_VALIDATOR_REGISTER, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_EXIT,
            TransactionType.VBTC_V2_TRANSFER, TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, TransactionType.VBTC_V2_WITHDRAWAL_VOTE,
            TransactionType.VFX_SHIELD, TransactionType.VFX_UNSHIELD, TransactionType.VFX_PRIVATE_TRANSFER,
            TransactionType.VBTC_V2_SHIELD, TransactionType.VBTC_V2_UNSHIELD, TransactionType.VBTC_V2_PRIVATE_TRANSFER,
            TransactionType.VBTC_V2_BRIDGE_UNLOCK, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL,
            TransactionType.VBTC_V2_BTC_REPORT, TransactionType.VBTC_V2_BTC_REORG,
            TransactionType.FINALITY_VOTES, TransactionType.VALIDATOR_EVIDENCE, TransactionType.VBTC_V2_BTC_STALLED_REPORT,
        };

        /// <summary>
        /// A new transaction type is put in one of the two lists by whoever adds it: when validators sign something final or
        /// make key shares because it was mined, it is held over a rewind (SignedRequestCarry), or what they did is lost.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryTransactionType_IsHeldOverARewind_OrListedAsNotHeld()
        {
            Assert.Equal(Enum.GetValues<TransactionType>().OrderBy(t => t), HeldTypes.Concat(NotHeldTypes).OrderBy(t => t));

            var prior = SignedRequestCarry.SignedFor;
            try
            {
                SignedRequestCarry.SignedFor = _ => true;
                var uid = FrostDkgAttestation.NewContractUid();
                OldShareOf(uid, RandomKey());
                var request = new VfxTx { Hash = "request", FromAddress = Minter.Address, ToAddress = Minter.Address, Signature = "s.s", TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST };
                // An exit is held for what the chain has fixed of it, which validators may have signed.
                var (exit, burn) = ($"of-{TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC}", "0x" + new string('c', 64));
                VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState.GetCollection().Insert(new VerifiedXCore.Bitcoin.Models.VBTCBridgeBtcExitState { BaseBurnTxHash = burn, SmartContractUID = "vault", ExitTxHash = exit, ExitVfxHeight = Tip });
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = BtcWithdrawals.ExitRefOf(exit, Tip, "vault"), SmartContractUID = "vault", RequestHash = exit, RequestVfxHeight = Tip, IsBridgeExit = true, ExitBurnHash = burn, AmountSats = 400_000, State = VaultWithdrawalState.Pinned,
                    Pins = new List<VaultPin> { new() { Txid = new string('d', 64), Inputs = new List<string> { new string('e', 64) + ":0" }, PinnedAtVfxHeight = Tip } },
                });
                foreach (var type in Enum.GetValues<TransactionType>())
                {
                    var data = type switch
                    {
                        TransactionType.VBTC_V2_PAYMENT_BOOKED => BtcPaymentBooking.Create(request, "vault", new string('a', 64)).Data,
                        TransactionType.VBTC_V2_CONTRACT_CREATE => JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = "body", MD5List = "NA" } }),
                        TransactionType.VBTC_V2_COIN_PIN => JsonConvert.SerializeObject(new { Function = BtcWithdrawals.FeeBumpFunction, ContractUID = "vault", WithdrawalRequestHash = "request", FeeRate = 40 }),
                        TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL => BtcWithdrawals.ExitControlData(new ExitControl("0x" + new string('b', 64), BtcWithdrawals.RateAction, 40, "signature")),
                        TransactionType.VBTC_V2_BRIDGE_LOCK => JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = "vault", LockId = "lock", Amount = 0.004M, AmountSats = 400_000L, EvmDestination = "0x" + new string('a', 40) }),
                        TransactionType.VBTC_V2_BRIDGE_BURN_REFUND => JsonConvert.SerializeObject(new { Function = BridgeBurnRefundRules.Function, BaseBurnTxHash = "0x" + new string('b', 64), BaseBurner = "0x" + new string('a', 40), AmountSats = 5_000L, Reason = "test", CasterConsensusVotes = new List<VerifiedXCore.Bitcoin.Models.CasterConsensusVote>() }),
                        TransactionType.VBTC_V2_BURN_ATTESTATION => BurnAttestations.ToData(new BurnAttestations.Claim { BurnHash = "0x" + new string('b', 64), BurnType = BurnAttestations.BtcExit, AmountSats = 5_000 }, 1, new List<BurnAttestations.SeatSignature>()),
                        TransactionType.VBTC_V2_S3C_VAULT_MOVE => BtcVaultKeys.MoveData("vault", _pool.Select(p => p.Address)),
                        TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC => JsonConvert.SerializeObject(new { Function = "VBTCBridgeExitToBTC()", BaseBurnTxHash = burn }),
                        _ => "{}",
                    };
                    var held = SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { new() { Hash = $"of-{type}", TransactionType = type, Data = data } } } });
                    Assert.True(held == (HeldTypes.Contains(type) ? 1 : 0), $"{type}: {held} held");
                }
                // Of what is held, a re-key and a creation name keys whose shares are kept; the others name none.
                var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
                var noRekey = $"of-{TransactionType.VBTC_V2_VAULT_REKEY}";                      // "{}" is none
                rows.DeleteMany(r => r.TxHash == noRekey);
                Assert.Equal(uid, Assert.Single(SignedRequestCarry.HeldKeys()).Uid);
            }
            finally { SignedRequestCarry.SignedFor = prior; }
        }

        /// <summary>
        /// Every path that removes stored blocks above a height holds what they carry first. The one that does not takes back
        /// blocks of plain transfers and validator announcements only (BlockRollbackUtility).
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryPathThatRemovesStoredBlocks_HoldsWhatTheyCarryFirst()
        {
            var source = Path.Combine(SourceRoot(), "VerifiedXCore");
            var directDeletes = new List<string>();
            var callers = new List<string>();
            foreach (var path in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
            {
                var file = Path.GetRelativePath(source, path).Replace('\\', '/');
                if (file.StartsWith("bin/") || file.StartsWith("obj/")) continue;
                var code = File.ReadAllText(path);
                var root = new Lazy<CompilationUnitSyntax>(() => CSharpSyntaxTree.ParseText(code).GetCompilationUnitRoot());
                foreach (System.Text.RegularExpressions.Match store in System.Text.RegularExpressions.Regex.Matches(code, @"\b(\w+) = (Block|BlockchainData)\.GetBlocks\(\);"))
                {
                    var removal = System.Text.RegularExpressions.Regex.Match(code[store.Index..], $@"\b{store.Groups[1].Value}\??\.Delete\w*\([^;]*Height > (\w+)");
                    if (!removal.Success) continue;
                    var delete = root.Value.FindToken(store.Index + removal.Index);
                    var owner = delete.Parent!.Ancestors().OfType<MethodDeclarationSyntax>().First();
                    directDeletes.Add($"{file}/{owner.Identifier.ValueText}");
                }

                if (!code.Contains("DropBlocksAbove")) continue;
                foreach (var call in root.Value.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = call.Expression.GetLastToken().ValueText;
                    if (name != "DropBlocksAbove") continue;
                    var method = call.Ancestors().OfType<MethodDeclarationSyntax>().First();
                    var caller = $"{file}/{method.Identifier.ValueText}";
                    callers.Add(caller);
                    var height = Assert.Single(call.ArgumentList.Arguments).Expression.ToString();
                    var before = method.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(i => i.Span.End <= call.SpanStart);
                    if (caller == "Utilities/BlockRollbackUtility.cs/RollbackBlocksFast")
                        Assert.Contains(before, i => i.ToString() == $"WhyNotIncremental(blocksToRemove, {height})");
                    else
                        Assert.Contains(before, i => i.ToString().EndsWith($"SignedRequestCarry.HoldAbove({height})", StringComparison.Ordinal));
                }
            }

            // All three routes share the delete. Count each call, including a second one in the same file.
            Assert.Equal(new[] { "Utilities/BlockRollbackUtility.cs/DropBlocksAbove" }, directDeletes);
            Assert.Equal(new[]
            {
                "Program.cs/RevertAndRebuild",
                "Utilities/BlockRollbackUtility.cs/RollbackBlocksFast",
                "Utilities/SnapshotRestoreUtility.cs/RestoreCoreAsync"
            }, callers.OrderBy(f => f, StringComparer.Ordinal));
        }

        private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") => Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;
    }
}
