using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>A vault's creation while this node cannot read the text of its code (its disk, its memory): no answer about the vault, neither where it is judged nor where it is applied.</summary>
    public partial class PathAudit2_VaultIdentityTests
    {
        private static T WhileTextFails<T>(Func<Exception> fault, string body, Func<T> act, bool onlyWhereItRuns = false)
        {
            var faults = 0;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            void Fails(string read) { if (read == body) { faults++; throw fault(); } }
            if (onlyWhereItRuns) LedgerIntegrityRules.ReadTextForTests = Fails; else LedgerIntegrityRules.ParseFactsForTests = Fails;
            try { return act(); }
            finally
            {
                LedgerIntegrityRules.ReadTextForTests = LedgerIntegrityRules.ParseFactsForTests = null;
                LedgerIntegrityRules.ForgetStoredFeatureReads();
                Assert.True(faults > 0, "nothing read the text");
            }
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_CONTRACT_CREATE, "memory", false)]
        [InlineData(TransactionType.VBTC_V2_CONTRACT_CREATE, "disk", false)]
        [InlineData(TransactionType.VBTC_V2_CONTRACT_CREATE, "memory", true)]
        [InlineData(TransactionType.NFT_MINT, "memory", false)]
        [InlineData(TransactionType.NFT_MINT, "disk", false)]
        [InlineData(TransactionType.NFT_MINT, "memory", true)]
        public void AVaultsCreation_GetsNoVerdict_WhileItsTextCannotBeRead(TransactionType type, string where, bool onlyWhereItRuns)
        {
            Func<Exception> fault = where == "disk" ? () => new System.IO.IOException("the disk") : () => new OutOfMemoryException();
            var uid = FrostDkgAttestation.NewContractUid();
            var body = Body(uid, VaultFeature(uid));
            var create = Create(uid, body, type);
            Assert.Throws<NodeStateFaultException>(() => WhileTextFails(fault, body, () => Verify(create, Rule).GetAwaiter().GetResult(), onlyWhereItRuns));
            var (ok, why) = Verify(create, Rule).GetAwaiter().GetResult();
            Assert.True(ok, why);

            // One without its key ceremony: neither taken during the fault nor after it.
            var forged = FrostDkgAttestation.NewContractUid();
            var feature = VaultFeature(uid); // another vault's proof
            var forgedBody = Body(forged, feature);
            var forgery = Create(forged, forgedBody, type);
            Assert.Throws<NodeStateFaultException>(() => WhileTextFails(fault, forgedBody, () => Verify(forgery, Rule).GetAwaiter().GetResult(), onlyWhereItRuns));
            (ok, why) = Verify(forgery, Rule).GetAwaiter().GetResult();
            Assert.False(ok);
        }

        /// <summary>The second of two vaults with one deposit address in a block is not let through because its text could not be read.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TwoVaultsWithOneDepositAddress_AreNotTakenInOneBlock_WhileOnesTextCannotBeRead(bool onlyWhereItRuns)
        {
            var (first, second) = (FrostDkgAttestation.NewContractUid(), FrostDkgAttestation.NewContractUid());
            var (a, b) = (Body(first, VaultFeature(first)), Body(second, VaultFeature(second)));
            var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? Registered(string uid, string body)
            {
                using (ContractReadScope(Rule)) return LedgerIntegrityRules.RegisterCreationInBlock(Create(uid, body), created, Rule);
            }
            Assert.Null(Registered(first, a));
            Assert.Throws<NodeStateFaultException>(() => WhileTextFails(() => new OutOfMemoryException(), b, () => Registered(second, b), onlyWhereItRuns));
            created.Remove(second);
            Assert.Contains("same deposit address", Registered(second, b));
        }

        private static IDisposable ContractReadScope(long height) => VerifiedXCore.Trillium.ContractReadScope.Begin(height);

        /// <summary>A creation this node applies while its text cannot be read marks the block as not applied right, rather than leave the vault unknown here alone.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AVaultAppliedWhileItsTextCannotBeRead_FlagsTheBlock(bool onlyWhereItRuns)
        {
            Globals.BitcoinAttestationRecordHeight = Rule;
            foreach (var faulty in new[] { true, false })
            {
                var uid = FrostDkgAttestation.NewContractUid();
                var body = Body(uid, VaultFeature(uid));
                var height = Rule + (faulty ? 0 : 1);
                var block = new Block { Height = height, Hash = "b" + height, StateRoot = "root" + height, Timestamp = BlockTime, Transactions = new List<Transaction> { Create(uid, body) } };
                bool Applied() => StateData.UpdateTreis(block).GetAwaiter().GetResult();
                if (faulty) WhileTextFails(() => new OutOfMemoryException(), body, Applied, onlyWhereItRuns); else Applied();
                Assert.Equal(faulty, StateData.LastApplyHadNodeLocalFault);
            }
            await Task.CompletedTask;
        }
    }
}
