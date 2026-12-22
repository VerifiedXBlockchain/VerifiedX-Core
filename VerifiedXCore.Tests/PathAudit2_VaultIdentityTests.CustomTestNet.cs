using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's creation with every rule height the custom testnet has, not only the ones a test sets: a UID made for its
    /// owner, a ceremony among the seats in force, and a key that 55% of them sign with. The seats are written as the change
    /// point before would have left them.
    /// </summary>
    public partial class PathAudit2_VaultIdentityTests
    {
        /// <summary>The custom testnet's network settings and rule heights, and every setting as it was once disposed.</summary>
        private sealed class CustomTestNet : IDisposable
        {
            private readonly Dictionary<FieldInfo, object?> _fields = typeof(Globals).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => !f.IsLiteral && !f.IsInitOnly).ToDictionary(f => f, f => f.GetValue(null));
            private readonly long _privacyGate = Globals.VbtcPrivacyDisableHeight; // a property, not a field
            private readonly Dictionary<string, decimal> _burns = new(Globals.ForgedVfxBurns), _corrections = new(Globals.ShieldedSupplyCorrections);

            public CustomTestNet()
            {
                Globals.IsTestNet = true;
                Globals.IsCustomTestNet = true;
                Globals.AddressPrefix = 0x89;
                Globals.BTCNetwork = NBitcoin.Network.VfxSignet;
                Globals.ApplyNetworkHeights();
            }

            public void Dispose()
            {
                foreach (var (field, value) in _fields) field.SetValue(null, value);
                Globals.VbtcPrivacyDisableHeight = _privacyGate;
                foreach (var (address, amount) in _burns) Globals.ForgedVfxBurns[address] = amount;
                foreach (var (asset, amount) in _corrections) Globals.ShieldedSupplyCorrections[asset] = amount;
            }
        }

        /// <summary>
        /// An owner and ten seats with addresses of the custom testnet: the seats in force at <paramref name="height"/> and the
        /// block before it. From the seats' height a public vault's ceremony is judged against them alone.
        /// </summary>
        private void SeedTheCustomTestNet(long height)
        {
            _owner = NewKey();
            _validators = Enumerable.Range(0, 10).Select(_ => NewKey()).ToList();
            _address = FrostDkgAttestation.DeriveTaprootAddress(_groupKey, FrostDkgAttestation.ConsensusNetwork)!;
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _owner.Address, Balance = 100M, Nonce = 0 });
            var seats = _validators.Select(v => v.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            foreach (var judged in new[] { height - 1, height })
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection)
                    .Upsert(new SeatSetRow { ChangePointHeight = ValidatorSeats.ChangePointAtOrBelow(judged - 1), Members = seats, Reference = seats.Count });
        }

        /// <summary>
        /// The creation a wallet makes is taken on both sides of the height, at admission and in a block. The same creation
        /// with a space in its proof is taken below the height and refused from it.
        /// </summary>
        [Fact]
        public async Task UnderTheCustomTestNetsRules_AVaultIsCreated_WithTheProofItsCeremonyWrites()
        {
            using var network = new CustomTestNet();
            var height = Globals.ContractTextBoundHeight;
            Assert.Equal(Globals.CustomTestNetReportV4RulesHeight, height);
            SeedTheCustomTestNet(height);

            Transaction Creation(string uid, int thresholdPercent = FrostDkgAttestation.PairThresholdPercent, bool exact = true)
            {
                var feature = VaultFeature(uid, proofBlockHeight: height - 5, thresholdPercent: thresholdPercent);
                var made = (TokenizationV2Feature)feature.FeatureFeatures;
                if (!exact) made.DKGProof = made.DKGProof.Insert(8, " ");
                return Create(uid, Body(uid, feature));
            }
            async Task Judged(Transaction tx, long at, string? refusal)
            {
                foreach (var (ok, why) in new[] { await Verify(tx, at, TimeUtil.GetTime()), await Admit(tx, at) })
                    Assert.Equal((refusal == null, refusal), (ok, ok ? null : why));
            }

            var honest = Creation(FrostDkgAttestation.NewContractUid(_owner.Address));
            await Judged(honest, height - 1, null);
            await Judged(honest, height, null);
            var spaced = Creation(FrostDkgAttestation.NewContractUid(_owner.Address), exact: false);
            await Judged(spaced, height - 1, null);
            await Judged(spaced, height, ProofRefusal);

            // The network's earlier rules are in force here too: a UID made for nobody, and a key that 67% sign with.
            await Judged(Creation(FrostDkgAttestation.NewContractUid()), height, "A vBTC V2 vault's UID is made from its owner's address: this one was not made for the address creating the vault.");
            await Judged(Creation(FrostDkgAttestation.NewContractUid(_owner.Address), thresholdPercent: 67), height, "A public vault's key signs with 6 of its 10 holders (55%); this one names 7.");
        }
    }
}
