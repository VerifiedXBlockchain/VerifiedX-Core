using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a node keeps in memory of a vault's names, address and key: no more than a key ceremony's have, whatever its code answers. The row of
    /// its key, which every node stores alike, holds what the code names.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>Lines of a contract's code that put a name of about so many characters in "names".</summary>
        private static string OneNameOf(int characters) =>
            $"names = \"{new string('x', characters >> 15)}\"\n" + string.Concat(Enumerable.Repeat("names = names + names\n", 15));

        private static readonly string[] AThousandNames = Enumerable.Range(1, 1_000).Select(i => $"ANobody{i:D4}").ToArray();

        /// <summary>A line of a contract's code that puts a thousand names in "names", and the ceremony's holders after them in every order.</summary>
        private string AThousandNamesAndTheSigners => $"names = \"{string.Join(",", AThousandNames.Concat(Signers.Select(s => s.Address)))}\"";

        /// <summary>The creation of a vault whose code names its ceremony's holders to a check, and what <paramref name="names"/> makes to the apply.</summary>
        private VfxTx CreationNamingOthers(FrostDkgAttestation.Proof made, string names)
        {
            var text = FrostDkgAttestation.Encode(made);
            var body = AnswersByALimit(VbtcTestContracts.VaultContractData(made.ContractUID, Minter.Address, made.TaprootAddress, made.GroupPublicKey, false, made.Participants, dkgProof: text),
                Minter.Address, PastWhatAJudgedReadHas, names: names, dkgProof: text);
            return SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_CONTRACT_CREATE, new[] { new { Function = "Mint()", ContractUID = made.ContractUID, MD5List = "NA", Data = body } });
        }

        /// <summary>What blocks and signers take from the view of a vault.</summary>
        private static (string Names, string Voters, string Signers, string Text) JudgedBy(string uid)
        {
            var feature = VBTCChainView.GetVault(uid)!.Feature;
            static string Joined(IEnumerable<string> names) => string.Join(",", names.OrderBy(n => n, StringComparer.Ordinal));
            return (string.Join(",", feature.ValidatorAddressesSnapshot), Joined(VBTCCancellationVoting.ActiveVoters(uid, Tip)), Joined(VBTCService.ResolveContractSnapshot(uid)),
                string.Join("|", feature.DepositAddress, feature.FrostGroupPublicKey, feature.DKGProof, feature.IsS3C));
        }

        /// <summary>The key's row as it is stored, but for the height it was last written at.</summary>
        private static string RowOf(string uid)
        {
            var row = LiteDB.BsonMapper.Global.ToDocument(BtcAttestStore.ScriptRowForVault(uid)!);
            row.Remove(nameof(VaultDepositScriptRow.LastModifiedHeight));
            return LiteDB.JsonSerializer.Serialize(row);
        }

        /// <summary>
        /// Code can name one list to the check of its creation and another to the apply. Whatever it names there, the vault weighs no more in
        /// memory than others, stays there, and its key's row holds the names as the code gives them. A start changes none of it.
        /// </summary>
        [Theory]
        [InlineData(800_000)]
        [InlineData(3_000_000)]
        [InlineData(0)]
        public async Task NamesNoCheckHasSeen_AreInTheKeysRow_AndCutInMemory(int characters)
        {
            var prior = Globals.VbtcV2DkgAttestationHeight;
            using var heights = new ReadHeights();
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                await Start();
                var (made, usual) = (CeremonyOf(Signers), CeremonyOf(Signers));
                var create = CreationNamingOthers(made, characters > 0 ? OneNameOf(characters) : AThousandNamesAndTheSigners);
                var (ok, why) = await Verify(create, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, create, CreationWith(usual, FrostDkgAttestation.Encode(usual)));

                var row = BtcAttestStore.ScriptRowForVault(made.ContractUID)!;
                Assert.Equal((made.TaprootAddress, made.GroupPublicKey, made.Threshold), (row.DepositAddress, row.GroupKeyHex, row.MinSigners));
                Assert.Equal(characters > 0 ? 1 : 1_000 + Signers.Count, row.Holders.Count);
                Assert.Equal(characters >> 15 << 15, characters > 0 ? row.Holders[0].Length : 0);
                var asStored = RowOf(made.ContractUID);

                var cut = JudgedBy(made.ContractUID);
                var kept = VBTCChainView.GetVault(made.ContractUID)!.Feature.ValidatorAddressesSnapshot;
                Assert.Equal(characters > 0 ? new[] { row.Holders[0][..64] }
                    : AThousandNames.Take(FrostDkgAttestation.MaxParticipants + 1 - Signers.Count).Concat(Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal)), kept);
                // Whoever holds it by the names the code gives votes, as for the usual vault of the same holders.
                Assert.NotEmpty(JudgedBy(usual.ContractUID).Voters);
                Assert.Equal(characters > 0 ? "" : JudgedBy(usual.ContractUID).Voters, cut.Voters);
                Assert.InRange(KeptOf(made), 1, KeptOf(usual) + (characters > 0 ? 1_000 : 60_000));
                Assert.InRange(KeptOf(made), 1, VBTCChainView.MostEntryBytes);

                // A row made again, with the vault in memory and after a start, is the same; so is what blocks go by, kept or read again.
                foreach (var restarted in new[] { false, true })
                {
                    if (restarted) Restart();
                    BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).DeleteMany(k => k.SmartContractUID == made.ContractUID);
                    // (No row says yet since when it is watched, and the apply runs the code with the limits of its block.)
                    using (VerifiedXCore.Services.ContractClock.ForBlock(null, row.CreatedAtVfxHeight))
                    using (VerifiedXCore.Trillium.ContractReadScope.Suspend()) BtcAttestApply.RegisterVaultIfAny(made.ContractUID, row.CreatedAtVfxHeight);
                    Assert.Equal(asStored, RowOf(made.ContractUID));
                    Assert.Equal(cut, JudgedBy(made.ContractUID));
                }
                Restart();
                Assert.Equal(cut, JudgedBy(made.ContractUID));
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>An address behind white space, and a key, longer than any there is: the address stays what the apply watches, and the row as the code has them.</summary>
        [Fact]
        public async Task AnOverlongAddressAndKey_AreCutInMemory_AndTheAddressStays()
        {
            await Start();
            var (uid, address, key) = (FrostDkgAttestation.NewContractUid(), NewTaprootAddress(), "02" + new string('a', 500_000));
            await Apply(Tip + 1, SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_CONTRACT_CREATE, new[] { new { Function = "Mint()", ContractUID = uid, MD5List = "NA",
                Data = VbtcTestContracts.VaultContractData(uid, Minter.Address, new string(' ', 300_000) + address, key, snapshot: Signers.Select(s => s.Address)) } }));
            var row = BtcAttestStore.ScriptRowForVault(uid)!;
            Assert.Equal((address, key), (row.DepositAddress, row.GroupKeyHex));
            for (var pass = 0; pass < 2; pass++, Restart())
            {
                var kept = VBTCChainView.GetVault(uid)!.Feature;
                Assert.Equal((address, key[..256]), (kept.DepositAddress, kept.FrostGroupPublicKey));
                Assert.InRange(VBTCChainView.KeptForTests(uid)!.Value, 1, 3_000);
            }
        }

        /// <summary>Blocks that count every key's holders run no vault's code again, however long the names are that the vaults' code gave the apply.</summary>
        [Fact]
        public async Task CheckBlocks_RunNoVaultsCodeAgain_HoweverLongItsNames()
        {
            using var heights = new ReadHeights();
            var runs = 0;
            try
            {
                await Start();
                var vaults = Enumerable.Range(0, 6).Select(_ => CeremonyOf(Signers)).ToList();
                await Apply(Tip + 1, vaults.Select(made => CreationNamingOthers(made, OneNameOf(3_000_000))).ToArray());
                Globals.CeremonyLivenessHeight = Globals.CheckBlockHealthHeight = Tip + 1;
                SmartContractMain.DecompileForTests = _ => Interlocked.Increment(ref runs);
                foreach (var restarted in new[] { false, true })
                {
                    if (restarted) Restart();
                    for (var check = 0; check < 3; check++)
                    {
                        runs = 0;
                        await Apply(await ToTheBlockBeforeACheck(Signers));
                        // None after a start either: every holder counts alike for either class, so no vault is read for its keys.
                        Assert.Equal(0, runs);
                    }
                }
                Assert.All(vaults, made => Assert.InRange(KeptOf(made), 1, 20_000));
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }
    }
}
