using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault whose code names its validators more than once is compared with its key ceremony name by name, each once. It
    /// withdraws and is re-keyed as a vault that names each once: the same signers, the same thresholds, the same coins.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private async Task<(string Uid, NBitcoin.Script Script)> CreateVaultNamingItsHolders(int times)
        {
            var address = NewTaprootAddress();
            var uid = FrostDkgAttestation.NewContractUid();
            var names = Enumerable.Repeat(Signers.Select(s => s.Address), times).SelectMany(n => n).ToList();
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, address, snapshot: names);
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Build();
            await Apply(Tip + 1, tx);
            Assert.NotNull(BtcAttestStore.ScriptRowForVault(uid));
            return (uid, ScriptOf(address));
        }

        /// <summary>What a vault's withdrawal, re-key and sweep come to, without the parts that differ from vault to vault.</summary>
        private async Task<string> WithdrawReKeyAndWithdrawAgain(string uid, NBitcoin.Script script)
        {
            var seen = new List<string>();
            var first = await Mine(Request(uid, 0.0005M));
            var pin = Assert.Single(Row(first, uid).Pins);
            var paying = BtcTx.Parse(pin.TxHex, Network.Main);
            BtcWithdrawalSigner.SettleBlocksOverride = 0;
            seen.Add($"signers {string.Join(",", BtcWithdrawalSigner.SignersOf(uid))}");
            seen.Add($"min signers {BtcAttestStore.ScriptRowForVault(uid)!.MinSigners}");
            foreach (var signer in Signers)
                seen.Add($"{signer.Address} may sign: {FrostSigningAuthorization.Authorize(Announce(uid, script, first.Hash, paying, signer.Address)).Item1}");
            await SignAndConfirm(pin);
            seen.Add($"first withdrawal {Row(first, uid).State}");
            return string.Join("\n", seen);
        }

        private async Task<string> ReKeyed(string uid, IReadOnlyList<V> stillHere)
        {
            var seen = new List<string>();
            var ceremony = Ceremony(uid, stillHere, 2, stillHere[0].Address);
            await Mine(RekeyTx(uid, ceremony.Proof));
            var keys = BtcAttestStore.ScriptRowsForVault(uid);
            seen.Add($"keys {keys.Count}, holders {string.Join(",", keys[1].Holders)}, min signers {keys[1].MinSigners}");
            seen.Add($"first key's signers {BtcWithdrawalSigner.SignersOf(uid).Count}, new key's {string.Join(",", BtcWithdrawalSigner.SignersOf(ceremony.KeyUid))}");
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            await SignAndConfirm(Assert.Single(sweep.Pins));
            seen.Add($"sweep {BtcAttestStore.Withdrawal(sweep.Ref)!.State}");
            var request = await Mine(Request(uid, 0.0005M));
            var pin = Assert.Single(Row(request, uid).Pins);
            var paying = BtcTx.Parse(pin.TxHex, Network.Main);
            seen.Add($"new key signs: {FrostSigningAuthorization.Authorize(Announce(ceremony.KeyUid, ceremony.Script, request.Hash, paying, stillHere[1].Address)).Item1}");
            await SignAndConfirm(pin);
            seen.Add($"withdrawal under the new key {Row(request, uid).State}");
            return string.Join("\n", seen);
        }

        [Fact]
        public async Task AVaultNamingItsValidatorsManyTimes_WithdrawsAndIsReKeyed_AsOneNamingEachOnce()
        {
            await Start();
            var ordinary = await CreateVaultNamingItsHolders(1);
            var repeated = await CreateVaultNamingItsHolders(500);
            await Deposit(ordinary.Script, 200_000);
            await Deposit(repeated.Script, 200_000);

            var before = await WithdrawReKeyAndWithdrawAgain(ordinary.Uid, ordinary.Script);
            Assert.Equal(before, await WithdrawReKeyAndWithdrawAgain(repeated.Uid, repeated.Script));
            Assert.Contains("first withdrawal Settled", before);

            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            Assert.True(BtcAttestStore.ScriptRowForVault(ordinary.Uid)!.RekeyDueSinceVfxHeight > 0);
            Assert.True(BtcAttestStore.ScriptRowForVault(repeated.Uid)!.RekeyDueSinceVfxHeight > 0);
            var after = await ReKeyed(ordinary.Uid, stillHere);
            Assert.Equal(after, await ReKeyed(repeated.Uid, stillHere));
            Assert.Contains("withdrawal under the new key Settled", after);
        }
    }
}
