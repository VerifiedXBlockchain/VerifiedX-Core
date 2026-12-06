using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Paths of the signing routes that run only for a vault the chain does not watch. Since PR 261 (f2bfb898) such a vault's signers refuse
    /// it at the top of FrostSigningAuthorization.Authorize, once the freeze holds (mainnet from 7,658,350; testnet and
    /// devnet from 401), and again at Round 2 before the nonce is used. These tests show the refusal comes before each such
    /// path.
    /// </summary>
    public partial class SigningRoomTests
    {
        /// <summary>
        /// Round 2's native signing failing after the nonce is used left the input InProgress. A
        /// session of such a vault kept under the earlier rules is refused at Round 2 before the nonce is touched, so the
        /// native signer is never reached; and no new session is opened at all.
        /// </summary>
        [Fact]
        public async Task AnUnwatchedVaultsRoundTwo_IsRefusedBeforeTheNonceIsUsed_SoNoNativeFailureLeavesItsInputInProgress()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true; // a session kept under the earlier rules (an older build)
            var open = await Taken(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false));
            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = false;
            var (code, body) = await Round2(open, Minter);
            Assert.True(code == HttpStatusCode.Conflict, $"{(int)code} {body}");      // refused, not a 500 from the native signer
            Assert.Contains(NotWatched, body);
            Assert.False(FrostSessionStorage.SigningSessions[open.SessionId].NonceConsumed);
            // A start now opens no session and holds no input.
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false), legacy.Uid);
        }

        /// <summary>
        /// A start refiled a share kept under its key ceremony's id under the vault (writing the key
        /// store, sending its backup again) before deciding to accept the start. The start is now refused before the key
        /// is looked up: the record stays where it is. With the refusal set aside the same start does refile it, which
        /// shows the record is one the start would otherwise reach.
        /// </summary>
        [Fact]
        public async Task ARefusedStartOfAnUnwatchedVault_LeavesAShareFiledUnderItsCeremonyWhereItIs()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var ceremony = "ceremony-" + Guid.NewGuid().ToString("N");
            FrostValidatorKeyStore.DeleteKeyPackages(legacy.Uid);
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = ceremony, ValidatorAddress = Me, KeyPackage = Dkg.Value.KeyPackages[Me], PubkeyPackage = Dkg.Value.PubkeyPackage,
                GroupPublicKey = FrostDkgGuard.ResolveOnChainGroupPublicKey(legacy.Uid),
                ParticipantOrderJson = JsonConvert.SerializeObject(FrostAggregateParticipantOrderTests.DkgParticipants),
                CreatedTimestamp = TimeUtil.GetTime(),
            }));
            string[] Filed() => FrostValidatorKeyStore.GetAllKeyPackages().Where(k => k.ValidatorAddress == Me).Select(k => k.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { ceremony }, Filed());

            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false), legacy.Uid);
            Assert.Equal(new[] { ceremony }, Filed());

            FrostSigningAuthorization.UnwatchedVaultsSignedForTests = true;   // the earlier rules, refusal set aside (reset by the base class)
            await Post(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false));
            Assert.Equal(new[] { legacy.Uid }, Filed());
        }

        /// <summary>
        /// A key with no stored participant order numbered its signers from the leader's list, which was
        /// not checked for duplicates or against the key's holders. After the freeze a start naming such a key, with a list
        /// that names a holder twice and leaves another out, is refused before any session or numbering exists.
        /// </summary>
        [Fact]
        public async Task AStartForAnUnwatchedKeyWithNoStoredOrder_IsRefusedBeforeItsSignersAreNumbered()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var held = FrostValidatorKeyStore.GetKeyPackage(legacy.Uid, Me)!;
            FrostValidatorKeyStore.DeleteKeyPackages(legacy.Uid);
            held.Id = 0;
            held.ParticipantOrderJson = null;
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(held));
            Assert.False(FrostValidatorKeyStore.HasValidParticipantOrder(legacy.Uid));

            var start = StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false);
            start.SignerAddresses = new[] { Signers[0].Address, Signers[0].Address, Signers[2].Address }.ToList();
            start.LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{start.SessionId}.{Minter.Address}.{start.Timestamp}", Minter.Key, Minter.Pub);
            await RefusedAsUnwatched(start, legacy.Uid);
        }

        /// <summary>
        /// A start that timed out on the coordinator still completed on the validator, opening a session
        /// and holding the input for 300 s with no abort to reach it. After the freeze a start, however late it arrives or
        /// is answered, opens no session and holds no input: there is nothing for an abort to undo.
        /// </summary>
        [Fact]
        public async Task ALateStartOfAnUnwatchedVault_OpensNoSessionAndHoldsNoInput()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var late = StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, timestamp: Now - 25, full: false);
            await RefusedAsUnwatched(late, legacy.Uid);
            Assert.False(FrostWithdrawalSigningTracker.HasCeremonyInProgress(legacy.Uid, legacy.Request));
            Assert.Empty(FrostSessionStorage.SigningSessions);
            // A new start for the input is answered the same way, not with "already in progress".
            var (code, body) = await Post(StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false));
            Assert.Equal(HttpStatusCode.Forbidden, code);
            Assert.DoesNotContain("in progress", body, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Clearing a vault's last pin could lose a pin written at the same moment. A pin is written
        /// for such a vault only by Round 2's share (RecordSigningCompleted) and by the restart that rebuilds pins before
        /// the server answers. After the freeze no start opens a session and Round 2 gives no share, so no pin is written
        /// while a clear can run: concurrent starts and the reconciler's clear leave the pins as they were.
        /// </summary>
        [Fact]
        public async Task AfterTheFreeze_NoPinIsWrittenForAnUnwatchedVault_WhileItsPinsAreCleared()
        {
            var legacy = await LegacyVaultWithAWithdrawal();
            var spent = LegacyPayout(legacy.Script);
            var coin = $"{spent.Inputs[0].PrevOut.Hash}:{spent.Inputs[0].PrevOut.N}".ToLowerInvariant();
            Assert.True(FrostWithdrawalSigningTracker.RestorePin(legacy.Uid, "earlier-withdrawal", new string('b', 64), new() { coin }, Now - 60));

            var starts = Enumerable.Range(0, 20).Select(_ => StartOf(legacy.Uid, legacy.Script, legacy.Request, LegacyPayout(legacy.Script), Minter, full: false)).ToList();
            var clearing = Task.Run(() => FrostWithdrawalSigningTracker.ClearContractPin(legacy.Uid, "earlier-withdrawal", "test: the reconciler's clear"));
            var answers = await Task.WhenAll(starts.Select(Post));
            await clearing;
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.Forbidden, a.Code));
            Assert.Empty(FrostWithdrawalSigningTracker.GetContractPins(legacy.Uid));
            Assert.Empty(FrostSessionStorage.SigningSessions);
        }
    }
}
