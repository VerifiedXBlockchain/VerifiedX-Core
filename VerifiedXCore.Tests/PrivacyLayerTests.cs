using LiteDB;
using Newtonsoft.Json;
using System.Security.Cryptography;
using VerifiedXCore;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Tests
{
    [Collection("PrivacySequential")]
    public class PrivacyLayerTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly LiteDatabase _db;
        private readonly Block _priorTip = Globals.LastBlock;

        public PrivacyLayerTests()
        {
            Globals.LastBlock = new Block { Height = -1 }; // the pools' trees take their shape from the tip
            _dbPath = Path.Combine(Path.GetTempPath(), "vfx_privacy_ut_" + Guid.NewGuid() + ".db");
            _db = new LiteDatabase(new ConnectionString { Filename = _dbPath, Connection = ConnectionType.Direct });
            PrivacyDbContext.EnsurePrivacyIndexes(_db);
        }

        public void Dispose()
        {
            _db.Dispose();
            Globals.LastBlock = _priorTip;
            try { File.Delete(_dbPath); } catch { /* ignore */ }
        }

        [Fact]
        public void PrivacyDb_Indexes_AndCrud_Work()
        {
            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            var rec = new CommitmentRecord
            {
                Commitment = "dGVzdA==",
                AssetType = "VFX",
                TreePosition = 0,
                BlockHeight = 1,
                Timestamp = 100,
                IsSpent = false
            };
            commitments.Insert(rec);
            var found = commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 0);
            Assert.NotNull(found);
            Assert.Equal("dGVzdA==", found.Commitment);
        }

        [Fact]
        public void PlonkNative_Pedersen_RoundTrip()
        {
            var r = new byte[32];
            Array.Fill(r, (byte)9);
            var c = new byte[PlonkNative.G1CompressedSize];
            int code = PlonkNative.pedersen_commit(42, r, c);
            Assert.Equal(PlonkNative.Success, code);
            int v = PlonkNative.pedersen_verify(c, 42, r);
            Assert.Equal(1, v);
        }

        [Fact]
        public void PlonkNative_Nullifier_IsDeterministic()
        {
            var vk = new byte[32];
            Array.Fill(vk, (byte)3);
            var commitment = new byte[PlonkNative.G1CompressedSize];
            Array.Fill(commitment, (byte)5);
            var n1 = NullifierService.DeriveNullifier(vk, commitment, 7UL);
            var n2 = NullifierService.DeriveNullifier(vk, commitment, 7UL);
            Assert.Equal(n1, n2);
        }

        /// <summary>
        /// An appended leaf writes the commitment and, with the pool state, the root; not the tree's node rows, which
        /// nothing reads and which made every leaf cost the whole tree (round 32).
        /// </summary>
        [Fact]
        public void ShieldedMerkleStore_PersistsPoolState_NotNodeRows()
        {
            var store = new ShieldedMerkleStore("VFX", _db);
            var r = new byte[32];
            Array.Fill(r, (byte)11);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            int pc = PlonkNative.pedersen_commit(100, r, g1);
            Assert.Equal(PlonkNative.Success, pc);

            store.AppendG1Commitment(g1, 1, 200);
            store.UpdatePoolStateRoot(1, 100m, 1);

            var nodes = _db.GetCollection<MerkleTreeNodeRecord>(PrivacyDbContext.PRIV_MERKLE_NODES);
            Assert.Equal(0, nodes.Count());
            Assert.Equal(1, _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS).Count());
            var pool = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE);
            var st = pool.FindOne(x => x.AssetType == "VFX");
            Assert.NotNull(st);
            Assert.False(string.IsNullOrEmpty(st.CurrentMerkleRoot));
        }

        [Fact]
        public void NullifierService_UniqueConstraint_Respected()
        {
            const string n = "bnVsbGlmLXRlc3Q=";
            Assert.True(NullifierService.TryRecordNullifier(n, "VFX", 1, 1, _db));
            Assert.False(NullifierService.TryRecordNullifier(n, "VFX", 1, 2, _db));
            Assert.True(NullifierService.IsNullifierSpentInDb(n, "VFX", _db));
        }

        [Fact]
        public void PlonkNative_Verify_IsStub()
        {
            if ((PlonkNative.plonk_capabilities() & PlonkNative.CapV1Circuits) != 0) return; // another test loaded the real v1 params into the process-global native state
            int code = PlonkNative.plonk_verify(0, Array.Empty<byte>(), 0, Array.Empty<byte>(), 0);
            Assert.Equal(PlonkNative.ErrNotImplemented, code);
        }

        [Fact]
        public void PLONKSetup_IsProofVerificationNotImplemented()
        {
            if ((PlonkNative.plonk_capabilities() & PlonkNative.CapV1Circuits) != 0) return; // another test loaded the real v1 params into the process-global native state
            PLONKSetup.RefreshVerificationCapability();
            Assert.False(PLONKSetup.IsProofVerificationImplemented);
            Assert.False(PLONKSetup.IsProofProvingImplemented);
        }

        [Fact]
        public void PrivateTxPlonkV0_TryPopulate_NoProveCap_LeavesTxUnchanged()
        {
            PLONKSetup.RefreshVerificationCapability();
            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                MerkleRootB64 = Convert.ToBase64String(new byte[32]),
                Fee = Globals.PrivateTxFixedFee,
                NullsB64 = { Convert.ToBase64String(new byte[32]), Convert.ToBase64String(new byte[32]) },
                Outs =
                {
                    new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(new byte[PlonkNative.G1CompressedSize]) },
                    new PrivateShieldedOutput { Index = 1, CommitmentB64 = Convert.ToBase64String(new byte[PlonkNative.G1CompressedSize]) }
                }
            };
            var tx = new Transaction
            {
                TransactionType = TransactionType.VFX_PRIVATE_TRANSFER,
                Amount = 0,
                Data = PrivateTxPayloadCodec.SerializeToJson(payload)
            };
            tx.BuildPrivate();
            var hashBefore = tx.Hash;
            var dataBefore = tx.Data;
            Assert.True(PrivateTxPlonkV0.TryPopulateV0Proofs(tx, out var err), err);
            Assert.Null(err);
            Assert.Equal(dataBefore, tx.Data);
            Assert.Equal(hashBefore, tx.Hash);
        }

        [Fact]
        public void PlonkProverV0_TryProve_WithoutVxplnk02_ReturnsNotImplemented()
        {
            var pi = new byte[240]; // valid Transfer VFXPI1 length; content irrelevant without params
            var magic = System.Text.Encoding.ASCII.GetBytes("VFXPI1");
            Buffer.BlockCopy(magic, 0, pi, 0, 6);
            pi[6] = 1;
            pi[7] = (byte)PlonkCircuitType.Transfer;
            var code = PlonkProverV0.TryProve(PlonkCircuitType.Transfer, pi, out var proof);
            Assert.Equal(PlonkNative.ErrNotImplemented, code);
            Assert.Null(proof);
        }

        [Fact]
        public void PlonkProofVerifier_VerifyRaw_InvalidPublicInputs_IsNativeError()
        {
            if ((PlonkNative.plonk_capabilities() & PlonkNative.CapV1Circuits) != 0) return; // another test loaded the real v1 params into the process-global native state
            var r = PlonkProofVerifier.VerifyRaw(PlonkCircuitType.Transfer, new byte[] { 1 }, new byte[] { 2 }, PlonkRules.Original);
            Assert.Equal(PlonkVerifyResult.NativeError, r);
        }

        [Fact]
        public void PlonkProofVerifier_VerifyRaw_ValidPi_CryptoStillStub()
        {
            if ((PlonkNative.plonk_capabilities() & PlonkNative.CapV1Circuits) != 0) return; // another test loaded the real v1 params into the process-global native state
            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                MerkleRootB64 = Convert.ToBase64String(new byte[32]),
                Fee = Globals.PrivateTxFixedFee,
                NullsB64 = { Convert.ToBase64String(new byte[32]), Convert.ToBase64String(new byte[32]) },
                Outs =
                {
                    new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(new byte[PlonkNative.G1CompressedSize]) },
                    new PrivateShieldedOutput { Index = 1, CommitmentB64 = Convert.ToBase64String(new byte[PlonkNative.G1CompressedSize]) }
                }
            };
            var tx = new Transaction { TransactionType = TransactionType.VFX_PRIVATE_TRANSFER, Amount = 0 };
            Assert.True(PlonkPublicInputsV1.TryBuild(tx, payload, out var pi, out var err), err);
            var r = PlonkProofVerifier.VerifyRaw(PlonkCircuitType.Transfer, new byte[] { 1 }, pi, PlonkRules.Original);
            Assert.Equal(PlonkVerifyResult.NotImplemented, r);
        }

        [Fact]
        public void PlonkPublicInputsV1_BuildsTransferBlob()
        {
            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                MerkleRootB64 = Convert.ToBase64String(new byte[32]),
                Fee = Globals.PrivateTxFixedFee,
                NullsB64 = { Convert.ToBase64String(new byte[32]), Convert.ToBase64String(new byte[32]) },
                Outs =
                {
                    new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(new byte[PlonkNative.G1CompressedSize]) },
                    new PrivateShieldedOutput { Index = 1, CommitmentB64 = Convert.ToBase64String(new byte[PlonkNative.G1CompressedSize]) }
                }
            };
            var tx = new Transaction { TransactionType = TransactionType.VFX_PRIVATE_TRANSFER, Amount = 0 };
            Assert.True(PlonkPublicInputsV1.TryBuild(tx, payload, out var pi, out var err), err);
            Assert.True(pi.Length > 32);
        }

        /// <summary>
        /// A node's own setting does not change a verdict: before the proof-rules height a proofless private transfer
        /// passes on every node, the flag set or not (round 32). From the height every node requires the proof.
        /// </summary>
        [Fact]
        public void PlonkProofVerifier_EnforcePlonkProofsForZk_DoesNotChangeAVerdict()
        {
            var prev = Globals.EnforcePlonkProofsForZk;
            try
            {
                Globals.EnforcePlonkProofsForZk = true;
                var payload = new PrivateTxPayload { Asset = "VFX", Fee = Globals.PrivateTxFixedFee };
                var tx = new Transaction { TransactionType = TransactionType.VFX_PRIVATE_TRANSFER };
                var r = PlonkProofVerifier.TryValidatePrivateProofs(tx, payload, blockDownloads: false, height: Globals.PrivateTxProofRulesHeight - 1);
                Assert.True(r.ok, r.message);
            }
            finally
            {
                Globals.EnforcePlonkProofsForZk = prev;
            }
        }

        [Fact]
        public void CommitmentMerkleTree_InclusionProof_RoundTrips()
        {
            var store = new ShieldedMerkleStore("VFX", _db);
            for (var i = 0; i < 3; i++)
            {
                var r = new byte[32];
                r[0] = (byte)(i + 1);
                var g1 = new byte[PlonkNative.G1CompressedSize];
                Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit((ulong)(10 + i), r, g1));
                store.AppendG1Commitment(g1, 1, 100 + i);
            }

            Assert.True(store.TryGetInclusionProof(1, out var proof, out var root));
            var rec1 = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS)
                .FindOne(x => x.AssetType == "VFX" && x.TreePosition == 1);
            Assert.NotNull(rec1);
            var leaf = CommitmentMerkleTree.LeafDigestLegacy(Convert.FromBase64String(rec1!.Commitment));

            Assert.True(CommitmentMerkleTree.VerifyInclusionProof(leaf, 1, 3, proof, root));
            Assert.Equal(0, PrivacyMerklePolicy.GetExpectedProofSizeBytes(1));
            Assert.Equal(32 * 2, PrivacyMerklePolicy.GetExpectedProofSizeBytes(3));
        }

        [Fact]
        public void PlonkNative_PedersenCommitmentAdd_Succeeds()
        {
            var r1 = new byte[32];
            r1[0] = 9;
            var r2 = new byte[32];
            r2[0] = 11;
            var c1 = new byte[PlonkNative.G1CompressedSize];
            var c2 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(5, r1, c1));
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(7, r2, c2));
            var sum = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commitment_add(c1, c2, sum));
        }

        [Fact]
        public async Task PrivacyDbRebuildService_RebuildMerkleFromDb_Works()
        {
            var store = new ShieldedMerkleStore("VFX", _db);
            var r = new byte[32];
            Array.Fill(r, (byte)2);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(1, r, g1));
            store.AppendG1Commitment(g1, 1, 1);

            var (ok, msg) = await PrivacyDbRebuildService.TryRebuildMerkleStateFromDbAsync("VFX", _db);
            Assert.True(ok, msg);
            Assert.Contains("commitments=1", msg);
        }

        [Fact]
        public void ShieldedAddressCodec_RoundTrip_EncodeDecode()
        {
            var key = new byte[ShieldedAddressConstants.EncryptionKeyLength];
            for (var i = 0; i < key.Length; i++)
                key[i] = (byte)(i + 1);

            var addr = ShieldedAddressCodec.EncodeEncryptionKey(key);
            Assert.StartsWith(ShieldedAddressConstants.Prefix, addr, StringComparison.Ordinal);

            Assert.True(ShieldedAddressCodec.TryDecodeEncryptionKey(addr, out var decoded, out var err), err);
            Assert.NotNull(decoded);
            Assert.Equal(key, decoded);
            Assert.True(ShieldedAddressCodec.IsWellFormed(addr));
        }

        [Fact]
        public void ShieldedAddressCodec_TryDecode_RejectsWrongPrefix()
        {
            var key = new byte[ShieldedAddressConstants.EncryptionKeyLength];
            Array.Fill(key, (byte)7);
            var good = ShieldedAddressCodec.EncodeEncryptionKey(key);
            var bad = "zbx_" + good.Substring(ShieldedAddressConstants.Prefix.Length);
            Assert.False(ShieldedAddressCodec.TryDecodeEncryptionKey(bad, out _, out var e));
            Assert.Contains("zfx_", e, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ShieldedAddressCodec_TryDecode_RejectsBadChecksum()
        {
            var key = new byte[ShieldedAddressConstants.EncryptionKeyLength];
            Array.Fill(key, (byte)42);
            var good = ShieldedAddressCodec.EncodeEncryptionKey(key);
            var last = good[^1];
            var tampered = good[..^1] + (char)(last == '1' ? '2' : '1');
            Assert.False(ShieldedAddressCodec.TryDecodeEncryptionKey(tampered, out _, out var e));
            Assert.NotNull(e);
        }

        [Fact]
        public void ShieldedAddressCodec_Encode_ThrowsOnWrongKeyLength()
        {
            Assert.Throws<ArgumentException>(() => ShieldedAddressCodec.EncodeEncryptionKey(new byte[32]));
        }

        [Fact]
        public void AddressValidateUtility_AcceptsWellFormedZfx()
        {
            var key = new byte[ShieldedAddressConstants.EncryptionKeyLength];
            Array.Fill(key, (byte)0xab);
            var addr = ShieldedAddressCodec.EncodeEncryptionKey(key);
            Assert.True(AddressValidateUtility.ValidateAddress(addr));
        }

        [Fact]
        public void AddressValidateUtility_RejectsMalformedZfx()
        {
            Assert.False(AddressValidateUtility.ValidateAddress("zfx_notbase58!!!"));
            Assert.False(AddressValidateUtility.ValidateAddress("zfx_"));
        }

        [Fact]
        public void ShieldedHdDerivation_Path_AndAddress_AreDeterministic()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var path = ShieldedHdDerivation.FormatDerivationPath(ShieldedAddressConstants.DefaultBip44CoinType, 0);
            Assert.Equal("m/44'/889'/0'/1'/0'", path);

            var addr1 = ShieldedHdDerivation.DeriveZfxAddress(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 0);
            var addr2 = ShieldedHdDerivation.DeriveZfxAddress(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 0);
            Assert.Equal(addr1, addr2);
            Assert.True(ShieldedAddressCodec.TryDecodeEncryptionKey(addr1, out var ek, out _), ek!.Length.ToString());
            Assert.Equal(ShieldedAddressConstants.EncryptionKeyLength, ek!.Length);
            Assert.NotEqual(addr1, ShieldedHdDerivation.DeriveZfxAddress(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 1));
        }

        [Fact]
        public void ShieldedNoteEncryption_SealAndOpen_RoundTrip()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 2);
            var sealedBytes = ShieldedNoteEncryption.SealUtf8("hello-shielded", m.ZfxAddress);
            Assert.True(ShieldedNoteEncryption.TryOpenUtf8(sealedBytes, m.EncryptionPrivateKey32, out var text, out var err), err);
            Assert.Equal("hello-shielded", text);
        }

        [Fact]
        public void PrivateTxPayload_TryValidateStructure_RejectsNullsWithoutSpentPositions()
        {
            var p = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "z2z",
                NullsB64 = { Convert.ToBase64String(new byte[32]) }
            };
            Assert.False(p.TryValidateStructure(out var err));
            Assert.Contains("spent_tree_positions", err ?? "");
        }

        [Fact]
        public void PrivateTxPayload_TryValidateStructure_RejectsPartialVfxFeeLeg()
        {
            var p = new PrivateTxPayload
            {
                Version = 1,
                Asset = "VBTC:x",
                Kind = "private_transfer",
                FeeInputNullifierB64 = Convert.ToBase64String(new byte[32]),
                FeeTreeMerkleRoot = null,
                FeeInputSpentTreePosition = null
            };
            Assert.False(p.TryValidateStructure(out var err));
            Assert.Contains("fee leg", err ?? "", StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void PrivateTxPayload_TryValidateStructure_RejectsShortNote()
        {
            var r = new byte[32];
            Array.Fill(r, (byte)1);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(1, r, g1));
            var p = new PrivateTxPayload
            {
                Asset = "VFX",
                Outs =
                {
                    new PrivateShieldedOutput
                    {
                        Index = 0,
                        CommitmentB64 = Convert.ToBase64String(g1),
                        EncryptedNoteB64 = Convert.ToBase64String(new byte[20])
                    }
                }
            };
            Assert.False(p.TryValidateStructure(out _));
        }

        [Fact]
        public void ShieldedRecoveryScanService_FindsNoteInBlock()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 3);
            var note = ShieldedNoteEncryption.SealUtf8("scan-me", m.ZfxAddress);

            var r = new byte[32];
            Array.Fill(r, (byte)2);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(2, r, g1));

            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "z2z",
                Outs =
                {
                    new PrivateShieldedOutput
                    {
                        Index = 0,
                        CommitmentB64 = Convert.ToBase64String(g1),
                        EncryptedNoteB64 = Convert.ToBase64String(note)
                    }
                },
                NullsB64 = { Convert.ToBase64String(new byte[32]) },
                SpentCommitmentTreePositions = { 0L },
                Fee = Globals.PrivateTxFixedFee
            };
            Assert.True(payload.TryValidateStructure(out var ve), ve);
            var tx = new Transaction { Data = JsonConvert.SerializeObject(payload) };
            var block = new Block { Height = 1, Transactions = new List<Transaction> { tx } };
            var hits = ShieldedRecoveryScanService.ScanBlocksForNotes(new[] { block }, m.EncryptionPrivateKey32).ToList();
            Assert.Single(hits);
            Assert.Equal("scan-me", System.Text.Encoding.UTF8.GetString(hits[0].Plaintext));
        }

        [Fact]
        public void ShieldedSpendingKeyProtector_RoundTrip()
        {
            var key = new byte[32];
            RandomNumberGenerator.Fill(key);
            var blob = ShieldedSpendingKeyProtector.Protect(key, "testpassword123");
            Assert.True(ShieldedSpendingKeyProtector.TryUnprotect(blob, "testpassword123", out var back, out _), "unwrap");
            Assert.Equal(key, back);
        }

        [Fact]
        public void ShieldedWalletService_UpsertAndFind_WorksOnPrivacyDb()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 4);
            var w = ShieldedWalletService.CreateFromKeyMaterial(m, "VFX_test_transparent", "walletpass123456");
            ShieldedWalletService.Upsert(w, _db);
            var loaded = ShieldedWalletService.FindByZfxAddress(m.ZfxAddress, _db);
            Assert.NotNull(loaded);
            Assert.True(ShieldedWalletService.TryUnwrapSpendingBundle(loaded!, "walletpass123456", out var spend, out var enc, out var uerr), uerr);
            Assert.Equal(m.SpendingKey32, spend);
            Assert.Equal(m.EncryptionPrivateKey32, enc);
        }

        [Fact]
        public void PrivateTxPayloadCodec_DecodesJsonAndBase64()
        {
            var inner = "{\"v\":1,\"asset\":\"VFX\",\"outs\":[{\"i\":0,\"c\":\"dGVzdA==\"}]}";
            Assert.True(PrivateTxPayloadCodec.TryDecode(inner, out var p1, out _), "json");
            Assert.NotNull(p1);
            Assert.Equal("VFX", p1!.Asset);

            var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(inner));
            Assert.True(PrivateTxPayloadCodec.TryDecode(b64, out var p2, out _), "b64");
            Assert.Equal("VFX", p2!.Asset);
        }

        /// <summary>
        /// The rebuild replayed a block's private transactions sorted by sender while application takes the block's order:
        /// outputs took other tree positions, the rebuilt root differed from every live node's, and the rebuilt node
        /// refused every later private spend (fifth review, round 21).
        /// </summary>
        [Fact]
        public async Task PrivacyDbRebuild_ReplaysABlockInItsOwnOrder()
        {
            Transaction Shield(string from, byte seed)
            {
                var r = new byte[32];
                Array.Fill(r, seed);
                var g = new byte[PlonkNative.G1CompressedSize];
                Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(seed, r, g));
                var tx = new Transaction
                {
                    Timestamp = 99, FromAddress = from, ToAddress = PrivacyConstants.ShieldedPoolAddress, Amount = 1.0m, Fee = 0.000003m, Nonce = 0,
                    TransactionType = TransactionType.VFX_SHIELD, Signature = "sig",
                    Data = JsonConvert.SerializeObject(new PrivateTxPayload { Asset = "VFX", Kind = "t2z", Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g) } } }),
                };
                tx.BuildPrivate();
                return tx;
            }
            var later = Shield("VFX_ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ", 3);   // first in the block, last by sender
            var earlier = Shield("VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", 4);
            var (ok, msg) = await PrivacyDbRebuildService.TryReplayPrivateBlocksAsync(new[] { new Block { Height = 2, Transactions = new List<Transaction> { later, earlier } } }, _db);
            Assert.True(ok, msg);
            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            string Out(Transaction t) => PrivateTxPayloadCodec.TryDecode(t.Data, out var p, out _) ? p!.Outs[0].CommitmentB64 : "";
            var laterOut = Out(later);
            var earlierOut = Out(earlier);
            var first = commitments.FindOne(c => c.Commitment == laterOut);
            var second = commitments.FindOne(c => c.Commitment == earlierOut);
            Assert.True(first.TreePosition < second.TreePosition);
        }

        /// <summary>
        /// History can hold a VFX shield whose asset is spelled "vfx" (before the rules fixed it): the rebuild rooted it as
        /// its own legacy pool over the VFX pool's leaves (the store ignores case) and overwrote the VFX root (round 22).
        /// </summary>
        [Fact]
        public async Task PrivacyDbRebuild_RootsEachPoolOnce_WhateverItsSpellingInHistory()
        {
            Transaction Shield(string asset, byte seed)
            {
                var r = new byte[32];
                Array.Fill(r, seed);
                var g = new byte[PlonkNative.G1CompressedSize];
                Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(seed, r, g));
                var tx = new Transaction
                {
                    Timestamp = 99, FromAddress = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", ToAddress = PrivacyConstants.ShieldedPoolAddress, Amount = 1.0m, Fee = 0.000003m, Nonce = 0,
                    TransactionType = TransactionType.VFX_SHIELD, Signature = "sig",
                    Data = JsonConvert.SerializeObject(new PrivateTxPayload { Asset = asset, Kind = "t2z", Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g) } } }),
                };
                tx.BuildPrivate();
                return tx;
            }
            var blocks = new[] { new Block { Height = 2, Transactions = new List<Transaction> { Shield("VFX", 5) } } };
            Assert.True((await PrivacyDbRebuildService.TryReplayPrivateBlocksAsync(blocks, _db)).Success);
            var root = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VFX")!.CurrentMerkleRoot;
            var withVariant = new[] { blocks[0], new Block { Height = 3, Transactions = new List<Transaction> { Shield("vfx", 6) } } };
            Assert.True((await PrivacyDbRebuildService.TryReplayPrivateBlocksAsync(withVariant, _db)).Success);
            var rows = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindAll().Where(x => string.Equals(x.AssetType, "VFX", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Single(rows);
            Assert.NotEqual(root, rows[0].CurrentMerkleRoot);                                // rooted once, over both leaves, in its own shape
            var single = new ShieldedMerkleStore("VFX", _db, false);
            single.LoadLeavesFromCommitments();
            Assert.Equal(2, single.LeafDigests.Count);
        }

        [Fact]
        public async Task PrivacyDbRebuildService_ReplayFromSyntheticBlocks_Works()
        {
            var r0 = new byte[32];
            Array.Fill(r0, (byte)1);
            var g0 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(1, r0, g0));
            var shieldPayload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "t2z",
                Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g0) } }
            };
            var shieldTx = new Transaction
            {
                Timestamp = 99,
                FromAddress = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 5.0m,
                Fee = 0.000003m,
                Nonce = 0,
                TransactionType = TransactionType.VFX_SHIELD,
                Signature = "sig",
                Data = JsonConvert.SerializeObject(shieldPayload)
            };
            shieldTx.BuildPrivate();

            var r = new byte[32];
            Array.Fill(r, (byte)2);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(2, r, g1));

            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "z2z",
                Outs =
                {
                    new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g1) }
                },
                NullsB64 = { Convert.ToBase64String(new byte[32]) },
                SpentCommitmentTreePositions = { 0L },
                Fee = Globals.PrivateTxFixedFee
            };
            var json = JsonConvert.SerializeObject(payload);

            var tx = new Transaction
            {
                Timestamp = 100,
                FromAddress = PrivacyConstants.ShieldedPoolAddress,
                ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 0,
                Fee = 0,
                Nonce = 0,
                TransactionType = TransactionType.VFX_PRIVATE_TRANSFER,
                Signature = PrivacyConstants.PlonkSignatureSentinel,
                Data = json
            };
            tx.BuildPrivate();

            var blockShield = new Block { Height = 2, Transactions = new List<Transaction> { shieldTx } };
            var blockSpend = new Block { Height = 3, Transactions = new List<Transaction> { tx } };

            var (ok, msg) = await PrivacyDbRebuildService.TryReplayPrivateBlocksAsync(new[] { blockShield, blockSpend }, _db);
            Assert.True(ok, msg);

            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            Assert.Equal(2, commitments.Count(x => x.AssetType == "VFX"));

            var nulls = _db.GetCollection<NullifierRecord>(PrivacyDbContext.PRIV_NULLIFIERS);
            Assert.Equal(1, nulls.Count(x => x.AssetType == "VFX"));

            var pool = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VFX");
            Assert.NotNull(pool);
            Assert.Equal(5.0m - Globals.PrivateTxFixedFee, pool!.TotalShieldedSupply);
        }

        [Fact]
        public async Task PrivacyDbRebuildService_Replay_MarksCommitmentSpentWhenNullifierWithPosition()
        {
            var r1 = new byte[32];
            Array.Fill(r1, (byte)2);
            var g1Shield = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(1, r1, g1Shield));

            var shieldPayload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "t2z",
                Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g1Shield) } }
            };
            var shieldTx = new Transaction
            {
                Timestamp = 100,
                FromAddress = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 1.0m,
                Fee = 0.000003m,
                Nonce = 0,
                TransactionType = TransactionType.VFX_SHIELD,
                Signature = "sig",
                Data = JsonConvert.SerializeObject(shieldPayload)
            };
            shieldTx.BuildPrivate();

            var r2 = new byte[32];
            Array.Fill(r2, (byte)3);
            var g1Out = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(2, r2, g1Out));

            var spendPayload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "z2z",
                Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g1Out) } },
                NullsB64 = { Convert.ToBase64String(new byte[32]) },
                SpentCommitmentTreePositions = { 0L }
            };
            var spendTx = new Transaction
            {
                Timestamp = 101,
                FromAddress = PrivacyConstants.ShieldedPoolAddress,
                ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 0,
                Fee = 0,
                Nonce = 0,
                TransactionType = TransactionType.VFX_PRIVATE_TRANSFER,
                Signature = PrivacyConstants.PlonkSignatureSentinel,
                Data = JsonConvert.SerializeObject(spendPayload)
            };
            spendTx.BuildPrivate();

            var blockShield = new Block { Height = 3, Transactions = new List<Transaction> { shieldTx } };
            var blockSpend = new Block { Height = 4, Transactions = new List<Transaction> { spendTx } };

            var (ok, msg) = await PrivacyDbRebuildService.TryReplayPrivateBlocksAsync(new[] { blockShield, blockSpend }, _db);
            Assert.True(ok, msg);

            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            var leaf0 = commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 0);
            Assert.NotNull(leaf0);
            Assert.True(leaf0!.IsSpent, "commitment at position 0 should be marked spent after nullifier + spent_tree_positions");
            var leaf1 = commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 1);
            Assert.NotNull(leaf1);
            Assert.False(leaf1!.IsSpent);
        }

        [Fact]
        public async Task PrivateTxLedgerService_AppendsCommitmentsToPrivacyDb()
        {
            var r = new byte[32];
            Array.Fill(r, (byte)7);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(3, r, g1));

            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "t2z",
                Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g1) } }
            };
            var json = JsonConvert.SerializeObject(payload);
            var tx = new Transaction
            {
                Timestamp = 50,
                FromAddress = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 1.0m,
                Fee = 0.000003m,
                Nonce = 0,
                TransactionType = TransactionType.VFX_SHIELD,
                Signature = "sig",
                Data = json
            };
            tx.BuildPrivate();

            var block = new Block { Height = 9, StateRoot = "sr", Transactions = new List<Transaction>() };
            await PrivateTxLedgerService.ApplyBlockTransactionAsync(tx, block, _db);

            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            Assert.Equal(1, commitments.Count(x => x.AssetType == "VFX"));

            var pool = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VFX");
            Assert.NotNull(pool);
            Assert.Equal(1.0m, pool!.TotalShieldedSupply);
        }

        [Fact]
        public void MempoolNullifierTracker_BlocksDoubleSpendInMempool()
        {
            var n = Convert.ToBase64String(new byte[32]);
            var nulls = new List<string> { n };
            try
            {
                Assert.True(MempoolNullifierTracker.TryRegisterForMempool("tx-a", "VFX", nulls, out var e1), e1);
                Assert.False(MempoolNullifierTracker.TryRegisterForMempool("tx-b", "VFX", nulls, out _), "second tx same nullifier");
                MempoolNullifierTracker.ReleaseClaimsForTxHash("tx-a");
                Assert.True(MempoolNullifierTracker.TryRegisterForMempool("tx-b", "VFX", nulls, out var e2), e2);
            }
            finally
            {
                MempoolNullifierTracker.ReleaseClaimsForTxHash("tx-a");
                MempoolNullifierTracker.ReleaseClaimsForTxHash("tx-b");
            }
        }

        [Fact]
        public void MempoolNullifierTracker_BlockScopedSet_RejectsDuplicate()
        {
            var r = new byte[32];
            r[0] = 9;
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(1, r, g1));
            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "z2z",
                Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g1) } },
                NullsB64 = { Convert.ToBase64String(new byte[32]) },
                SpentCommitmentTreePositions = { 0L },
                Fee = Globals.PrivateTxFixedFee
            };
            var json = JsonConvert.SerializeObject(payload);
            var tx = new Transaction
            {
                Timestamp = 1,
                FromAddress = PrivacyConstants.ShieldedPoolAddress,
                ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 0,
                Fee = 0,
                Nonce = 0,
                TransactionType = TransactionType.VFX_PRIVATE_TRANSFER,
                Signature = PrivacyConstants.PlonkSignatureSentinel,
                Data = json
            };
            tx.BuildPrivate();

            var set = new HashSet<string>();
            Assert.True(MempoolNullifierTracker.TryAddBlockScopedNullifiers(tx, set, out _));
            Assert.False(MempoolNullifierTracker.TryAddBlockScopedNullifiers(tx, set, out _), "same nullifier twice in block");
        }

        [Fact]
        public void ShieldedPlainNoteCodec_RoundTrip()
        {
            var r = new byte[32];
            RandomNumberGenerator.Fill(r);
            var note = new ShieldedPlainNote
            {
                Amount = 1.234m,
                RandomnessB64 = Convert.ToBase64String(r),
                AssetType = "VFX",
                Memo = "m"
            };
            var bytes = ShieldedPlainNoteCodec.SerializeToUtf8Bytes(note);
            Assert.True(ShieldedPlainNoteCodec.TryDeserializeUtf8(bytes, out var back, out var err), err);
            Assert.Equal(note.Amount, back!.Amount);
            Assert.Equal(note.RandomnessB64, back.RandomnessB64);
            Assert.Equal(note.AssetType, back.AssetType);
            Assert.Equal(note.Memo, back.Memo);
        }

        [Fact]
        public void CommitmentSelectionService_SelectsSmallestSufficient()
        {
            var a = new UnspentCommitment { Amount = 0.5m, TreePosition = 0, Commitment = "YQ==" };
            var b = new UnspentCommitment { Amount = 2.0m, TreePosition = 1, Commitment = "Yg==" };
            var fee = Globals.PrivateTxFixedFee;
            Assert.True(CommitmentSelectionService.TrySelectInputs(new[] { a, b }, 1.0m + fee, out var sel, out var ch, out var e1), e1);
            Assert.Single(sel);
            Assert.Equal(1, sel[0].TreePosition);
            Assert.Equal(2.0m - 1.0m - fee, ch);

            Assert.True(CommitmentSelectionService.TrySelectInputs(new[] { a, b }, 0.2m + fee, out var sel2, out var ch2, out var e2), e2);
            Assert.Single(sel2);
            Assert.Equal(0, sel2[0].TreePosition);
        }

        [Fact]
        public void VfxPrivateTransactionBuilder_Shield_ProducesValidPayload()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 5);
            Assert.True(VfxPrivateTransactionBuilder.TryBuildShield(
                "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                2.5m,
                0.000003m,
                0,
                1000,
                m.ZfxAddress,
                "hello",
                out var tx,
                out var err,
                _db), err);
            Assert.NotNull(tx);
            Assert.True(PrivateTxPayloadCodec.TryDecode(tx!.Data, out var p, out _), "decode");
            Assert.True(p!.TryValidateStructure(out var ve), ve);
            Assert.Single(p.Outs);
            Assert.NotNull(p.Outs[0].EncryptedNoteB64);
            Assert.True(ShieldedNoteEncryption.TryOpen(Convert.FromBase64String(p.Outs[0].EncryptedNoteB64!), m.EncryptionPrivateKey32, out var plain, out _), "open");
            Assert.True(ShieldedPlainNoteCodec.TryDeserializeUtf8(plain!, out var sn, out _), "json");
            Assert.Equal(2.5m, sn!.Amount);
        }

        [Fact]
        public void VfxPrivateTransactionBuilder_PrivateTransfer_BuildsNullifiersAndFee()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var keys = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 7);
            var recv = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 8);

            Assert.True(PrivacyPedersenAmount.TryCommitAmount(10m, out var r32, out var g1, out var pcErr), pcErr);
            var inp = new UnspentCommitment
            {
                Amount = 10m,
                TreePosition = 0,
                Commitment = Convert.ToBase64String(g1),
                AssetType = "VFX",
                Randomness = r32
            };

            Assert.True(VfxPrivateTransactionBuilder.TryBuildPrivateTransfer(
                new[] { inp },
                1.0m,
                recv.ZfxAddress,
                keys,
                2000,
                out var tx,
                out var err,
                _db), err);
            Assert.NotNull(tx);
            Assert.True(PrivateTxPayloadCodec.TryDecode(tx!.Data, out var p, out _), "decode");
            Assert.True(p!.TryValidateStructure(out var ve), ve);
            Assert.Single(p.NullsB64);
            Assert.Equal(Globals.PrivateTxFixedFee, p.Fee);
            Assert.True(p.Outs.Count is >= 1 and <= 2);
        }

        [Fact]
        public void PrivateTxPayloadCodec_SerializeRoundTrip()
        {
            var p = new PrivateTxPayload { Version = 1, Asset = "VFX", Kind = "z2z", Fee = Globals.PrivateTxFixedFee };
            var json = PrivateTxPayloadCodec.SerializeToJson(p);
            Assert.True(PrivateTxPayloadCodec.TryDecode(json, out var p2, out _), "decode");
            Assert.Equal(Globals.PrivateTxFixedFee, p2!.Fee);
        }

        [Fact]
        public void ShieldedRecoveryScanService_FindsStructuredPlainNote()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 6);
            var r = new byte[32];
            Array.Fill(r, (byte)4);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(9, r, g1));
            var plain = PrivacyPedersenAmount.CreatePlainNote(9m, r, "VFX");
            var sealedN = ShieldedNoteEncryption.SealPlainNote(plain, m.ZfxAddress);
            var payload = new PrivateTxPayload
            {
                Asset = "VFX",
                Kind = "z2z",
                Outs =
                {
                    new PrivateShieldedOutput
                    {
                        Index = 0,
                        CommitmentB64 = Convert.ToBase64String(g1),
                        EncryptedNoteB64 = Convert.ToBase64String(sealedN)
                    }
                },
                Fee = Globals.PrivateTxFixedFee
            };
            var tx = new Transaction { Data = JsonConvert.SerializeObject(payload) };
            var block = new Block { Height = 2, Transactions = new List<Transaction> { tx } };
            var hits = ShieldedRecoveryScanService.ScanBlocksForPlainNotes(new[] { block }, m.EncryptionPrivateKey32).ToList();
            Assert.Single(hits);
            Assert.Equal(9m, hits[0].Note.Amount);
        }

        [Fact]
        public void VbtcPrivacyAsset_FormatAndMatch()
        {
            var k = VbtcPrivacyAsset.FormatAssetKey("sc-uid-1");
            Assert.Equal("VBTC:sc-uid-1", k);
            Assert.True(VbtcPrivacyAsset.TryParseContractUid(k, out var uid));
            Assert.Equal("sc-uid-1", uid);
            Assert.True(VbtcPrivacyAsset.MatchesContract(k, "sc-uid-1"));
        }

        [Fact]
        public void VbtcPrivateTransactionBuilder_Shield_ProducesValidPayload()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 11);
            Assert.True(VbtcPrivateTransactionBuilder.TryBuildShield(
                "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                "test-sc-uid",
                0.00002m,
                0.000003m,
                0,
                1000,
                m.ZfxAddress,
                null,
                out var tx,
                out var err,
                _db), err);
            Assert.NotNull(tx);
            Assert.True(PrivateTxPayloadCodec.TryDecode(tx!.Data, out var p, out _), "decode");
            Assert.True(p!.TryValidateStructure(out var ve), ve);
            Assert.Equal("VBTC:test-sc-uid", p.Asset);
            Assert.Equal("test-sc-uid", p.VbtcContractUid);
        }

        [Fact]
        public async Task PrivateTxLedgerService_VbtcShield_UpdatesPoolSupply()
        {
            var r = new byte[32];
            Array.Fill(r, (byte)13);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(1, r, g1));
            var amt = 0.00002m;
            var payload = new PrivateTxPayload
            {
                Asset = "VBTC:mycontract",
                Kind = "t2z",
                VbtcContractUid = "mycontract",
                VbtcTransparentAmount = amt,
                Outs = { new PrivateShieldedOutput { Index = 0, CommitmentB64 = Convert.ToBase64String(g1) } }
            };
            var json = JsonConvert.SerializeObject(payload);
            var tx = new Transaction
            {
                Timestamp = 50,
                FromAddress = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                ToAddress = PrivacyConstants.ShieldedPoolAddress,
                Amount = 0,
                Fee = 0.000003m,
                Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_SHIELD,
                Signature = "sig",
                Data = json
            };
            tx.BuildPrivate();
            var block = new Block { Height = 11, StateRoot = "sr", Transactions = new List<Transaction>() };
            await PrivateTxLedgerService.ApplyBlockTransactionAsync(tx, block, _db);
            var pool = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VBTC:mycontract");
            Assert.NotNull(pool);
            Assert.Equal(amt, pool!.TotalShieldedSupply);
        }

        [Fact]
        public void PrivateTransactionTypes_TakeWhilePrivateTxCap_PreservesOrderAndDropsExtraPrivate()
        {
            var txs = new List<Transaction>
            {
                new() { TransactionType = TransactionType.TX },
                new() { TransactionType = TransactionType.VFX_SHIELD },
                new() { TransactionType = TransactionType.VFX_UNSHIELD },
                new() { TransactionType = TransactionType.TX },
            };
            var capped = PrivateTransactionTypes.TakeWhilePrivateTxCap(txs, maxPrivate: 1);
            Assert.Equal(3, capped.Count);
            Assert.Equal(TransactionType.TX, capped[0].TransactionType);
            Assert.Equal(TransactionType.VFX_SHIELD, capped[1].TransactionType);
            Assert.Equal(TransactionType.TX, capped[2].TransactionType);
        }

        [Fact]
        public void ShieldedStateRoot_ComputeFromPools_IsDeterministic()
        {
            var pools = new[]
            {
                new ShieldedPoolState { AssetType = "VFX", CurrentMerkleRoot = "r1", TotalCommitments = 2, TotalShieldedSupply = 1.5m, LastUpdateHeight = 9 },
                new ShieldedPoolState { AssetType = "VBTC:u", CurrentMerkleRoot = "r2", TotalCommitments = 1, TotalShieldedSupply = 0.1m, LastUpdateHeight = 9 },
            };
            var a = ShieldedStateRoot.ComputeFromPools(pools);
            var b = ShieldedStateRoot.ComputeFromPools(pools.Reverse());
            Assert.Equal(a, b);
            Assert.False(string.IsNullOrEmpty(a));
        }

        [Fact]
        public void PlonkProofVerifier_TryValidatePrivateProofsInBlock_EmptyBlock_Ok()
        {
            var block = new Block { Transactions = new List<Transaction>() };
            var r = PlonkProofVerifier.TryValidatePrivateProofsInBlock(block, false);
            Assert.True(r.ok);
        }

        [Fact]
        public void Transaction_BuildPrivate_Shield_IsStableAcrossRepeatedCalls()
        {
            var tx = new Transaction
            {
                Timestamp = 1,
                TransactionType = TransactionType.VFX_SHIELD,
                Data = "{\"version\":1,\"asset\":\"VFX\"}",
                FromAddress = "VFX_FROM",
                Amount = 1.0m,
                Nonce = 2
            };
            var h1 = tx.BuildPrivate();
            var h2 = tx.BuildPrivate();
            Assert.Equal(h1, h2);
            Assert.Equal(h1, tx.Hash);
        }

        [Fact]
        public void VfxPrivateTransactionBuilder_Shield_PicksSeededPoolMerkleRoot()
        {
            var store = new ShieldedMerkleStore("VFX", _db);
            var r = new byte[32];
            Array.Fill(r, (byte)19);
            var g1 = new byte[PlonkNative.G1CompressedSize];
            Assert.Equal(PlonkNative.Success, PlonkNative.pedersen_commit(50, r, g1));
            store.AppendG1Commitment(g1, 1, 300);
            store.UpdatePoolStateRoot(1, 50m, 1);
            var pool = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VFX");
            Assert.NotNull(pool);
            var expectedRoot = pool!.CurrentMerkleRoot;

            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var m = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 5);
            Assert.True(VfxPrivateTransactionBuilder.TryBuildShield(
                "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                2.5m,
                0.000003m,
                0,
                1000,
                m.ZfxAddress,
                null,
                out var tx,
                out var err,
                _db), err);
            Assert.NotNull(tx);
            Assert.True(PrivateTxPayloadCodec.TryDecode(tx!.Data, out var p, out _), "decode");
            Assert.Equal(expectedRoot, p!.MerkleRootB64);
        }

        [Fact]
        public void PrivacyApiHelper_ViewOnlyWallet_CannotUnwrapSpendingKey()
        {
            var w = new ShieldedWallet
            {
                ShieldedAddress = "zfx_test",
                IsViewOnly = true,
                SpendingKey = null,
                ViewingKey = new byte[32]
            };
            Assert.False(PrivacyApiHelper.TryGetKeyMaterial(w, "pw", out _, out var e));
            Assert.NotNull(e);
            Assert.Contains("view-only", e, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Phase 9: builders + <see cref="PrivateTxLedgerService"/> on real <c>DB_Privacy</c> (no transparent <see cref="StateData"/>).</summary>
        [Fact]
        public async Task VfxPrivacyFlow_ShieldThenPrivateTransfer_UpdatesPoolAndNullifiers()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var alice = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 30);
            var bob = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 31);
            const string fromTransparent = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            const decimal shieldAmt = 10m;
            const decimal transparentFee = 0.000003m;

            Assert.True(VfxPrivateTransactionBuilder.TryBuildShield(
                    fromTransparent,
                    shieldAmt,
                    transparentFee,
                    0,
                    5000,
                    alice.ZfxAddress,
                    "integration",
                    out var shieldTx,
                    out var sErr,
                    _db),
                sErr);
            Assert.NotNull(shieldTx);

            var block1 = new Block { Height = 1000, StateRoot = "sr_a", Transactions = new List<Transaction>() };
            await PrivateTxLedgerService.ApplyBlockTransactionAsync(shieldTx!, block1, _db);

            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            var leaf0 = commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 0);
            Assert.NotNull(leaf0);
            Assert.False(leaf0!.IsSpent);

            var poolAfterShield = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VFX");
            Assert.NotNull(poolAfterShield);
            Assert.Equal(shieldAmt, poolAfterShield!.TotalShieldedSupply);

            var input = new UnspentCommitment
            {
                Commitment = leaf0.Commitment,
                AssetType = "VFX",
                Amount = shieldAmt,
                TreePosition = 0,
                IsSpent = false
            };

            const decimal payment = 4m;
            Assert.True(VfxPrivateTransactionBuilder.TryBuildPrivateTransfer(
                    new[] { input },
                    payment,
                    bob.ZfxAddress,
                    alice,
                    5001,
                    out var z2zTx,
                    out var zErr,
                    _db),
                zErr);
            Assert.NotNull(z2zTx);

            var block2 = new Block { Height = 1001, StateRoot = "sr_b", Transactions = new List<Transaction>() };
            await PrivateTxLedgerService.ApplyBlockTransactionAsync(z2zTx!, block2, _db);

            leaf0 = commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 0);
            Assert.NotNull(leaf0);
            Assert.True(leaf0!.IsSpent);

            Assert.NotNull(commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 1));
            Assert.NotNull(commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 2));

            var nulls = _db.GetCollection<NullifierRecord>(PrivacyDbContext.PRIV_NULLIFIERS);
            Assert.Equal(1, nulls.Count(x => x.AssetType == "VFX"));

            var poolAfterZ2Z = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VFX");
            Assert.NotNull(poolAfterZ2Z);
            var fee = Globals.PrivateTxFixedFee;
            Assert.Equal(shieldAmt - fee, poolAfterZ2Z!.TotalShieldedSupply);
        }

        /// <summary>Unshield leg uses <see cref="PrivateTxLedgerService.ApplyPrivacyStore"/> only (skips transparent <see cref="StateData"/> credit).</summary>
        [Fact]
        public void VfxPrivacyFlow_ShieldTransferUnshield_UpdatesPoolViaApplyPrivacyStore()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var alice = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 40);
            var bob = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 41);
            const string fromTransparent = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            const decimal shieldAmt = 10m;
            const decimal transparentFee = 0.000003m;
            const decimal payment = 4m;

            Assert.True(VfxPrivateTransactionBuilder.TryBuildShield(
                    fromTransparent,
                    shieldAmt,
                    transparentFee,
                    0,
                    6000,
                    alice.ZfxAddress,
                    null,
                    out var shieldTx,
                    out var sErr,
                    _db),
                sErr);
            var block1 = new Block { Height = 2000, StateRoot = "sr1", Transactions = new List<Transaction>() };
            PrivateTxLedgerService.ApplyBlockTransactionAsync(shieldTx!, block1, _db).GetAwaiter().GetResult();

            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            var leaf0 = commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 0);
            Assert.NotNull(leaf0);
            var input = new UnspentCommitment
            {
                Commitment = leaf0!.Commitment,
                AssetType = "VFX",
                Amount = shieldAmt,
                TreePosition = 0,
                IsSpent = false
            };

            Assert.True(VfxPrivateTransactionBuilder.TryBuildPrivateTransfer(
                    new[] { input },
                    payment,
                    bob.ZfxAddress,
                    alice,
                    6001,
                    out var z2zTx,
                    out var zErr,
                    _db),
                zErr);
            var block2 = new Block { Height = 2001, StateRoot = "sr2", Transactions = new List<Transaction>() };
            PrivateTxLedgerService.ApplyBlockTransactionAsync(z2zTx!, block2, _db).GetAwaiter().GetResult();

            var bobIn = new UnspentCommitment
            {
                Commitment = commitments.FindOne(x => x.AssetType == "VFX" && x.TreePosition == 1)!.Commitment,
                AssetType = "VFX",
                Amount = payment,
                TreePosition = 1,
                IsSpent = false
            };
            var f = Globals.PrivateTxFixedFee;
            var transparentOut = payment - f;
            Assert.True(VfxPrivateTransactionBuilder.TryBuildUnshield(
                    new[] { bobIn },
                    transparentOut,
                    "VFX_OUTAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                    bob,
                    6002,
                    out var unTx,
                    out var uErr,
                    _db),
                uErr);
            Assert.True(PrivateTxPayloadCodec.TryDecode(unTx!.Data, out var up, out _), "decode unshield");
            var block3 = new Block { Height = 2002, StateRoot = "sr3", Transactions = new List<Transaction>() };
            PrivateTxLedgerService.ApplyPrivacyStore(unTx, block3, up!, _db);

            var nulls = _db.GetCollection<NullifierRecord>(PrivacyDbContext.PRIV_NULLIFIERS);
            Assert.Equal(2, nulls.Count(x => x.AssetType == "VFX"));

            var pool = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == "VFX");
            Assert.NotNull(pool);
            Assert.Equal(shieldAmt - f - payment, pool!.TotalShieldedSupply);
        }

        [Fact]
        public void VbtcPrivacyAsset_PlainVfx_IsNotVbtcContract()
        {
            Assert.False(VbtcPrivacyAsset.TryParseContractUid("VFX", out _));
            Assert.False(VbtcPrivacyAsset.MatchesContract("VFX", "any"));
            Assert.False(VbtcPrivacyAsset.IsVbtcShieldedAsset("VFX"));
        }

        /// <summary>vBTC Z→Z with full VFX fee leg: fee nullifier, VFX commitment spent, change appended, supply reduced by fixed fee.</summary>
        [Fact]
        public async Task PrivateTxLedgerService_VbtcPrivateTransfer_WithVfxFeeLeg_UpdatesVfxPool()
        {
            const string seedHex = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40";
            var alice = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 50);
            var bob = ShieldedHdDerivation.DeriveShieldedKeyMaterial(seedHex, ShieldedAddressConstants.DefaultBip44CoinType, 51);
            const string fromTransparent = "VFX_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            const string vbtcUid = "fee-leg-sc";
            const decimal vfxShieldAmt = 10m;
            const decimal vbtcShieldAmt = 0.00005m;
            const decimal transparentFee = 0.000003m;
            const decimal payment = 0.00002m;

            Assert.True(VfxPrivateTransactionBuilder.TryBuildShield(
                    fromTransparent,
                    vfxShieldAmt,
                    transparentFee,
                    0,
                    8000,
                    alice.ZfxAddress,
                    null,
                    out var vfxShieldTx,
                    out var vfxErr,
                    _db),
                vfxErr);
            var blockVfx = new Block { Height = 3000, StateRoot = "srvfx", Transactions = new List<Transaction>() };
            await PrivateTxLedgerService.ApplyBlockTransactionAsync(vfxShieldTx!, blockVfx, _db);

            Assert.True(VbtcPrivateTransactionBuilder.TryBuildShield(
                    fromTransparent,
                    vbtcUid,
                    vbtcShieldAmt,
                    transparentFee,
                    0,
                    8001,
                    alice.ZfxAddress,
                    null,
                    out var vbtcShieldTx,
                    out var vbtcErr,
                    _db),
                vbtcErr);
            var blockVbtc = new Block { Height = 3001, StateRoot = "srvbtc", Transactions = new List<Transaction>() };
            await PrivateTxLedgerService.ApplyBlockTransactionAsync(vbtcShieldTx!, blockVbtc, _db);

            var commitments = _db.GetCollection<CommitmentRecord>(PrivacyDbContext.PRIV_COMMITMENTS);
            var vfxAsset = "VFX";
            var vbtcAsset = VbtcPrivacyAsset.FormatAssetKey(vbtcUid);
            var vfxLeaf = commitments.FindOne(x => x.AssetType == vfxAsset && x.TreePosition == 0);
            var vbtcLeaf = commitments.FindOne(x => x.AssetType == vbtcAsset && x.TreePosition == 0);
            Assert.NotNull(vfxLeaf);
            Assert.NotNull(vbtcLeaf);

            var vfxFeeInput = new UnspentCommitment
            {
                Commitment = vfxLeaf!.Commitment,
                AssetType = vfxAsset,
                Amount = vfxShieldAmt,
                TreePosition = 0,
                IsSpent = false
            };
            var vbtcInput = new UnspentCommitment
            {
                Commitment = vbtcLeaf!.Commitment,
                AssetType = vbtcAsset,
                Amount = vbtcShieldAmt,
                TreePosition = 0,
                IsSpent = false
            };

            Assert.True(VbtcPrivateTransactionBuilder.TryBuildPrivateTransfer(
                    vbtcUid,
                    new[] { vbtcInput },
                    payment,
                    bob.ZfxAddress,
                    alice,
                    8002,
                    out var z2zTx,
                    out var zErr,
                    vfxFeeInput,
                    _db),
                zErr);
            Assert.NotNull(z2zTx);
            Assert.True(PrivateTxPayloadCodec.TryDecode(z2zTx!.Data, out var payload, out _), "decode");
            Assert.NotNull(payload!.FeeInputNullifierB64);
            Assert.True(payload.FeeInputSpentTreePosition.HasValue);
            Assert.True(payload.TryValidateStructure(out var ve), ve);

            var blockZ2Z = new Block { Height = 3002, StateRoot = "srz2z", Transactions = new List<Transaction>() };
            await PrivateTxLedgerService.ApplyBlockTransactionAsync(z2zTx, blockZ2Z, _db);

            var vfxPool = _db.GetCollection<ShieldedPoolState>(PrivacyDbContext.PRIV_POOL_STATE).FindOne(x => x.AssetType == vfxAsset);
            Assert.NotNull(vfxPool);
            var zkFee = Globals.PrivateTxFixedFee;
            Assert.Equal(vfxShieldAmt - zkFee, vfxPool!.TotalShieldedSupply);

            vfxLeaf = commitments.FindOne(x => x.AssetType == vfxAsset && x.TreePosition == 0);
            Assert.NotNull(vfxLeaf);
            Assert.True(vfxLeaf!.IsSpent);

            var nulls = _db.GetCollection<NullifierRecord>(PrivacyDbContext.PRIV_NULLIFIERS);
            Assert.Equal(1, nulls.Count(x => x.AssetType == vfxAsset));

            Assert.NotNull(commitments.FindOne(x => x.AssetType == vfxAsset && x.TreePosition == 1));
        }
    }
}
