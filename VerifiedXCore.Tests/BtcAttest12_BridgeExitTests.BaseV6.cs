using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-B2: from BaseBridgeV6Height Core works with the V6 vBTC.b contract. A mint names the VFX block its lock was mined in
    /// and every validator checks that block against its own chain before it signs; the signatures go in ascending signer
    /// order; the Base list is the seats (and seats that left, inside their hold), changed by a proposal the validators alone
    /// sign. Below the height nothing changes.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private sealed class V6From : IDisposable
        {
            private readonly long _prior = Globals.BaseBridgeV6Height;
            /// <summary>The list is first changed at the change point after it: from 0, at the one these tests have at block 1.</summary>
            public V6From(long height) { Globals.BaseBridgeV6Height = height; }
            public void Dispose() => Globals.BaseBridgeV6Height = _prior;
        }

        /// <summary>This node as a validator whose key the tests hold, synced, with the bridge's contract set.</summary>
        private sealed class AsValidator : IDisposable
        {
            private readonly (string, bool, bool, bool, string) _prior = (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress);
            private readonly Func<Task<BaseBridgeService.PendingRemoval?>>? _priorPending = BaseBridgeService.ReadPendingRemovalForTests;
            public AsValidator(V validator, string contract)
            {
                // No removal pending unless a test says otherwise: a V6 change is judged beside it.
                BaseBridgeService.ReadPendingRemovalForTests ??= () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    new BaseBridgeService.PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0));
                AccountData.GetAccounts().InsertSafe(new Account { Address = validator.Address, PublicKey = validator.Pub, PrivateKey = "0" + validator.Key.secret.ToString("x") });
                Globals.ValidatorAddress = validator.Address;
                Globals.IsChainSynced = true;
                Globals.IsResyncing = false;
                Globals.StopAllTimers = false;
                BaseBridgeService.ContractAddress = contract;
            }
            public void Dispose()
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced, Globals.IsResyncing, Globals.StopAllTimers, BaseBridgeService.ContractAddress) = _prior;
                BaseBridgeService.ReadSignerViewForTests = null;
                BaseBridgeService.ReadPendingRemovalForTests = _priorPending;
            }
        }

        private static string ContractFor(string seed) => "0x" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed)))[..40].ToLowerInvariant();

        [Fact]
        public async Task FromTheV6Height_AValidatorSignsOnlyAV6Mint_ThatNamesTheLocksVfxBlock()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            for (var i = 0; i < BaseBridgeAttestationService.MintAttestationDepth; i++) await Apply(Tip + 1);
            var lockHeight = VBTCBridgeLockState.GetByLockId(lockId)!.LockBlockHeight;
            var lockHash = string.Concat(Enumerable.Repeat("ab", 32));
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = lockHeight, Hash = lockHash, Transactions = new List<VerifiedXCore.Models.Transaction>() });

            var validator = NewKey();
            var contract = ContractFor(nameof(FromTheV6Height_AValidatorSignsOnlyAV6Mint_ThatNamesTheLocksVfxBlock));
            var destination = "0x" + new string('a', 40);
            using var asValidator = new AsValidator(validator, contract);
            MintAttestationRequest Request(int version, long height, string hash) => new()
            {
                LockId = lockId, EvmDestination = destination, AmountSats = 400_000, Nonce = lockHeight,
                ChainId = Globals.BaseEvmChainId, ContractAddress = contract, MessageVersion = version, VfxHeight = height, VfxBlockHash = hash,
            };

            using (new V6From(Tip + 1))
            {
                Assert.Contains("Unsupported", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersion, 0, ""))).error);
                Assert.Contains("another VFX block", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight - 1, lockHash))).error);
                Assert.Contains("another VFX block", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight, string.Concat(Enumerable.Repeat("cd", 32))))).error);
                var (ok, sig, error) = await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight, "0x" + lockHash));
                Assert.True(ok, error);
                Assert.Equal(ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(validator.Pub),
                    ValidatorEthKeyService.RecoverSigner(VbtcbTypedData.MintDigestV6(destination, 400_000, lockId, lockHeight, lockHeight, lockHash, Globals.BaseEvmChainId, contract), sig, personalMessage: false),
                    StringComparer.OrdinalIgnoreCase);
            }
            // Below the height a V6 mint is never signed, and a V4 one is as before.
            Assert.Contains("Unsupported", (await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersionV6, lockHeight, lockHash))).error);
            Assert.True((await BaseBridgeAttestationService.HandleMintAttestationRequest(Request(VbtcbTypedData.MessageVersion, 0, ""))).success);
        }

        /// <summary>A V6 mint goes to the contract with the lock's block and its signatures in ascending signer order; a V4 one as before.</summary>
        [Fact]
        public async Task AV6MintIsSent_WithTheLocksBlock_AndItsSignaturesInSignerOrder()
        {
            await Start();
            var vault = await CreateVault(H1 + 1);
            await Deposit(vault.Script, 1_000_000);
            var lockId = await Lock(vault.Uid, 0.004M);
            var lockHeight = VBTCBridgeLockState.GetByLockId(lockId)!.LockBlockHeight;
            var lockHash = string.Concat(Enumerable.Repeat("ef", 32));
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = lockHeight, Hash = lockHash, Transactions = new List<VerifiedXCore.Models.Transaction>() });
            var record = new BridgeLockRecord
            {
                LockId = lockId, EvmDestination = "0x" + new string('a', 40), AmountSats = 400_000, MintNonce = lockHeight,
                ValidatorSignatures = new Dictionary<string, string> { ["0xCC00000000000000000000000000000000000000"] = "0x03", ["0x0a00000000000000000000000000000000000000"] = "0x01", ["0xb000000000000000000000000000000000000000"] = "0x02" },
            };
            var v6 = BaseMintV6.Args(VbtcbTypedData.MessageVersionV6, record)!;
            Assert.Equal(7, v6.Length);
            Assert.Equal(new System.Numerics.BigInteger(lockHeight), v6[4]);
            Assert.Equal(Convert.FromHexString(lockHash), (byte[])v6[5]);
            Assert.Equal(new[] { 1, 2, 3 }, ((List<byte[]>)v6[6]).Select(b => (int)b[0]));     // ascending by signer
            var v4 = BaseMintV6.Args(VbtcbTypedData.MessageVersion, record)!;
            Assert.Equal(5, v4.Length);
            Assert.Equal(new[] { 3, 1, 2 }, ((List<byte[]>)v4[4]).Select(b => (int)b[0]));     // as collected, as before
        }

        /// <summary>
        /// From the V6 height a validator signs one change of the Base list: exactly the one to the seats it computes for the
        /// change point, as a validator on the contract. Nothing else, and no caster signs anything.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_TheBaseListIsTheSeats_AndAValidatorSignsOnlyThatChange()
        {
            await Start();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 2; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);         // P at change point 1: three seats
            using var v6 = new V6From(0);
            if (BlockchainData.GetBlockByHeight(1) == null)                                // the change point's block gives the seed
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 1, Hash = "change-point-1", Transactions = new List<VerifiedXCore.Models.Transaction>() });
            var me = Signers[0];
            var contract = ContractFor(nameof(FromTheV6Height_TheBaseListIsTheSeats_AndAValidatorSignsOnlyThatChange));
            using var asValidator = new AsValidator(me, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var outsider = "0x" + new string('d', 40);
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(me), Base(Signers[3]), outsider }, VbtcbTypedData.MessageVersionV6, 2, 5));

            var target = BaseSignerSetPolicy.TargetV6(1, Tip + 1)!;
            Assert.Equal(Signers.Take(3).Select(Base).OrderBy(a => a, StringComparer.Ordinal), target);
            var change = BaseSignerSetPolicy.ChangeTo(1, target, new[] { Base(me), Base(Signers[3]), outsider }, BaseSignerSetPolicy.DrawSeedV6(1, 5)!);
            Assert.Equal(new[] { Base(Signers[1]), Base(Signers[2]) }.OrderBy(a => a, StringComparer.Ordinal), change.Add);
            Assert.Equal(new[] { Base(Signers[3]), outsider }.OrderBy(a => a, StringComparer.Ordinal), change.Remove);

            BaseValidatorSyncService.ValidatorUpdateSignRequest Req(string action, IEnumerable<string> add, IEnumerable<string> remove) =>
                new() { Action = action, TargetAddresses = add.ToArray(), RemoveAddresses = remove.ToArray(), VfxBlockHeight = 1, AdminNonce = "5" };
            var (ok, why) = await BaseValidatorSyncService.AuthorizeAsync(Req("CHANGE", change.Add, change.Remove));
            Assert.True(ok != null, why);
            Assert.Equal(VbtcbTypedData.ProposeValidatorChangeDigest(change.Add, change.Remove, 1, 5, BaseBridgeService.BaseChainId, contract), ok!.Digest);

            // A part of the additions only at a member's request (the V6 sync's own end-to-end test covers that); anything not
            // in the plan's order, or other removals, never.
            Assert.Equal(BaseValidatorSyncService.PartOfTheAdditionsReason, (await BaseValidatorSyncService.AuthorizeAsync(Req("CHANGE", change.Add.Take(1), change.Remove))).Reason);
            Assert.Contains("Not the change", (await BaseValidatorSyncService.AuthorizeAsync(Req("CHANGE", change.Add.Reverse(), change.Remove))).Reason);
            Assert.Contains("Not the change", (await BaseValidatorSyncService.AuthorizeAsync(Req("CHANGE", change.Add, change.Remove.Take(1)))).Reason);
            Assert.Contains("CHANGE only", (await BaseValidatorSyncService.AuthorizeAsync(Req("ADD", change.Add, Array.Empty<string>()))).Reason);
            // The removals alone, asked by a member, would leave one validator: refused, the contract would refuse it too.
            Assert.Contains("fewer than 3 validators", (await BaseValidatorSyncService.AuthorizeAsync(
                BaseValidatorSyncService.SignedRequest("CHANGE", Array.Empty<string>(), change.Remove.ToArray(), 1, "5"))).Reason);

            // A seat that sent an exit is still in P until its exit point: it stays on the Base list (the registry's active
            // list drops it at once, the seat's own key does not go away).
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock
            {
                Height = Tip, Hash = "exit-" + Tip, Transactions = new List<VerifiedXCore.Models.Transaction>
                {
                    new() { TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = Signers[1].Address, ToAddress = Signers[1].Address, Hash = "x1",
                            Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = Signers[1].Address }) },
                },
            });
            VBTCValidatorRegistry.InvalidateCache();
            Assert.Contains(Base(Signers[1]), BaseSignerSetPolicy.TargetV6(1, Tip + 1)!);
            Assert.Equal("10.0.0.1", BaseSignerSetPolicy.SeatContactsV6(Tip)[Signers[2].Address].IPAddress);   // where an added seat is asked

            // A V6 removal is signed only in the order the contract takes it.
            var unsorted = await BaseAdminSigningService.SignAsync(new BaseAdminSigningService.Request
            {
                Action = BaseAdminSigningService.ProposeRemoval, Validators = new[] { Base(Signers[3]), outsider }.OrderByDescending(x => x, StringComparer.Ordinal).ToArray(), VfxBlockHeight = 1, NotSigningOnBase = new[] { Base(Signers[3]) },
            });
            Assert.False(unsorted.Success);
            Assert.Contains("ascending", unsorted.Error);
        }

        /// <summary>
        /// From the V6 height the validator in turn proposes the change to the seats with 2/3 of the validators' signatures and
        /// each added seat's own. An added seat that does not answer is left out (each signer first asks it itself), so it
        /// cannot hold the change back; with no added seat answering, the removals go alone. Run end to end: every node
        /// answers through its validator API.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_AnAddedSeatThatDoesNotSign_DoesNotHoldTheChangeBack()
        {
            await Start();
            if (BlockchainData.GetBlockByHeight(1) == null)
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 1, Hash = "change-point-1", Transactions = new List<VerifiedXCore.Models.Transaction>() });
            var keys = Enumerable.Range(0, 5).Select(_ => NewKey()).ToList();
            var at = new Dictionary<string, string>();
            for (var i = 0; i < keys.Count; i++)
            {
                var v = keys[i];
                at[$"10.0.6.{i + 1}"] = v.Address;
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = 30 + i, Hash = $"reg{30 + i}-{Guid.NewGuid():N}",
                    Transactions = new List<VerifiedXCore.Models.Transaction> { new()
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rg" + i,
                        Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.6.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                    } },
                });
            }
            VBTCValidatorRegistry.InvalidateCache();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 4 * BaseValidatorSyncService.SubmitTurnBlocks; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(keys, rolesHeight: 1);                    // P: all five
            using var v6 = new V6From(0);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var outsider = "0x" + new string('d', 40);
            var onContract = new[] { Base(keys[0]), Base(keys[1]), Base(keys[2]), outsider };
            var seed = VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(1)!;
            var first = keys.Take(3).OrderBy(k => BaseSignerSetPolicy.RankOf(seed, Base(k)), StringComparer.Ordinal).First();
            var contract = ContractFor(nameof(FromTheV6Height_AnAddedSeatThatDoesNotSign_DoesNotHoldTheChangeBack));
            using var asValidator = new AsValidator(first, contract);
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(onContract, VbtcbTypedData.MessageVersionV6, 3, 5));
            var network = new BaseSignerSetTests.ValidatorNetwork(at);
            var sent = new List<(string Function, object[] Args)>();
            var (priorFactory, priorSubmit, priorEta) = (Globals.HttpClientFactory, BaseValidatorSyncService.SubmitForTests, BaseValidatorSyncService.PendingChangeEtaForTests);
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, args) => { lock (sent) sent.Add((f, args)); return Task.FromResult<string?>("0xtx"); };
            BaseValidatorSyncService.PendingChangeEtaForTests = () => Task.FromResult<System.Numerics.BigInteger?>(0);
            var (s3, s4) = (Base(keys[3]), Base(keys[4]));
            string IpOf(V v) => at.Single(x => x.Value == v.Address).Key;
            async Task<(List<string> Add, List<string> Remove, List<byte[]> Own)> Proposed()
            {
                sent.Clear();
                BaseValidatorSyncService.ForgetLeftOutAnswers();
                await BaseValidatorSyncService.SyncOnceAsync();
                System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("proposeValidatorChange", fn);
                return ((List<string>)args[0], (List<string>)args[1], (List<byte[]>)args[4]);
            }
            try
            {
                // Everyone answers: the whole change.
                var all = await Proposed();
                Assert.Equal(new[] { s3, s4 }.OrderBy(a => a, StringComparer.Ordinal), all.Add);
                Assert.Equal(new[] { outsider }, all.Remove);

                // One added seat is down: the change goes without it.
                network.Down.Add(IpOf(keys[4]));
                var without = await Proposed();
                Assert.Equal(new[] { s3 }, without.Add);
                Assert.Equal(new[] { outsider }, without.Remove);
                var digest = VbtcbTypedData.ProposeValidatorChangeDigest(new[] { s3 }, new[] { outsider }, 1, 5, BaseBridgeService.BaseChainId, contract);
                Assert.Equal(s3, ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(Assert.Single(without.Own)), personalMessage: false)!.ToLowerInvariant());

                // Neither added seat answers: the removal goes alone.
                network.Down.Add(IpOf(keys[3]));
                var removalOnly = await Proposed();
                Assert.Empty(removalOnly.Add);
                Assert.Equal(new[] { outsider }, removalOnly.Remove);

                // Once they answer, a member asking for the removal alone is refused: an added seat signs its own seat when this
                // node asks it, so leaving it out would only keep it off the list a delay longer.
                network.Down.Clear();
                BaseValidatorSyncService.ForgetLeftOutAnswers();
                var (alone, why) = await BaseValidatorSyncService.AuthorizeAsync(BaseValidatorSyncService.SignedRequest("CHANGE", Array.Empty<string>(), new[] { outsider }, 1, "5"));
                Assert.Null(alone);
                Assert.StartsWith(BaseValidatorSyncService.LeftOutSignsReason, why);

                // The newcomers do not answer the collector but answer the members that check them: the members refuse the
                // removal alone and hand their signatures back, and the collector sends the full list with them.
                network.Refuses = (ip, asker) => (ip == IpOf(keys[3]) || ip == IpOf(keys[4])) && asker == first.Address;
                var viaMembers = await Proposed();
                Assert.Equal(new[] { s3, s4 }.OrderBy(a => a, StringComparer.Ordinal), viaMembers.Add);
                Assert.Equal(new[] { outsider }, viaMembers.Remove);
                network.Refuses = null;
            }
            finally
            {
                Globals.HttpClientFactory = priorFactory;
                BaseValidatorSyncService.SubmitForTests = priorSubmit;
                BaseValidatorSyncService.PendingChangeEtaForTests = priorEta;
                BaseValidatorSyncService.ForgetLeftOutAnswers();
            }
        }

        /// <summary>
        /// A V6 change names at most MaxChangeV6 addresses, removals first, and never leaves the contract below its minimum.
        /// </summary>
        [Fact]
        public void AV6Change_IsCapped_RemovalsFirst_AndNeverBelowTheMinimum()
        {
            string A(int i) => "0x" + i.ToString("x").PadLeft(40, '0');
            var contract = Enumerable.Range(1, 150).Select(A).ToList();
            var target = Enumerable.Range(1_000, 120).Select(A).ToList();
            var change = BaseSignerSetPolicy.ChangeTo(1, target, contract, "seed");
            Assert.Equal(BaseSignerSetPolicy.MaxChangeV6, change.Add.Count + change.Remove.Count);
            Assert.Equal(contract.Take(BaseSignerSetPolicy.MaxChangeV6), change.Remove);                     // removals first, in address order
            Assert.Empty(change.Add);

            // All 100 replaced: removing them all first would leave none, so removals give way to additions.
            var small = Enumerable.Range(1, 100).Select(A).ToList();
            var whole = BaseSignerSetPolicy.ChangeTo(1, target, small, "seed");
            Assert.Equal(BaseSignerSetPolicy.MaxChangeV6, whole.Add.Count + whole.Remove.Count);
            Assert.True(small.Count - whole.Remove.Count + whole.Add.Count >= BaseSignerSetPolicy.MinValidators);

            // A small change is whole.
            var few = BaseSignerSetPolicy.ChangeTo(1, new[] { A(1), A(2), A(5) }, new[] { A(1), A(2), A(3), A(4) }, "seed");
            Assert.Equal(new[] { A(5) }, few.Add);
            Assert.Equal(new[] { A(3), A(4) }, few.Remove);

            // More additions than room: the ones that fill it are drawn by the seed, so another proposal (another nonce)
            // draws others, and seats that never sign do not keep the places. Each draw is in address order.
            var many = Enumerable.Range(2_000, 300).Select(A).ToList();
            var drawA = BaseSignerSetPolicy.ChangeTo(1, many, small.Take(3), "seed|5");
            var drawB = BaseSignerSetPolicy.ChangeTo(1, many, small.Take(3), "seed|6");
            Assert.Equal(BaseSignerSetPolicy.MaxChangeV6 - 3, drawA.Add.Count);
            Assert.Equal(drawA.Add.OrderBy(a => a, StringComparer.Ordinal), drawA.Add);
            Assert.NotEqual(drawA.Add, drawB.Add);
            Assert.Equal(drawA.Add, BaseSignerSetPolicy.ChangeTo(1, many, small.Take(3), "seed|5").Add);
        }

        /// <summary>
        /// A seat that sent its exit stays on the V6 Base list until its hold ends, and counts to the threshold: it is still
        /// asked for mint and refund signatures, at the contact its latest registration or heartbeat gives.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_ASeatThatSentItsExit_IsStillAskedToSign_WhileOnTheList()
        {
            await Start();
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);
            using var v6 = new V6From(0);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var view = new BaseBridgeService.SignerView(Signers.Take(3).Select(Base).ToArray(), VbtcbTypedData.MessageVersionV6, 2, 5);
            Assert.Contains(Base(Signers[1]), UserBridgeMintService.ContractSigners(view).Select(s => s.BaseAddress.ToLowerInvariant()));

            BlockchainData.GetBlocks().InsertSafe(new VfxBlock
            {
                Height = Tip, Hash = "exit-signer-" + Tip, Transactions = new List<VerifiedXCore.Models.Transaction>
                {
                    new() { TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = Signers[1].Address, ToAddress = Signers[1].Address, Hash = "xs1",
                            Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = Signers[1].Address }) },
                },
            });
            VBTCValidatorRegistry.InvalidateCache();
            Assert.DoesNotContain(VBTCValidatorRegistry.GetActiveValidators(), v => v.ValidatorAddress == Signers[1].Address);   // the registry drops it
            var signer = Assert.Single(UserBridgeMintService.ContractSigners(view), s => s.BaseAddress.Equals(Base(Signers[1]), StringComparison.OrdinalIgnoreCase));
            Assert.Equal(Signers[1].Address, signer.VfxAddress);                                                            // still asked

            // A heartbeat that moves a validator to a new IP without restating its key: asked at the new IP, by its known key.
            var moveAt = Tip + 1;
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock
            {
                Height = moveAt, Hash = "ip-move-" + moveAt, Transactions = new List<VerifiedXCore.Models.Transaction>
                {
                    new() { TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, FromAddress = Signers[2].Address, ToAddress = Signers[2].Address, Hash = "hb-ip",
                            Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = Signers[2].Address, IPAddress = "52.9.9.9" }) },
                },
            });
            Globals.LastBlock = new VfxBlock { Height = moveAt, Hash = "ip-move-" + moveAt };
            VBTCValidatorRegistry.InvalidateCache();
            var moved = Assert.Single(UserBridgeMintService.ContractSigners(view), s => s.BaseAddress.Equals(Base(Signers[2]), StringComparison.OrdinalIgnoreCase));
            Assert.Equal("52.9.9.9", moved.IPAddress);
        }

        /// <summary>
        /// From the V6 height a pending removal that names a seat the list keeps is vetoed: a validator signs the veto for that
        /// removal alone under the V6 domain, and the veto is sent with its signatures in signer order. A removal that names
        /// only addresses the seats rule drops is left to run.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_ARemovalOfASeat_IsVetoed_AndOneOfOthersIsLeft()
        {
            await Start();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 2; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);
            using var v6 = new V6From(0);
            var me = Signers[0];
            var contract = ContractFor(nameof(FromTheV6Height_ARemovalOfASeat_IsVetoed_AndOneOfOthersIsLeft));
            using var asValidator = new AsValidator(me, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var outsider = "0x" + new string('d', 40);
            var priorV4 = Globals.BaseBridgeV4Height;
            var priorPending = BaseBridgeService.ReadPendingRemovalForTests;
            var priorSubmit = BaseValidatorSyncService.SubmitForTests;
            Globals.BaseBridgeV4Height = 0;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(me) }, VbtcbTypedData.MessageVersionV6, 1, 5));   // one validator: its own veto is enough
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, args) => { sent.Add((f, args)); return Task.FromResult<string?>("0xtx"); };
            try
            {
                BaseValidatorSyncService.ValidatorUpdateSignRequest Cancel() =>
                    new() { Action = "CANCEL", VfxBlockHeight = BaseSignerSetPolicy.EpochAt(Tip), AdminNonce = "5" };

                // A removal of addresses the seats rule drops: not vetoed.
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    new BaseBridgeService.PendingRemoval(new[] { outsider }, Array.Empty<string>(), 999) { Nonce = 3 });
                BaseValidatorSyncService.PendingCache = null;
                Assert.Contains("No pending removal names a seat", (await BaseValidatorSyncService.AuthorizeAsync(Cancel())).Reason);
                await BaseValidatorSyncService.CancelHostileRemovalAsync();
                Assert.Empty(sent);

                // A removal of a seat: vetoed, for the removal alone, under the V6 domain.
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    new BaseBridgeService.PendingRemoval(new[] { Base(Signers[1]), outsider }, Array.Empty<string>(), 1_000) { Nonce = 3 });
                BaseValidatorSyncService.PendingCache = null;
                var (ok, why) = await BaseValidatorSyncService.AuthorizeAsync(Cancel());
                Assert.True(ok != null, why);
                Assert.Equal(VbtcbTypedData.CancelPendingKindsDigest(VbtcbTypedData.PendingRemoval, 5, BaseBridgeService.BaseChainId, contract, VbtcbTypedData.MessageVersionV6), ok!.Digest);
                await BaseValidatorSyncService.CancelHostileRemovalAsync();
                var veto = Assert.Single(sent);
                Assert.Equal("cancelPendingKinds", veto.Function);
                Assert.Equal(new System.Numerics.BigInteger(VbtcbTypedData.PendingRemoval), veto.Args[0]);

                // The same removal, signed by this node's operator as a V6 proposal naming that seat as not signing on Base:
                // the node does not veto what its operator approved.
                var removed = new[] { Base(Signers[1]), outsider };
                var signed = VbtcbTypedData.ProposeRemovalDigestV6(removed, 1_234, 2, BaseBridgeService.BaseChainId, contract);
                VerifiedXCore.Bitcoin.Models.BaseRemovalOverride.Save(contract, signed, 2, new[] { Base(Signers[1]) },
                    new BaseBridgeService.PendingRemoval(Array.Empty<string>(), Array.Empty<string>(), 0));
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    new BaseBridgeService.PendingRemoval(removed, Array.Empty<string>(), 1_001, 1_234) { Nonce = 3 });
                BaseValidatorSyncService.PendingCache = null;
                sent.Clear();
                Assert.Contains("No pending removal names a seat", (await BaseValidatorSyncService.AuthorizeAsync(Cancel())).Reason);
                await BaseValidatorSyncService.CancelHostileRemovalAsync();
                Assert.Empty(sent);
            }
            finally
            {
                Globals.BaseBridgeV4Height = priorV4;
                BaseBridgeService.ReadPendingRemovalForTests = priorPending;
                BaseValidatorSyncService.SubmitForTests = priorSubmit;
                BaseValidatorSyncService.PendingCache = null;
            }
        }

        /// <summary>
        /// From the V6 height the operator's signature on a removal follows the rule the veto follows: a seat the list keeps
        /// is not signed for, even one that sent its exit and is no longer seen as a registered validator, since this node
        /// would veto that removal. Named as not signing on Base it is signed for, and that proposal is not vetoed here. An
        /// address the seats rule drops is signed for and left to run.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_TheOperatorSignsNoRemovalThisNodeWouldVeto()
        {
            await Start();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 2; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);
            using var v6 = new V6From(0);
            var me = Signers[0];
            var contract = ContractFor(nameof(FromTheV6Height_TheOperatorSignsNoRemovalThisNodeWouldVeto));
            using var asValidator = new AsValidator(me, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var outsider = "0x" + new string('d', 40);
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(me), Base(Signers[1]), Base(Signers[3]), outsider }, VbtcbTypedData.MessageVersionV6, 2, 2));

            // A seat sends its exit: no longer a registered validator seen on VFX, still in P until its exit point.
            BlockchainData.GetBlocks().InsertSafe(new VfxBlock
            {
                Height = Tip, Hash = "exit-removal-" + Tip, Transactions = new List<VerifiedXCore.Models.Transaction>
                {
                    new() { TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = Signers[1].Address, ToAddress = Signers[1].Address, Hash = "xr1",
                            Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = Signers[1].Address }) },
                },
            });
            VBTCValidatorRegistry.InvalidateCache();
            var dark = Base(Signers[1]);
            Assert.Null(BaseSignerSetPolicy.LiveForRemovalAt(Tip).LiveValidator(new[] { dark }));
            Assert.Contains(dark, BaseSignerSetPolicy.KeptForRemovalV6At(Tip));

            Task<BaseAdminSigningService.Result> Sign(string[] validators, string[]? notSigning = null) => BaseAdminSigningService.SignAsync(new BaseAdminSigningService.Request
            {
                Action = BaseAdminSigningService.ProposeRemoval, Validators = validators.OrderBy(a => a, StringComparer.Ordinal).ToArray(), VfxBlockHeight = 1_234, NotSigningOnBase = notSigning,
            });
            BaseBridgeService.PendingRemoval Pending(string[] validators) =>
                new(validators.OrderBy(a => a, StringComparer.Ordinal).ToArray(), Array.Empty<string>(), 1_000, 1_234) { Nonce = 3 };

            // The removal of that seat: this node would veto it, so its operator's signature is refused.
            Assert.NotNull(BaseValidatorSyncService.LiveTargetOf(Pending(new[] { dark, outsider }), Tip, 3));
            var refused = await Sign(new[] { dark, outsider });
            Assert.False(refused.Success);
            Assert.Contains($"{dark} is kept on the V6 list", refused.Error);

            // Addresses the seats rule drops (one is still a registered validator): signed, and not vetoed.
            var dropped = new[] { Base(Signers[3]), outsider };
            Assert.Null(BaseValidatorSyncService.LiveTargetOf(Pending(dropped), Tip, 3));
            var signed = await Sign(dropped);
            Assert.True(signed.Success, signed.Error);
            Assert.Equal(VbtcbTypedData.ProposeRemovalDigestV6(dropped.OrderBy(a => a, StringComparer.Ordinal).ToArray(), 1_234, 2, BaseBridgeService.BaseChainId, contract),
                Convert.FromHexString(signed.Digest!.Replace("0x", "")));

            // The operator names the departed seat as not signing on Base: signed, and that proposal is not vetoed here.
            var named = await Sign(new[] { dark, outsider }, new[] { dark });
            Assert.True(named.Success, named.Error);
            Assert.Null(BaseValidatorSyncService.LiveTargetOf(Pending(new[] { dark, outsider }), Tip, 3));
        }

        /// <summary>
        /// From the Base list rule the operator's signature on a removal may not leave fewer than the floor on the contract,
        /// counting a standing validator change beside it: both can run, in either order. Unreadable, the change refuses it.
        /// </summary>
        [Fact]
        public async Task FromTheListRule_TheOperatorsRemoval_CountsTheStandingChangeAgainstTheFloor()
        {
            await Start();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 2; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);
            using var v6 = new V6From(0);
            var me = Signers[0];
            var contract = ContractFor(nameof(FromTheListRule_TheOperatorsRemoval_CountsTheStandingChangeAgainstTheFloor));
            using var asValidator = new AsValidator(me, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var outsider = "0x" + new string('d', 40);
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(me), Base(Signers[1]), Base(Signers[3]), outsider }, VbtcbTypedData.MessageVersionV6, 2, 2));
            var priorRule = Globals.BaseListReferenceRuleHeight;
            BaseValidatorSyncService.PendingChangeV6? change = null;
            var readable = true;
            BaseValidatorSyncService.PendingChangeForTests = () => Task.FromResult(readable ? change ?? new BaseValidatorSyncService.PendingChangeV6(Array.Empty<string>(), Array.Empty<string>(), 0) : null);
            try
            {
                Globals.BaseListReferenceRuleHeight = 1;
                Assert.Equal(3, BaseSignerSetPolicy.FloorV6(VerifiedXCore.Services.ValidatorSeats.ChangePointAtOrBelow(Tip)));
                Task<BaseAdminSigningService.Result> Sign() => BaseAdminSigningService.SignAsync(new BaseAdminSigningService.Request
                {
                    Action = BaseAdminSigningService.ProposeRemoval, Validators = new[] { outsider }, VfxBlockHeight = 1_234,
                });

                // By itself the removal leaves three: signed.
                BaseValidatorSyncService.PendingChangeCache = null;
                var alone = await Sign();
                Assert.True(alone.Success, alone.Error);

                // A standing change removes another: the two leave two. Refused.
                change = new BaseValidatorSyncService.PendingChangeV6(Array.Empty<string>(), new[] { Base(Signers[3]) }, VerifiedXCore.Utilities.TimeUtil.GetTime() + 3_600);
                BaseValidatorSyncService.PendingChangeCache = null;
                var beside = await Sign();
                Assert.False(beside.Success);
                Assert.Contains("counting the pending validator change", beside.Error);

                // A change past its grace period can no longer run: signed again. An unreadable one refuses it.
                change = new BaseValidatorSyncService.PendingChangeV6(Array.Empty<string>(), new[] { Base(Signers[3]) }, 1);
                BaseValidatorSyncService.PendingChangeCache = null;
                Assert.True((await Sign()).Success);
                readable = false;
                BaseValidatorSyncService.PendingChangeCache = null;
                var unread = await Sign();
                Assert.False(unread.Success);
                Assert.Contains("Could not read the Base contract's pending validator change", unread.Error);
            }
            finally
            {
                Globals.BaseListReferenceRuleHeight = priorRule;
                BaseValidatorSyncService.PendingChangeForTests = null;
                BaseValidatorSyncService.PendingChangeCache = null;
            }
        }

        /// <summary>
        /// A chain whose Base contract starts at V6 never sets the V4 height. The veto loop still runs from the V6 height there:
        /// a pending removal of a seat is vetoed with the V4 height left unset.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_TheVetoRuns_WithTheV4HeightUnset()
        {
            await Start();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 2; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);
            using var v6 = new V6From(0);
            var me = Signers[0];
            var contract = ContractFor(nameof(FromTheV6Height_TheVetoRuns_WithTheV4HeightUnset));
            using var asValidator = new AsValidator(me, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var priorV4 = Globals.BaseBridgeV4Height;
            var priorPending = BaseBridgeService.ReadPendingRemovalForTests;
            var priorSubmit = BaseValidatorSyncService.SubmitForTests;
            Globals.BaseBridgeV4Height = long.MaxValue;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(me) }, VbtcbTypedData.MessageVersionV6, 1, 5));
            var sent = new List<(string Function, object[] Args)>();
            BaseValidatorSyncService.SubmitForTests = (f, args) => { sent.Add((f, args)); return Task.FromResult<string?>("0xtx"); };
            try
            {
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    new BaseBridgeService.PendingRemoval(new[] { Base(Signers[1]) }, Array.Empty<string>(), 1_000) { Nonce = 3 });
                BaseValidatorSyncService.PendingCache = null;
                await BaseValidatorSyncService.CancelHostileRemovalAsync();
                var veto = Assert.Single(sent);
                Assert.Equal("cancelPendingKinds", veto.Function);
            }
            finally
            {
                Globals.BaseBridgeV4Height = priorV4;
                BaseBridgeService.ReadPendingRemovalForTests = priorPending;
                BaseValidatorSyncService.SubmitForTests = priorSubmit;
                BaseValidatorSyncService.PendingCache = null;
            }
        }

        /// <summary>
        /// The veto's turns run from the proposal's time on the contract (eta less the delay). With 512 members every turn
        /// comes before eta; with a few, the turns are ten minutes apart. Each comes at its second, not before.
        /// </summary>
        [Fact]
        public void TheVetoTurns_FitInsideTheDelay_ForFiveHundredTwelveMembers()
        {
            var delay = new System.Numerics.BigInteger(BaseRemovalProposal.MinDelaySeconds);
            var proposedAt = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var eta = new System.Numerics.BigInteger((long)(proposedAt - DateTime.UnixEpoch).TotalSeconds) + delay;
            var beforeEta = proposedAt.AddSeconds((double)delay - 1);
            for (var turn = 0; turn < 512; turn++)
                Assert.True(BaseValidatorSyncService.CancelTurnCame(eta, delay, turn, 512, beforeEta), $"turn {turn} of 512 comes before eta");
            var spacing = (long)(delay / 512);
            Assert.False(BaseValidatorSyncService.CancelTurnCame(eta, delay, 511, 512, proposedAt.AddSeconds(511 * spacing - 1)));
            Assert.True(BaseValidatorSyncService.CancelTurnCame(eta, delay, 511, 512, proposedAt.AddSeconds(511 * spacing)));

            Assert.True(BaseValidatorSyncService.CancelTurnCame(eta, delay, 0, 3, proposedAt));
            Assert.False(BaseValidatorSyncService.CancelTurnCame(eta, delay, 2, 3, proposedAt.AddMinutes(20).AddSeconds(-1)));
            Assert.True(BaseValidatorSyncService.CancelTurnCame(eta, delay, 2, 3, proposedAt.AddMinutes(20)));

            // A longer delay set by the contract: the turns run from eta less it.
            var week = new System.Numerics.BigInteger(7 * 24 * 3600);
            Assert.False(BaseValidatorSyncService.CancelTurnCame(eta, week, 0, 3, proposedAt.AddSeconds((double)(delay - week) - 1)));
            Assert.True(BaseValidatorSyncService.CancelTurnCame(eta, week, 0, 3, proposedAt.AddSeconds((double)(delay - week))));
        }

        /// <summary>
        /// A member whose turn is not the first, running the loop for the first time once its turn has come (as after a
        /// restart), sends the veto at once: its turn is read from the contract, not from when this node first saw the
        /// removal. A second earlier, it waits.
        /// </summary>
        [Fact]
        public async Task AVetoTurn_IsKeptAcrossARestart()
        {
            await Start();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 2; i++) await Apply(Tip + 1);
            using var seats = new SeatsInForce(Signers.Take(3), rolesHeight: 1);
            using var v6 = new V6From(0);
            var me = Signers[0];
            var contract = ContractFor(nameof(AVetoTurn_IsKeptAcrossARestart));
            using var asValidator = new AsValidator(me, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var members = Signers.Take(3).Select(Base).ToArray();
            var priorPending = BaseBridgeService.ReadPendingRemovalForTests;
            var priorSubmit = BaseValidatorSyncService.SubmitForTests;
            var priorClock = BaseValidatorSyncService.Clock;
            var priorV4 = Globals.BaseBridgeV4Height;
            Globals.BaseBridgeV4Height = 0;
            // Three validators, all three needed to mint: one veto is enough, and this node's own is it.
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(members, VbtcbTypedData.MessageVersionV6, 3, 5));
            var sent = new List<string>();
            BaseValidatorSyncService.SubmitForTests = (f, _) => { sent.Add(f); return Task.FromResult<string?>("0xtx"); };
            try
            {
                var proposedAt = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var start = (long)(proposedAt - DateTime.UnixEpoch).TotalSeconds;
                // An eta that puts this node at the second or third turn.
                var (eta, turn) = Enumerable.Range(0, 100).Select(k => new System.Numerics.BigInteger(start + BaseRemovalProposal.MinDelaySeconds + k))
                    .Select(e => (e, members.OrderBy(m => BaseSignerSetPolicy.RankOf(e.ToString(), m), StringComparer.Ordinal).ToList().IndexOf(Base(me))))
                    .First(x => x.Item2 > 0);
                var turnAt = proposedAt.AddSeconds((double)(eta - start - BaseRemovalProposal.MinDelaySeconds) + turn * BaseValidatorSyncService.CancelTurnMinutes * 60);
                BaseBridgeService.ReadPendingRemovalForTests = () => Task.FromResult<BaseBridgeService.PendingRemoval?>(
                    new BaseBridgeService.PendingRemoval(new[] { Base(Signers[1]) }, Array.Empty<string>(), eta) { Nonce = 3 });

                BaseValidatorSyncService.PendingCache = null;
                BaseValidatorSyncService.Clock = () => turnAt.AddSeconds(-1);
                await BaseValidatorSyncService.CancelHostileRemovalAsync();
                Assert.Empty(sent);

                BaseValidatorSyncService.PendingCache = null;
                BaseValidatorSyncService.Clock = () => turnAt;
                await BaseValidatorSyncService.CancelHostileRemovalAsync();
                Assert.Equal(new[] { "cancelPendingKinds" }, sent);
            }
            finally
            {
                BaseBridgeService.ReadPendingRemovalForTests = priorPending;
                BaseValidatorSyncService.SubmitForTests = priorSubmit;
                BaseValidatorSyncService.Clock = priorClock;
                Globals.BaseBridgeV4Height = priorV4;
                BaseValidatorSyncService.PendingCache = null;
            }
        }

        /// <summary>A V6 change waits for its delay, then runs; one past the contract's grace period has lapsed, and a new one is proposed.</summary>
        [Fact]
        public void APendingV6Change_IsRunAfterItsDelay_AndReplacedOnceItLapses()
        {
            const long eta = 1_000_000;
            Assert.Equal(BaseValidatorSyncService.V6Step.Propose, BaseValidatorSyncService.PendingStep(0, eta));
            Assert.Equal(BaseValidatorSyncService.V6Step.Wait, BaseValidatorSyncService.PendingStep(eta, eta - 1));
            Assert.Equal(BaseValidatorSyncService.V6Step.Execute, BaseValidatorSyncService.PendingStep(eta, eta));
            Assert.Equal(BaseValidatorSyncService.V6Step.Execute, BaseValidatorSyncService.PendingStep(eta, eta + BaseValidatorSyncService.ProposalGraceSeconds));
            Assert.Equal(BaseValidatorSyncService.V6Step.Propose, BaseValidatorSyncService.PendingStep(eta, eta + BaseValidatorSyncService.ProposalGraceSeconds + 1));
        }

        /// <summary>
        /// The V6 change's network for the left-out tests: <paramref name="seats"/> seats, the first three on the contract with
        /// an outsider that leaves; the rest are added. Returns the keys, the network, the validator in turn and what was sent.
        /// </summary>
        private async Task<(List<V> Keys, Dictionary<string, string> At, BaseSignerSetTests.ValidatorNetwork Network, V First, string Contract, string Outsider)> V6ChangeNetwork(int seats, string name)
        {
            await Start();
            if (BlockchainData.GetBlockByHeight(1) == null)
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock { Height = 1, Hash = "change-point-1", Transactions = new List<VerifiedXCore.Models.Transaction>() });
            var keys = Enumerable.Range(0, seats).Select(_ => NewKey()).ToList();
            var at = new Dictionary<string, string>();
            for (var i = 0; i < keys.Count; i++)
            {
                var v = keys[i];
                at[$"10.0.7.{i + 1}"] = v.Address;
                AccountData.GetAccounts().InsertSafe(new Account { Address = v.Address, PublicKey = v.Pub, PrivateKey = "0" + v.Key.secret.ToString("x") });
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = 30 + i, Hash = $"reg{30 + i}-{Guid.NewGuid():N}",
                    Transactions = new List<VerifiedXCore.Models.Transaction> { new()
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "rg" + i,
                        Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = $"10.0.7.{i + 1}", FrostPublicKey = v.Pub, IsS3C = false }),
                    } },
                });
            }
            VBTCValidatorRegistry.InvalidateCache();
            for (var i = 0; i < BaseSignerSetPolicy.SettleBlocks + 4 * BaseValidatorSyncService.SubmitTurnBlocks; i++) await Apply(Tip + 1);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            var outsider = "0x" + new string('d', 40);
            var seed = VerifiedXCore.Utilities.VrfSeed.SeedMaterialAt(1)!;
            var first = keys.Take(3).OrderBy(k => BaseSignerSetPolicy.RankOf(seed, Base(k)), StringComparer.Ordinal).First();
            return (keys, at, new BaseSignerSetTests.ValidatorNetwork(at), first, ContractFor(name), outsider);
        }

        /// <summary>
        /// On the V6 contract: an added seat that signs its own seat for the validators that check it, and not for
        /// the validator in turn, does not hold the change back. Those it signed for hand its signature back, and the change
        /// goes with every added seat; before, the shorter change was refused and only the removal went.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_AnAddedSeatThatSignsOnlyForTheCheckers_GoesInWithTheChange()
        {
            var (keys, at, network, first, contract, outsider) = await V6ChangeNetwork(5, nameof(FromTheV6Height_AnAddedSeatThatSignsOnlyForTheCheckers_GoesInWithTheChange));
            using var seats = new SeatsInForce(keys, rolesHeight: 1);
            using var v6 = new V6From(0);
            using var asValidator = new AsValidator(first, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(keys[0]), Base(keys[1]), Base(keys[2]), outsider }, VbtcbTypedData.MessageVersionV6, 3, 5));
            var picky = at.Single(x => x.Value == keys[4].Address).Key;
            network.Refuses = (ip, asker) => ip == picky && asker == first.Address;
            var sent = new List<(string Function, object[] Args)>();
            var (priorFactory, priorSubmit, priorEta) = (Globals.HttpClientFactory, BaseValidatorSyncService.SubmitForTests, BaseValidatorSyncService.PendingChangeEtaForTests);
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, args) => { lock (sent) sent.Add((f, args)); return Task.FromResult<string?>("0xtx"); };
            BaseValidatorSyncService.PendingChangeEtaForTests = () => Task.FromResult<System.Numerics.BigInteger?>(0);
            try
            {
                BaseValidatorSyncService.ForgetLeftOutAnswers();
                await BaseValidatorSyncService.SyncOnceAsync();
                System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("proposeValidatorChange", fn);
                var add = new[] { Base(keys[3]), Base(keys[4]) }.OrderBy(a => a, StringComparer.Ordinal).ToList();
                Assert.Equal(add, (List<string>)args[0]);
                Assert.Equal(new[] { outsider }, (List<string>)args[1]);
                var digest = VbtcbTypedData.ProposeValidatorChangeDigest(add, new[] { outsider }, 1, 5, BaseBridgeService.BaseChainId, contract);
                Assert.Equal(add, ((List<byte[]>)args[4]).Select(b => ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList());
            }
            finally
            {
                Globals.HttpClientFactory = priorFactory;
                BaseValidatorSyncService.SubmitForTests = priorSubmit;
                BaseValidatorSyncService.PendingChangeEtaForTests = priorEta;
                BaseValidatorSyncService.ForgetLeftOutAnswers();
            }
        }

        /// <summary>
        /// On the V6 contract, end to end: three added seats that stop answering one round after another no longer
        /// stop the change's additions after three rounds; the two that keep answering go in with the removal.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_AddedSeatsDroppingOutRoundAfterRound_DoNotStopTheOthers()
        {
            var (keys, at, network, first, contract, outsider) = await V6ChangeNetwork(8, nameof(FromTheV6Height_AddedSeatsDroppingOutRoundAfterRound_DoNotStopTheOthers));
            using var seats = new SeatsInForce(keys, rolesHeight: 1);
            using var v6 = new V6From(0);
            using var asValidator = new AsValidator(first, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(keys[0]), Base(keys[1]), Base(keys[2]), outsider }, VbtcbTypedData.MessageVersionV6, 3, 5));
            // keys[3] answers nothing, keys[4] only its first request, keys[5] only its first two; keys[6] and keys[7] stay.
            var answersFor = new Dictionary<string, int> { [at.Single(x => x.Value == keys[3].Address).Key] = 0,
                [at.Single(x => x.Value == keys[4].Address).Key] = 1, [at.Single(x => x.Value == keys[5].Address).Key] = 2 };
            var requests = new Dictionary<string, int>();
            network.Refuses = (ip, _) =>
            {
                if (!answersFor.TryGetValue(ip, out var answers)) return false;
                lock (requests) { requests[ip] = requests.TryGetValue(ip, out var n) ? n + 1 : 1; return requests[ip] > answers; }
            };
            var sent = new List<(string Function, object[] Args)>();
            var (priorFactory, priorSubmit, priorEta) = (Globals.HttpClientFactory, BaseValidatorSyncService.SubmitForTests, BaseValidatorSyncService.PendingChangeEtaForTests);
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, args) => { lock (sent) sent.Add((f, args)); return Task.FromResult<string?>("0xtx"); };
            BaseValidatorSyncService.PendingChangeEtaForTests = () => Task.FromResult<System.Numerics.BigInteger?>(0);
            try
            {
                BaseValidatorSyncService.ForgetLeftOutAnswers();
                await BaseValidatorSyncService.SyncOnceAsync();
                System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
                var (fn, args) = Assert.Single(sent);
                Assert.Equal("proposeValidatorChange", fn);
                var add = new[] { Base(keys[6]), Base(keys[7]) }.OrderBy(a => a, StringComparer.Ordinal).ToList();
                Assert.Equal(add, (List<string>)args[0]);
                Assert.Equal(new[] { outsider }, (List<string>)args[1]);
            }
            finally
            {
                Globals.HttpClientFactory = priorFactory;
                BaseValidatorSyncService.SubmitForTests = priorSubmit;
                BaseValidatorSyncService.PendingChangeEtaForTests = priorEta;
                BaseValidatorSyncService.ForgetLeftOutAnswers();
            }
        }

        /// <summary>
        /// On a contract that takes seat signatures, each new validator signs its seat alone, so a newcomer that signs for
        /// anyone goes in whatever list the others make. Here one newcomer is offline, one signs only for the validators
        /// that check it (never for the validator in turn), and one answers normally: the change adds the two that signed,
        /// with their seat signatures. With list signatures the offline one made the full list unreachable, and the one that
        /// signed only for the checkers kept every shorter list from being signed.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_WithSeatSignatures_AnOfflineAndASelectiveNewcomer_DoNotHoldBackAnHonestOne()
        {
            var (keys, at, network, first, contract, outsider) = await V6ChangeNetwork(6, nameof(FromTheV6Height_WithSeatSignatures_AnOfflineAndASelectiveNewcomer_DoNotHoldBackAnHonestOne));
            using var seats = new SeatsInForce(keys, rolesHeight: 1);
            using var v6 = new V6From(0);
            using var asValidator = new AsValidator(first, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            string IpOf(V v) => at.Single(x => x.Value == v.Address).Key;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(keys[0]), Base(keys[1]), Base(keys[2]), outsider }, VbtcbTypedData.MessageVersionV6, 3, 5, SeatSignatures: true));
            network.Down.Add(IpOf(keys[3]));                                              // offline
            network.Refuses = (ip, asker) => ip == IpOf(keys[4]) && asker == first.Address; // signs for the checkers only
            var sent = await ProposedV6(network);
            var (fn, args) = Assert.Single(sent);
            Assert.Equal("proposeValidatorChange", fn);
            var add = new[] { Base(keys[4]), Base(keys[5]) }.OrderBy(a => a, StringComparer.Ordinal).ToList();
            Assert.Equal(add, (List<string>)args[0]);
            Assert.Equal(new[] { outsider }, (List<string>)args[1]);
            Assert.Equal(add, ((List<byte[]>)args[4]).Select((b, i) => ValidatorEthKeyService.RecoverSigner(
                VbtcbTypedData.AcceptSeatDigest(add[i], 1, 5, BaseBridgeService.BaseChainId, contract), "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant()).ToList());
            var digest = VbtcbTypedData.ProposeValidatorChangeDigest(add, new[] { outsider }, 1, 5, BaseBridgeService.BaseChainId, contract);
            Assert.True(((List<byte[]>)args[3]).Count >= 3);
            Assert.All((List<byte[]>)args[3], b => Assert.Contains(ValidatorEthKeyService.RecoverSigner(digest, "0x" + Convert.ToHexString(b), personalMessage: false)!.ToLowerInvariant(),
                keys.Take(3).Select(Base)));
        }

        /// <summary>
        /// With seat signatures, two newcomers that each sign only for a different one of the validators checking them (and
        /// never for the validator in turn) go in with the honest one: the seat signature either checker got is handed back,
        /// and it holds for the list with both.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_WithSeatSignatures_NewcomersAnsweringDifferentCheckers_GoInTogether()
        {
            var (keys, at, network, first, contract, outsider) = await V6ChangeNetwork(6, nameof(FromTheV6Height_WithSeatSignatures_NewcomersAnsweringDifferentCheckers_GoInTogether));
            using var seats = new SeatsInForce(keys, rolesHeight: 1);
            using var v6 = new V6From(0);
            using var asValidator = new AsValidator(first, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            string IpOf(V v) => at.Single(x => x.Value == v.Address).Key;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(new[] { Base(keys[0]), Base(keys[1]), Base(keys[2]), outsider }, VbtcbTypedData.MessageVersionV6, 3, 5, SeatSignatures: true));
            var checkers = keys.Take(3).Where(k => k != first).ToList();
            network.Refuses = (ip, asker) =>
                (ip == IpOf(keys[3]) && asker != checkers[0].Address) || (ip == IpOf(keys[4]) && asker != checkers[1].Address);
            var sent = await ProposedV6(network);
            var (fn, args) = Assert.Single(sent);
            Assert.Equal("proposeValidatorChange", fn);
            Assert.Equal(keys.Skip(3).Select(Base).OrderBy(a => a, StringComparer.Ordinal), (List<string>)args[0]);
        }

        /// <summary>
        /// With seat signatures, a replacement whose shorter list would leave the contract below its minimum still gathers the
        /// seat signature the validators hand back: three on the contract, two of them leaving, and two newcomers, one of
        /// which signs only for the validators that check it. Both newcomers join with the two removals.
        /// </summary>
        [Fact]
        public async Task FromTheV6Height_WithSeatSignatures_AReplacementAtTheMinimum_GathersTheSeatItLacks()
        {
            var (keys, at, network, first, contract, _) = await V6ChangeNetwork(5, nameof(FromTheV6Height_WithSeatSignatures_AReplacementAtTheMinimum_GathersTheSeatItLacks));
            using var seats = new SeatsInForce(new[] { first }.Concat(keys.Skip(3)), rolesHeight: 1);   // the seats: the one in turn and the two newcomers
            using var v6 = new V6From(0);
            using var asValidator = new AsValidator(first, contract);
            string Base(V v) => BaseSignerSetPolicy.BaseAddressOf(v.Pub).ToLowerInvariant();
            string IpOf(V v) => at.Single(x => x.Value == v.Address).Key;
            BaseBridgeService.ReadSignerViewForTests = () => Task.FromResult<BaseBridgeService.SignerView?>(
                new BaseBridgeService.SignerView(keys.Take(3).Select(Base).ToList(), VbtcbTypedData.MessageVersionV6, 2, 5, SeatSignatures: true));
            var selective = keys.Skip(3).OrderBy(Base, StringComparer.Ordinal).First();
            network.Refuses = (ip, asker) => ip == IpOf(selective) && asker == first.Address;
            var sent = await ProposedV6(network);
            var (fn, args) = Assert.Single(sent);
            Assert.Equal("proposeValidatorChange", fn);
            Assert.Equal(keys.Skip(3).Select(Base).OrderBy(a => a, StringComparer.Ordinal), (List<string>)args[0]);
            Assert.Equal(keys.Take(3).Where(k => k != first).Select(Base).OrderBy(a => a, StringComparer.Ordinal), (List<string>)args[1]);
        }

        /// <summary>One pass of the V6 sender as the validator in turn, with no change pending; what it sent.</summary>
        private static async Task<List<(string Function, object[] Args)>> ProposedV6(BaseSignerSetTests.ValidatorNetwork network)
        {
            var sent = new List<(string Function, object[] Args)>();
            var (priorFactory, priorSubmit, priorEta) = (Globals.HttpClientFactory, BaseValidatorSyncService.SubmitForTests, BaseValidatorSyncService.PendingChangeEtaForTests);
            Globals.HttpClientFactory = network;
            BaseValidatorSyncService.SubmitForTests = (f, args) => { lock (sent) sent.Add((f, args)); return Task.FromResult<string?>("0xtx"); };
            BaseValidatorSyncService.PendingChangeEtaForTests = () => Task.FromResult<System.Numerics.BigInteger?>(0);
            try
            {
                BaseValidatorSyncService.ForgetLeftOutAnswers();
                BaseValidatorSyncService.SignerViewCache = null;
                await BaseValidatorSyncService.SyncOnceAsync();
                System.Threading.SpinWait.SpinUntil(() => BaseSignerSetTests.ValidatorNetwork.Answering == 0, TimeSpan.FromSeconds(10));
                return sent;
            }
            finally
            {
                Globals.HttpClientFactory = priorFactory;
                BaseValidatorSyncService.SubmitForTests = priorSubmit;
                BaseValidatorSyncService.PendingChangeEtaForTests = priorEta;
                BaseValidatorSyncService.ForgetLeftOutAnswers();
            }
        }
    }
}
