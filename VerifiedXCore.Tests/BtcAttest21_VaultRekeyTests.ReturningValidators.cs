using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Extensions;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// One block that moves vaults to new keys and registers validators that left long ago, in turn or the re-keys first: the bonds come
        /// out the same, and the index of the keys' holders is not brought up to date for each of them.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockOfReKeysAndReturningValidators_BringsTheIndexUpToDateOnce(bool inTurn) => await WithSiblingRules(true, async () =>
        {
            var prior = (Globals.ValidatorBondHeight, Globals.KeyShareHoldHeight);
            try
            {
                await Start();
                const int count = 6;
                var vaults = new List<string>();
                for (var i = 0; i < count; i++) vaults.Add((await CreateVault(H1 + 1 + i, keyHolders: Signers)).Uid);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var rekeys = vaults.Select(v => RekeyTx(v, Ceremony(v, stillHere, 2, stillHere[0].Address).Proof)).ToList();
                Globals.KeyShareHoldHeight = 1;
                Globals.ValidatorBondHeight = Tip + 1;
                await Apply(Tip + 1); // the bonds start here
                const long exit = 5;
                var height = Tip + 1 + (ValidatorBond.LeastWaitAfter(exit) / BtcAttestRules.EpochBlocks + 1) * BtcAttestRules.EpochBlocks; // the same place in its epoch
                Assert.InRange(height, exit + ValidatorBond.LeastWaitAfter(exit), exit + ValidatorBond.MostWaitAfter(exit) - 1);
                // One of them holds a share of every key replaced in the block, the others of none.
                var held = Signers[3];
                var back = Enumerable.Range(0, count).Select(i => i == count - 1 ? held : NewKey()).ToList();
                var bonds = BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                foreach (var v in back) bonds.Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 2, ExitHeight = exit });
                foreach (var v in stillHere)
                {
                    bonds.Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 2, FundedSinceHeight = 2 });
                    var h = height - 10 + stillHere.IndexOf(v);
                    BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = $"h{h}-{Guid.NewGuid():N}", Transactions = new List<VfxTx> { Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h) } });
                }
                var registrations = back.Select(v => Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER, height)).ToList();
                BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db); // as the check of the block leaves it
                var made = BtcVaultKeys.KeyHolderIndex.MadeForTests;
                await Apply(height, (inTurn ? rekeys.Zip(registrations, (a, b) => new[] { a, b }).SelectMany(p => p) : rekeys.Concat(registrations)).ToArray());
                Assert.All(vaults, v => Assert.Equal(1, BtcAttestStore.ScriptRowForVault(v)!.Generation));
                Assert.All(back.SkipLast(1), v => Assert.Equal((height, 0L), (ValidatorBond.Row(v.Address)!.BondedAtHeight, ValidatorBond.Row(v.Address)!.ExitHeight)));
                Assert.Equal(2, ValidatorBond.Row(held.Address)!.BondedAtHeight);
                Assert.InRange(BtcVaultKeys.KeyHolderIndex.MadeForTests - made, 0, 1);
                return true;
            }
            finally { (Globals.ValidatorBondHeight, Globals.KeyShareHoldHeight) = prior; }
        });
    }
}
