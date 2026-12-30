using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight a re-key does not move a large vault's pass: the kept payments that pay a new key's script, found by
    /// an index on the key scripts payments pay, are matched in addition to the rows already past them. An owner who moves and re-keys an
    /// S3C vault by turns, also with thirty keys made ahead and paid by one spend of the vault, no longer keeps a cancelled request from
    /// being closed; and a row matched across a re-key ends as on a node whose pass started after it.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private (long, long, long, long, long, int?, (long, long, long)) LargeRekeyHeights() =>
            (Globals.S3CVaultMoveHeight, Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, BtcWithdrawals.PinBudgetStartsUsedForTests,
             (Globals.VaultShortfallSharedFromStartHeight, Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight));

        private static void RestoreLargeRekeyHeights((long, long, long, long, long, int?, (long, long, long)) p)
        {
            (Globals.S3CVaultMoveHeight, Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight, BtcWithdrawals.PinBudgetStartsUsedForTests,
             (Globals.VaultShortfallSharedFromStartHeight, Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight)) = p;
            (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests) = (null, null);
        }

        /// <summary>A kept payment of the vault's, written in the last block, with an output to each of <paramref name="scripts"/>.</summary>
        private static string KeptPaying(string vault, int n, params (string Script, long Sats)[] scripts)
        {
            StateWriteContext.SetHeight(Globals.LastBlock.Height);
            try
            {
                var payment = new VaultPaymentRow
                {
                    Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault}|rekeyed|{n}")).ToString(), SmartContractUID = vault, TxHex = "",
                    Inputs = new List<string> { new string('a', 64) + ":" + n }, InputSats = scripts.Sum(s => s.Sats) + 1_000, BitcoinHeight = 1, SeenAtVfxHeight = Globals.LastBlock.Height,
                    Outputs = scripts.Select(s => new BtcTxOutput { ScriptHex = s.Script, Sats = s.Sats }).ToList(),
                };
                BtcAttestStore.SavePayment(payment);
                return payment.Txid;
            }
            finally { StateWriteContext.Clear(); }
        }

        /// <summary>A large S3C vault whose coins its key has spent (nothing to sweep), with kept payments that take its pass several parts.</summary>
        private async Task<string> LargeS3CVaultWithNoCoins()
        {
            var vault = await S3CVaultAndANewPool();
            Globals.S3CVaultMoveHeight = Tip + 1;
            var script = Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 500_000);
            await Mine(SignedBy(Minter, Signers[0].Address, TransactionType.VBTC_V2_TRANSFER, // a holder's vBTC, before the coins go
                new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = Signers[0].Address, Amount = 0.004M }));
            var coin = BtcAttestStore.FreeCoinsOf(vault).Single();
            var at = coin.Outpoint.LastIndexOf(':');
            await Report(_btc.Mine(Pay(new[] { new OutPoint(uint256.Parse(coin.Outpoint[..at]), uint.Parse(coin.Outpoint[(at + 1)..])) }, (Elsewhere(), 499_000L))));
            (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight) = (1, 1, 1, 1); // kept payments match by destination
            // A short vault's rows share its shortfall, and an output to the vault's own key is its own (as on devnet).
            (Globals.VaultShortfallSharedFromStartHeight, Globals.WithdrawalOwnScriptAttributionHeight, Globals.WithdrawalDestinationRecheckHeight) = (1, 1, 1);
            (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.TurnUnitsForTests) = (1, 2); // a part reads one payment
            return vault;
        }

        private VfxTx HoldersRequest(string vault) => SignedBy(Signers[0], Signers[0].Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
            new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = 0.001M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") });

        private async Task<VfxTx> HeldRequest(string vault, VfxTx? asked = null)
        {
            BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
            asked ??= HoldersRequest(vault);
            await Mine(asked);
            BtcWithdrawals.PinBudgetStartsUsedForTests = null;
            Assert.NotNull(BtcWithdrawals.HeldSince(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(asked.Hash, vault))!));
            return asked;
        }

        /// <summary>A key ceremony for the vault's due key from secrets made before (its address known from then on), as validators would run it.</summary>
        private (string Address, string Proof) CeremonyOf(string vault, List<byte[]> secrets)
        {
            var replaced = BtcAttestStore.ScriptRowForVault(vault)!;
            var keyUid = BtcVaultKeys.NewKeyUid(replaced);
            var groupKey = GroupKeyOf(secrets);
            var address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            return (address, ProofFor(vault, keyUid, groupKey, address, secrets));
        }

        private static string GroupKeyOf(List<byte[]> secrets)
        {
            var terms = secrets.Select(b => { NBitcoin.Secp256k1.ECPrivKey.TryCreate(b, out var k); return k!.CreatePubKey(); }).ToList();
            Assert.True(NBitcoin.Secp256k1.ECPubKey.TryCombine(NBitcoin.Secp256k1.Context.Instance, terms, out var sum));
            return Convert.ToHexString(sum!.ToBytes(true)[1..]).ToLowerInvariant();
        }

        private string ProofFor(string vault, string keyUid, string groupKey, string address, List<byte[]> secrets)
        {
            var pool = _pool;
            var threshold = FrostDkgAttestation.RekeyThreshold(pool.Count);
            var canonical = FrostDkgAttestation.Canonical(pool.Select(p => p.Address));
            var keyPackageHash = FrostDkgAttestation.KeyPackageHash("pkp|" + keyUid);
            var message = FrostDkgAttestation.Message(keyUid, groupKey, address, Minter.Address, threshold, canonical, vault, keyPackageHash);
            var round1 = pool.Select((p, i) => (p.Address, Proof: FrostDkgAttestation.SignPossession(
                    Newtonsoft.Json.JsonConvert.SerializeObject(new { coefficients = new[] { Convert.ToHexString(secrets[i]).ToLowerInvariant() } }), keyUid, Minter.Address, groupKey)!))
                .ToDictionary(x => x.Address, x => x.Proof, StringComparer.Ordinal);
            return FrostDkgAttestation.BuildProof(keyUid, groupKey, address, Minter.Address, threshold, canonical,
                pool.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, p.Key, p.Pub) }),
                keyPackageHash, round1);
        }

        private static List<byte[]> NewSecrets(int count) => Enumerable.Range(0, count).Select(_ => new Key().ToBytes()).ToList();

        [Fact]
        public async Task TheKeyScriptsIndex_FindsThePaymentsThatPayAKeyScript_AndTakesAnyOtherScript_WhateverItsLength()
        {
            await Start();
            var key = ScriptOf(NewTaprootAddress()).ToHex();
            var other = ScriptOf(NewTaprootAddress()).ToHex();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var paying = KeptPaying(vault.Uid, 1, (key, 5_000), ("0014" + new string('c', 40), 5_000), (new string('6', 4_000), 0));
            KeptPaying(vault.Uid, 2, (other, 5_000));
            Assert.Equal(new[] { paying }, BtcAttestStore.PaymentsPayingKeyScript(vault.Uid, key).Select(p => p.Txid));
            Assert.Equal(new[] { paying }, BtcAttestStore.PaymentsPayingKeyScript(vault.Uid, key.ToUpperInvariant()).Select(p => p.Txid));
            Assert.Empty(BtcAttestStore.PaymentsPayingKeyScript(vault.Uid, "0014" + new string('c', 40)));
            Assert.Single(BtcAttestStore.PaymentsPayingKeyScript(vault.Uid, other));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(30)]
        public async Task AHeldRequestsCancel_ClosesItWithinAFewBlocks_WhileTheOwnerMovesAndReKeysTheLargeVaultByTurns(int keysAhead)
        {
            var prior = LargeRekeyHeights();
            try
            {
                var vault = await LargeS3CVaultWithNoCoins();
                // Keys made ahead, and one spend of the vault paying a dust output to each of them, kept.
                var ahead = Enumerable.Range(0, keysAhead).Select(_ => NewSecrets(_pool.Count)).ToList();
                if (keysAhead > 0)
                    KeptPaying(vault, 100, ahead.Select(s => (ScriptOf(FrostDkgAttestation.DeriveTaprootAddress(GroupKeyOf(s), FrostDkgAttestation.ConsensusNetwork)!).ToHex(), 546L)).ToArray());
                for (var n = 0; n < 8; n++) KeptPaying(vault, n, ("0014" + new string('b', 40), 19_000));
                var asked = await HeldRequest(vault);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000; // still held when its cancel comes
                await Mine(SignedBy(Signers[0], Signers[0].Address, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                    new { Function = "VBTCWithdrawalCancel()", ContractUID = vault, WithdrawalRequestHash = asked.Hash }));
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var row = () => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(asked.Hash, vault))!;
                Assert.NotNull(row().CancelRequestedAtVfxHeight);
                var (keys, blocks, next) = (BtcAttestStore.ScriptRowCountForVault(vault), 0, 0);
                for (; blocks < 30 && row().State == VaultWithdrawalState.Waiting; blocks++)
                {
                    if (blocks % 2 == 0) { await Mine(MoveBy(Minter, vault)); continue; }
                    var secrets = next < ahead.Count ? ahead[next++] : NewSecrets(_pool.Count);
                    await Mine(RekeyTx(vault, CeremonyOf(vault, secrets).Proof));
                }
                Assert.True(BtcAttestStore.ScriptRowCountForVault(vault) > keys, "the vault was not re-keyed");
                Assert.Equal(VaultWithdrawalState.Cancelled, row().State);
                Assert.True(blocks <= 20, $"closed after {blocks} blocks");
            }
            finally { RestoreLargeRekeyHeights(prior); }
        }

        // One unit for the link leaves two for the payment. One input and fifteen outputs fit
        // with the payment itself. One more output needs a fresh pass from the first payment.
        [Theory]
        [InlineData(15, false)]
        [InlineData(16, true)]
        public async Task ARekeyCountsTheSizeOfThePaymentsItReads(int outputs, bool startsOver)
        {
            var prior = LargeRekeyHeights();
            var limit = BtcWithdrawals.MarkUnitsForTests;
            try
            {
                var vault = await LargeS3CVaultWithNoCoins();
                await Mine(MoveBy(Minter, vault));
                var (address, proof) = CeremonyOf(vault, NewSecrets(_pool.Count));
                var script = ScriptOf(address).ToHex();
                var other = "0014" + new string('b', 40);
                for (var n = 1; n < 7; n++) KeptPaying(vault, n, (other, 19_000));
                await Apply(Tip + 1);
                var paying = KeptPaying(vault, 7, Enumerable.Range(0, outputs).Select(i => (i == 0 ? script : other, 1_000L)).ToArray());
                Assert.Equal(paying, BtcAttestStore.PaymentsPayingKeyScript(vault, script).Single().Txid);
                await Apply(Tip + 1);
                var request = await HeldRequest(vault);
                VaultWithdrawalRow Row() => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault))!;
                for (var b = 0; b < 12 && Row().MatchMark is not { Pass: > 0, UptoHeight: > 0 }; b++) await Apply(Tip + 1);
                var first = Row().MatchMark!;
                Assert.True(first.Pass > 0 && first.UptoHeight > 0);
                BtcWithdrawals.MarkUnitsForTests = 3;
                await Mine(RekeyTx(vault, proof));
                await Apply(Tip + 1);
                var next = Row().MatchMark!;
                Assert.True(next.KeyRows > first.KeyRows);
                Assert.Equal(startsOver, (next.UptoHeight, next.UptoId) == (first.UptoHeight, first.UptoId));
                for (var b = 0; b < 16 && Row().MatchMark is { Pass: > 0 }; b++) await Apply(Tip + 1);
                Assert.True(Row().MatchMark is { Pass: 0 });
                Assert.Equal(VaultWithdrawalState.Waiting, Row().State);
            }
            finally
            {
                BtcWithdrawals.MarkUnitsForTests = limit;
                RestoreLargeRekeyHeights(prior);
            }
        }

        /// <summary>
        /// Rows matched across a re-key end as on a node whose pass of them starts after it, with the kept payment that the new key changes
        /// written before the rows' place (gone by under the old keys, matched again) or after it (met in turn). The vault is short, its coins
        /// spent, so a row's share is its part of the shortfall less what the payment took out of the vault (ShareOf): an output to the new
        /// key is then change, the share larger, and the row paid by an output it was not paid by before.
        /// 1: one row the payment pays only under the new key. 2: two rows of the same amount to the same address, one payment: one is paid.
        /// 3: a row whose own destination becomes the vault's new key: no payment of it pays it from then on (a payment of it gone by before
        /// the re-key paid it then, as it could: only one written after its place is asked of here).
        /// </summary>
        [Theory]
        [InlineData(1, true)]
        [InlineData(1, false)]
        [InlineData(2, true)]
        [InlineData(2, false)]
        [InlineData(3, false)]
        [InlineData(4, true)] // the new key is a sibling, sorted before the one already matched
        public async Task RowsMatchedAcrossAReKey_EndAsOnANodeWhosePassStartsAfterIt(int shape, bool paymentFirst)
        {
            var prior = LargeRekeyHeights();
            var siblings = (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight);
            try
            {
                var vault = await LargeS3CVaultWithNoCoins(); // short by 500,000: owed 100,000 to the owner and 400,000 to a holder, no coins
                if (shape == 4) (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = (1, 1);
                await Mine(MoveBy(Minter, vault));
                var (address, proof) = CeremonyOf(vault, NewSecrets(_pool.Count));
                var key = ScriptOf(address).ToHex();
                if (shape == 4)
                {
                    var current = CeremonyOf(vault, NewSecrets(_pool.Count));
                    await Mine(RekeyTx(vault, current.Proof));
                }
                var rekey = RekeyTx(vault, proof);
                VfxTx Asked(string to) => SignedBy(Signers[0], Signers[0].Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = to, Amount = 0.001M, FeeRate = 2, UniqueId = Guid.NewGuid().ToString("N") });
                var rows = shape switch { 2 => new[] { Asked(BtcDest), Asked(BtcDest) }, 3 => new[] { Asked(address) }, _ => new[] { Asked(BtcDest) } };
                // 1, 2: 50,000 to the rows' address and 250,000 to the new key: under the old keys 301,000 left the vault and the share is
                // 39,800 (paid needs about 60,000); under the new ones 51,000 left and it is 89,800 (paid needs about 10,000). 3: 99,000 to the
                // row's address, the new key.
                (string, long)[] payment = shape == 3 ? new[] { (key, 99_000L) } : new[] { (ScriptOf(BtcDest).ToHex(), 50_000L), (key, 250_000L) };
                if (paymentFirst) { KeptPaying(vault, 0, payment); await Apply(Tip + 1); }
                for (var n = 1; n < 7; n++) KeptPaying(vault, n, ("0014" + new string('b', 40), 19_000));
                await Apply(Tip + 1);
                await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().First(x => x.Height == Tip);
                var tip = Globals.LastBlock;
                VaultWithdrawalRow Row(VfxTx tx) => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(tx.Hash, vault))!;
                string Outcome() => string.Join(" / ", rows.Select(r => $"{Row(r).State} {Row(r).SettledTxid}"));
                async Task Held() { BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000; await Apply(Tip + 1, rows); BtcWithdrawals.PinBudgetStartsUsedForTests = null; }
                async Task ToTheEnd() { for (var b = 0; b < 16 && rows.Any(r => Row(r).State == VaultWithdrawalState.Waiting && Row(r).MatchMark is not { Pass: 0, Void: false }); b++) await Apply(Tip + 1); }

                // Across the re-key: the rows' pass half done (gone by the payment when it came first), then the re-key.
                await Held();
                for (var b = 0; b < 12 && Row(rows[0]).MatchMark is not { Pass: > 0, UptoHeight: > 0 }; b++) await Apply(Tip + 1);
                Assert.True(Row(rows[0]).MatchMark is { Pass: > 0 }, $"the pass is not half done: {Row(rows[0]).State}");
                var place = (Row(rows[0]).MatchMark!.UptoHeight, Row(rows[0]).MatchMark!.UptoId);
                await Mine(rekey);
                if (shape == 4)
                {
                    var keys = BtcAttestStore.ScriptRowsForVault(vault);
                    Assert.NotNull(keys.Single(r => r.ScriptHex == key).SiblingOfScriptHex);
                    Assert.NotEqual(key, keys.Last().ScriptHex);
                }
                if (!paymentFirst) { KeptPaying(vault, 0, payment); }
                await Apply(Tip + 1);
                if (Row(rows[0]).MatchMark is { Pass: > 0 } mark) Assert.False(mark.UptoHeight < place.UptoHeight, "the re-key took the row's place back");
                await ToTheEnd();
                var across = Outcome();

                // Afresh: the same state before the rows, the re-key first, then the rows and their pass.
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Assert.True(VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                BtcWithdrawals.ForgetNodeMemoryForTests();
                Globals.LastBlock = tip;
                await Mine(rekey);
                if (!paymentFirst) { KeptPaying(vault, 0, payment); await Apply(Tip + 1); }
                await Held();
                await ToTheEnd();
                var afresh = Outcome();
                var paid = rows.Count(r => Row(r).State == VaultWithdrawalState.Settled);
                Assert.Equal(shape == 3 ? 0 : 1, paid);
                if (shape == 2) Assert.True(across.Split(" / ").Count(s => s.StartsWith("Settled")) == 1, $"across the re-key: {across}; afresh: {afresh}");
                else Assert.Equal(afresh, across);
            }
            finally
            {
                (Globals.SiblingKeyHeight, Globals.ReplacedKeyCoinsHeight) = siblings;
                RestoreLargeRekeyHeights(prior);
            }
        }
    }
}
