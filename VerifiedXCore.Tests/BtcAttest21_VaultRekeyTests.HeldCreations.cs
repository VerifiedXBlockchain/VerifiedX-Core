using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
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
    /// A vault whose creation a rewind removes: Bitcoin paid to its address moves again only once the vault is on the chain.
    /// Its creation goes in again without anybody's doing: as it was signed while a block takes it, from any validator with a
    /// share of its key; after that made anew by its creator's own wallet, up to the age a vault's UID may have.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>A creation as its creator's wallet makes it after a key ceremony of the four validators, all of it that many seconds ago.</summary>
        private VfxTx CreationOfAVault(out string uid, out string address, long ageSeconds = 0, long nonce = 0)
        {
            // As FrostDkgAttestation.NewContractUid(owner) made it then.
            var (then, salt) = (TimeUtil.GetTime() - ageSeconds, Guid.NewGuid().ToString("N")[..16]);
            uid = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"VFX-VAULT-UID|{Minter.Address}|{then}|{salt}"))).ToLowerInvariant()[..32] + $"{salt}:{then}";
            Assert.True(FrostDkgAttestation.UidBoundTo(uid, Minter.Address));
            var groupKey = Convert.ToHexString(new Key().PubKey.ToBytes()[1..]).ToLowerInvariant();
            address = FrostDkgAttestation.DeriveTaprootAddress(groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            var canonical = FrostDkgAttestation.Canonical(Signers.Select(p => p.Address));
            var package = FrostDkgAttestation.KeyPackageHash("pkp|" + uid);
            var message = FrostDkgAttestation.Message(uid, groupKey, address, Minter.Address, 3, canonical, null, package);
            var proof = FrostDkgAttestation.BuildProof(uid, groupKey, address, Minter.Address, 3, canonical,
                Signers.Select(p => new FrostDkgAttestation.Attestation { ValidatorAddress = p.Address, Signature = SignatureService.CreateSignature(message, p.Key, p.Pub) }), package);
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, address, groupKey, snapshot: Signers.Select(s => s.Address), dkgProof: proof);
            var tx = new VfxTx
            {
                Timestamp = then, FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = nonce,
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        /// <summary>The creation is mined in a block of its time and the node goes back below it. What the node holds of it, it held from the block.</summary>
        private async Task MinedAndRemoved(VfxTx creation)
        {
            var slot = await SnapshotHere();
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidatorsAt(10);                                      // blocks of tests share their hashes: the set kept for this height is another test's
            var (ok, why) = await TransactionValidatorService.VerifyTX(creation, false, true, false, null, false, Tip + 1, creation.Timestamp + 5);
            Assert.True(ok, why);
            await Apply(Tip + 1, creation);
            await GoBackTo(slot);
            Assert.Equal(creation.Hash, Assert.Single(SignedRequestCarry.Held()).TxHash);
        }

        private void CreatorsWallet(string? privateKey = null) =>
            AccountData.GetAccounts().InsertSafe(new Account { Address = Minter.Address, PublicKey = Minter.Pub, PrivateKey = privateKey ?? "0" + Minter.Key.secret.ToString("x"), Balance = 100M });

        /// <summary>What a test changes of how the node sends; <paramref name="validator"/> is the address it validates with, or "".</summary>
        private sealed class SendingAs : IDisposable
        {
            private readonly (string, Func<bool>, Func<VfxTx, Task>, long, long, long, long, long) _prior = (Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast, Globals.TXHeightRule4, Globals.VaultUidBoundHeight, Globals.VaultBurnRuleHeight, Globals.PathAuditRulesHeight, Globals.VbtcV2DkgAttestationHeight);
            public readonly List<string> Sent = new();
            public SendingAs(string validator)
            {
                Globals.ValidatorAddress = validator;
                (Globals.VaultUidBoundHeight, Globals.VaultBurnRuleHeight, Globals.PathAuditRulesHeight, Globals.VbtcV2DkgAttestationHeight) = (1, 1, 1, 1);
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = tx => { Sent.Add(tx.Hash); return Task.CompletedTask; };
            }
            /// <summary>The pass this node's loop runs: a validator's over all it holds, another's over what its own wallet sent.</summary>
            public Task Pass() => Globals.ValidatorAddress == "" ? SignedRequestCarry.OwnPassAsync() : SignedRequestCarry.ResubmitDueAsync();
            public void Dispose()
            {
                (Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast, Globals.TXHeightRule4, Globals.VaultUidBoundHeight, Globals.VaultBurnRuleHeight, Globals.PathAuditRulesHeight, Globals.VbtcV2DkgAttestationHeight) = _prior;
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// The vault is on the chain again after one pass and one block, with the same address and key, and nothing is held any
        /// more: from a validator with a share and from the creator's wallet while the creation is young, and from the wallet
        /// alone for the hours after. Hold, the node's own pass, VerifyTX, the block's choice from the mempool and UpdateTreis.
        /// </summary>
        [Theory]
        [InlineData(true, 0)]
        [InlineData(false, 0)]
        [InlineData(false, 2 * 3_600)]
        [InlineData(false, 11 * 3_600)]
        public async Task AVaultWhoseCreationARewindRemoves_IsCreatedAgain_WithoutAnybodysDoing(bool aValidatorWithAShare, long age)
        {
            using var node = new SendingAs(aValidatorWithAShare ? Signers[0].Address : "");
            await Start();
            var creation = CreationOfAVault(out var uid, out var address, age);
            if (aValidatorWithAShare) OldShareOf(uid, RandomKey()); else CreatorsWallet();
            await MinedAndRemoved(creation);
            Assert.Null(BtcAttestStore.ScriptRowForVault(uid));

            await node.Pass();
            await node.Pass();                                                                   // it waits: not sent twice
            var waiting = Assert.Single(await TransactionData.ProcessTxPool());
            Assert.Equal(age == 0, waiting.Hash == creation.Hash);
            Assert.Equal(creation.Data, waiting.Data);
            Assert.Equal((Minter.Address, Minter.Address, 0M), (waiting.FromAddress, waiting.ToAddress, waiting.Amount));
            Assert.False(Assert.Single(SignedRequestCarry.Held()).Reported);

            await Mine(waiting);
            TransactionData.GetPool().DeleteAll();                                               // as applying its block does
            Assert.Equal(uid, BtcAttestStore.ScriptRowForVault(uid)!.KeyUID);
            Assert.Equal(ScriptOf(address).ToHex(), BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex);
            await node.Pass();
            Assert.Empty(SignedRequestCarry.Held());
        }

        /// <summary>
        /// Once nonces are enforced, a creation whose nonce its creator has used for something else since goes in no more as it was
        /// signed: the creator's wallet makes it again at the next nonce, once nothing of its own waits. One whose nonce is still
        /// ahead is not made again beside what comes before it.
        /// </summary>
        [Fact]
        public async Task ACreationWhoseNonceHasPassed_IsMadeAgainAtTheNextOne()
        {
            using var node = new SendingAs("");
            await Start();
            CreatorsWallet();
            var creation = CreationOfAVault(out _, out _, nonce: StateData.GetSpecificAccountStateTrei(Minter.Address)!.Nonce);
            await MinedAndRemoved(creation);
            Globals.TXHeightRule4 = 0;
            void NonceIs(long nonce) { var state = StateData.GetSpecificAccountStateTrei(Minter.Address)!; state.Nonce = nonce; StateData.GetAccountStateTrei().UpdateSafe(state); }

            NonceIs(creation.Nonce - 1);
            await node.Pass();
            Assert.Empty(TransactionData.GetPool().FindAll());
            NonceIs(creation.Nonce + 3);
            var other = new VfxTx { Hash = "another of its own", FromAddress = Minter.Address, ToAddress = Unfunded.Address, Nonce = creation.Nonce + 3, Timestamp = TimeUtil.GetTime() };
            TransactionData.GetPool().InsertSafe(other);
            await node.Pass();
            Assert.Contains("still waiting to be mined", Assert.Single(SignedRequestCarry.Held()).LastRefusal);
            Assert.Single(TransactionData.GetPool().FindAll());
            TransactionData.GetPool().DeleteAll();
            await node.Pass();
            var made = Assert.Single(TransactionData.GetPool().FindAll());
            Assert.Equal((creation.Nonce + 3, creation.Data), (made.Nonce, made.Data));
        }

        /// <summary>
        /// Where nothing can put it back the operator is told, once, and it stays held with its share: a validator without the
        /// creator's account once it is too old for a block; the creator's wallet while it is locked, which makes it again once
        /// it is not; and the wallet too once the vault's UID is older than a block takes.
        /// </summary>
        [Theory]
        [InlineData("a validator", 2 * 3_600)]
        [InlineData("a locked wallet", 2 * 3_600)]
        [InlineData("a wallet too late", 13 * 3_600)]
        public async Task ACreationThatCannotGoInAgain_StaysHeld_AndTheOperatorIsToldOnce(string who, long age)
        {
            using var node = new SendingAs(who == "a validator" ? Signers[0].Address : "");
            await Start();
            var creation = CreationOfAVault(out var uid, out _, age);
            if (who == "a validator") OldShareOf(uid, RandomKey()); else CreatorsWallet(who == "a locked wallet" ? "sealed" : null);
            await MinedAndRemoved(creation);
            for (var pass = 1; pass <= 2; pass++)
            {
                await node.Pass();
                var held = Assert.Single(SignedRequestCarry.Held());
                Assert.True(held.Reported, held.LastRefusal);
                Assert.Equal(pass, held.Attempts);
                Assert.Contains(who switch { "a locked wallet" => "is locked", "a wallet too late" => "within the last 12 hours", _ => "too old for a block" }, held.LastRefusal);
            }
            Assert.Empty(TransactionData.GetPool().FindAll());
            Assert.Empty(node.Sent);
            if (who != "a locked wallet") return;

            var account = AccountData.GetSingleAccount(Minter.Address)!;
            account.PrivateKey = "0" + Minter.Key.secret.ToString("x");
            AccountData.GetAccounts().UpdateSafe(account);
            await node.Pass();
            Assert.Equal(creation.Data, Assert.Single(TransactionData.GetPool().FindAll()).Data);
        }

        /// <summary>
        /// A node that does not validate sends what its own wallet sent and nothing else it holds; one that validates leaves its
        /// passes to the loop that runs with its votes. Neither holds the creation of another's vault it has no share of.
        /// </summary>
        [Fact]
        public async Task AWalletsPass_SendsOnlyWhatIsItsOwn()
        {
            using var node = new SendingAs("");
            await Start();
            var others = CreationOfAVault(out var uid, out _);
            int Hold(VfxTx tx) => SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip + 1, Transactions = new List<VfxTx> { tx } } });
            Assert.Equal(0, Hold(others));
            OldShareOf(uid, RandomKey());                                                        // it validated once, say
            Assert.Equal(1, Hold(others));
            await node.Pass();
            Assert.Empty(TransactionData.GetPool().FindAll());
            Assert.Equal(0, Assert.Single(SignedRequestCarry.Held()).Attempts);

            CreatorsWallet();
            Globals.ValidatorAddress = Signers[0].Address;
            await SignedRequestCarry.OwnPassAsync();
            Assert.Empty(TransactionData.GetPool().FindAll());
            Globals.ValidatorAddress = "";
            await node.Pass();
            Assert.Equal(others.Hash, Assert.Single(TransactionData.GetPool().FindAll()).Hash);
        }
    }
}
