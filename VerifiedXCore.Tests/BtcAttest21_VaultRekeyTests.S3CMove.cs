using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An S3C vault's key was never replaced by the chain, so a retiring pool left its vault frozen once its bonds released.
    /// From Globals.S3CVaultMoveHeight its owner moves it: a signed move request makes the key due (refused while a withdrawal
    /// is pinned), the owner leads the key ceremony among S3C validators, and the re-key is recorded as any other.
    /// Driven through VerifyTX at the height and UpdateTreis.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private readonly List<V> _pool = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();
        private readonly List<V> _otherPool = Enumerable.Range(0, 3).Select(_ => NewKey()).ToList();

        /// <summary>An S3C vault, and three funded S3C validators registered in the blocks the registry reads.</summary>
        private async Task<string> S3CVaultAndANewPool()
        {
            await Start();
            foreach (var v in _pool.Concat(_otherPool))
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 5_000M, Nonce = 0 });
            var h = Tip - 10;
            foreach (var v in _pool.Concat(_otherPool))
            {
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = h, Hash = $"s3c{h}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx>
                    {
                        new VfxTx
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = $"s3c-{h}",
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.9", FrostPublicKey = v.Pub, IsS3C = true }),
                        },
                    },
                });
                h++;
            }
            VBTCValidatorRegistry.InvalidateCache();
            return await CreateS3CVault(Tip + 1);
        }

        private VfxTx MoveBy(V signer, string vault, IEnumerable<string>? to = null)
        {
            var tx = VBTCService.BuildS3CVaultMoveTx(vault, signer.Address, to ?? _pool.Select(p => p.Address));
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Key, signer.Pub);
            return tx;
        }

        [Fact]
        public async Task AnS3CVaultsOwner_MovesItsKeyToAnotherPool_AndTheChainRecordsIt()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                var before = BtcAttestStore.ScriptRowForVault(vault)!;

                // Below the height neither the request nor the re-key is taken.
                Globals.S3CVaultMoveHeight = long.MaxValue;
                await Refused(MoveBy(Minter, vault), "only from the S3C vault move height");

                Globals.S3CVaultMoveHeight = Tip + 1;
                await Refused(MoveBy(Signers[0], vault), "Only the vault's owner moves its key");
                var publicVault = await CreateVault(Tip + 1, keyHolders: Signers);
                await Refused(MoveBy(Minter, publicVault.Uid), "Only an S3C vault is moved by its owner");
                await Refused(MoveBy(Minter, vault, Signers.Take(3).Select(s => s.Address)), "is not an S3C validator that can hold a key");
                await Refused(MoveBy(Minter, vault, _pool.Take(2).Select(p => p.Address)), "S3C validators to hold the new key");
                var unsorted = MoveBy(Minter, vault);
                unsorted.Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = BtcVaultKeys.MoveFunction, ContractUID = vault, To = _pool.Select(p => p.Address).OrderByDescending(a => a, StringComparer.Ordinal) });
                unsorted.Build();
                unsorted.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(unsorted.Hash, Minter.Key, Minter.Pub);
                await Refused(unsorted, "A move request's data is");

                var move = MoveBy(Minter, vault);
                var (ok, why) = await Verify(move, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, move);
                var due = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(Tip, due.RekeyDueSinceVfxHeight);
                Assert.Equal(Tip, due.MoveRequestedAtVfxHeight);
                Assert.Equal(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), due.MoveTo);
                await Refused(MoveBy(Minter, vault), "A move of this vault is open already");

                // Its holders healthy, the key stays due through the health checks: the owner asked.
                await ToNextEpoch(Signers);
                Assert.True(BtcAttestStore.ScriptRowForVault(vault)!.RekeyDueSinceVfxHeight > 0);

                var threshold = FrostDkgAttestation.RekeyThreshold(_pool.Count);
                // Led by anyone but the owner, or held by any set but the one the owner named (S3C validators or not): refused.
                await Refused(RekeyTx(vault, Ceremony(vault, _pool, threshold, Signers[0].Address).Proof), "its owner leads");
                await Refused(RekeyTx(vault, Ceremony(vault, _otherPool, threshold, Minter.Address).Proof), "exactly the S3C validators its owner's move request names");
                await Refused(RekeyTx(vault, Ceremony(vault, Signers.Take(3), FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof), "exactly the S3C validators its owner's move request names");

                var ceremony = Ceremony(vault, _pool, threshold, Minter.Address);
                var rekey = RekeyTx(vault, ceremony.Proof);
                (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);

                var moved = BtcAttestStore.ScriptRowForVault(vault)!;
                Assert.Equal(before.Generation + 1, moved.Generation);
                Assert.Equal(ceremony.KeyUid, moved.KeyUID);
                Assert.Equal(_pool.Select(p => p.Address).OrderBy(a => a, StringComparer.Ordinal), moved.Holders);
                Assert.Null(moved.MoveRequestedAtVfxHeight);
                Assert.True(BtcAttestStore.ScriptRow(before.ScriptHex)!.RetiredAtVfxHeight > 0);   // the old key retired: swept from
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// An S3C key due because its holders are leaving, with no move request from its owner: S3C validators the owner never
        /// named cannot make a key for it, even naming the owner in their proof.
        /// </summary>
        [Fact]
        public async Task AnS3CKeyDueWithNoMoveRequest_IsNotTakenByValidatorsNamingItsOwner()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                key.RekeyDueSinceVfxHeight = Tip;                                         // due by its holders' health
                BtcAttestStore.SaveScript(key);

                await Refused(RekeyTx(vault, Ceremony(vault, _otherPool, FrostDkgAttestation.RekeyThreshold(3), Minter.Address).Proof),
                    "exactly the S3C validators its owner's move request names");
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>The raw route builds the move for its owner to sign and submits it; anyone else is refused by the same rule.</summary>
        [Fact]
        public async Task TheRawRoute_BuildsTheMoveForItsOwner_AndRefusesItForAnyoneElse()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
                var to = _pool.Select(p => p.Address).ToList();

                var refused = Newtonsoft.Json.Linq.JObject.Parse(api.GetRawS3CVaultMoveTxData(new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Signers[0].Address, To = to }));
                Assert.False((bool)refused["Success"]!);
                Assert.Contains("Only the vault's owner moves its key", (string)refused["Message"]!);

                var built = Newtonsoft.Json.Linq.JObject.Parse(api.GetRawS3CVaultMoveTxData(new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address, To = to }));
                Assert.True((bool)built["Success"]!, built.ToString());
                var hash = (string)built["Hash"]!;
                var sent = Newtonsoft.Json.Linq.JObject.Parse(await api.SendRawS3CVaultMoveTx(new VerifiedXCore.Bitcoin.Controllers.RawVBTCTxSubmission
                {
                    Hash = hash, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(hash, Minter.Key, Minter.Pub), PublicKey = Minter.Pub,
                }));
                Assert.True((bool)sent["Success"]!, sent.ToString());
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A web wallet's owner: Prepare refuses until a move is open, then gives the UID the chain reserved for the next key
        /// and a delegation naming it; Execute takes only the owner's signatures and delegation, and runs the move with them.
        /// </summary>
        [Fact]
        public async Task AWalletThatSignsElsewhere_LeadsTheMoveThroughPrepareAndExecute()
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight);
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.CeremonyStartSignedHeight = Tip + 1;
                var api = new VerifiedXCore.Bitcoin.Controllers.VBTCController();
                var payload = new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address };

                var early = Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(payload));
                Assert.False((bool)early["Success"]!);
                Assert.Contains("No move of this vault is open", (string)early["Message"]!);
                Assert.Contains("Only the owner", (string)Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(
                    new VerifiedXCore.Bitcoin.Controllers.VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Signers[0].Address }))["Message"]!);

                await Apply(Tip + 1, MoveBy(Minter, vault));
                var prepared = Newtonsoft.Json.Linq.JObject.Parse(api.PrepareS3CVaultMoveRaw(payload));
                Assert.True((bool)prepared["Success"]!, prepared.ToString());
                var keyUid = (string)prepared["CeremonyId"]!;
                Assert.StartsWith(BtcVaultKeys.NextKeyHex(BtcAttestStore.ScriptRowForVault(vault)!) + ":", keyUid);
                var coordinator = (string)prepared["CoordinatorAddress"]!;
                Assert.Equal(VerifiedXCore.Bitcoin.FROST.Models.FrostDkgLeaderAuth.DelegationMessage(VerifiedXCore.Services.ConsensusMessageFormatter.NetworkName, keyUid, coordinator),
                    (string)prepared["DelegationMessage"]!);

                string Sign(string field) => VerifiedXCore.Services.SignatureService.CreateSignature((string)prepared[field]!, Minter.Key, Minter.Pub);
                var execute = new VerifiedXCore.Bitcoin.Controllers.ExecuteS3CVaultMoveRawPayload
                {
                    SmartContractUID = vault, OwnerAddress = Minter.Address, CeremonyId = keyUid, SessionId = (string)prepared["SessionId"]!,
                    StartTimestamp = (long)prepared["StartTimestamp"]!, StartSignature = Sign("StartMessage"),
                    ShareDistributionTimestamp = (long)prepared["ShareDistributionTimestamp"]!, ShareDistributionSignature = Sign("ShareDistributionMessage"),
                    DelegationSignature = VerifiedXCore.Services.SignatureService.CreateSignature("not the delegation", Minter.Key, Minter.Pub),
                };
                Assert.Contains("Invalid delegation signature", (string)Newtonsoft.Json.Linq.JObject.Parse(await api.ExecuteS3CVaultMoveRaw(execute))["Message"]!);

                // With the owner's delegation the move is led: here none of the named validators answers, so it stops there.
                execute.DelegationSignature = Sign("DelegationMessage");
                var run = Newtonsoft.Json.Linq.JObject.Parse(await api.ExecuteS3CVaultMoveRaw(execute));
                Assert.False((bool)run["Success"]!);
                Assert.Contains("cannot be reached", (string)run["Message"]!);
            }
            finally { (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight) = prior; }
        }

        [Fact]
        public async Task AnS3CVaultWithAPinnedWithdrawal_IsNotMoved()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = BtcWithdrawals.RefOf("pinned-request", vault), SmartContractUID = vault, RequestHash = "pinned-request", Requester = Minter.Address,
                    AmountSats = 10_000, State = VaultWithdrawalState.Pinned,
                });

                await Refused(MoveBy(Minter, vault), "A vault with a pinned withdrawal is not moved");
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }

        [Fact]
        public async Task ParticipantsOfAnS3CVaultsMove_AreS3COnly_AndItsLeaderIsItsOwner()
        {
            var prior = Globals.S3CVaultMoveHeight;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                var eligible = VBTCValidatorRegistry.GetActiveValidatorsAt(Tip);
                Assert.Null(FrostDkgAttestation.ParticipantClassRefusal(eligible, _pool.Select(p => p.Address).ToList(), rekey: true, s3cVault: true));
                Assert.Contains("is not an S3C validator", FrostDkgAttestation.ParticipantClassRefusal(eligible, Signers.Select(s => s.Address).ToList(), rekey: true, s3cVault: true));
                Assert.Null(BtcVaultKeys.MoveLeaderRefusal(vault, Minter.Address, leaderSignedStart: true));
                Assert.Contains("its owner leads", BtcVaultKeys.MoveLeaderRefusal(vault, Signers[0].Address, leaderSignedStart: true));
                Assert.Contains("its owner leads", BtcVaultKeys.MoveLeaderRefusal(vault, Minter.Address, leaderSignedStart: false));
            }
            finally { Globals.S3CVaultMoveHeight = prior; }
        }
    }
}
