using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The security figures route (trust model of 3 December 2026, section 7): the bonded stake, the Bitcoin locked for
    /// vBTC.b, and every public vault address with its Bitcoin, threshold and holders, read from chain state. Driven through
    /// the controller.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SecurityFiguresTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorBond = Globals.ValidatorBondHeight;

        public SecurityFiguresTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"secfig_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorBondHeight = 100;
            Globals.LastBlock = new Block { Height = 2_000 };
        }

        public void Dispose()
        {
            Globals.ValidatorBondHeight = _priorBond;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static void Bond(string address, long exitHeight = 0, bool released = false) =>
            BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Insert(new ValidatorBondRow
            {
                Address = address, BondedAtHeight = 150, FundedSinceHeight = 200, ExitHeight = exitHeight, Released = released,
            });

        private static void Key(string uid, string script, int generation, bool retired, int holders, int threshold) =>
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Insert(new VaultDepositScriptRow
            {
                ScriptHex = script, SmartContractUID = uid, DepositAddress = "bc1q" + script, Generation = generation,
                Holders = Enumerable.Range(0, holders).Select(i => $"xHolder{i:D3}").ToList(), MinSigners = threshold,
                RetiredAtVfxHeight = retired ? 900 : 0,
            });

        private static void Coin(string outpoint, string script, long sats, VaultCoinStatus status) =>
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Insert(new VaultCoinRow
            {
                Outpoint = outpoint, SmartContractUID = "v1", ValueSats = sats, Status = status, ScriptHex = script, CreatedInHeight = 1,
            });

        [Fact]
        public async Task TheRoute_ShowsTheBondedStake_TheLockedBitcoin_AndEveryPublicVaultAddress()
        {
            Bond("xA"); Bond("xB"); Bond("xC", exitHeight: 950);            // in its exit wait (to 2,150): still bonded
            Bond("xD", exitHeight: 10);                                      // unlocked at 1,210
            Bond("xE", released: true);                                      // held nothing
            BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Insert(new ValidatorBondRow { Address = "#seeded", BondedAtHeight = 100 });

            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "l1", AmountSats = 300_000, UnlockedAmountSats = 100_000 });
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "l2", AmountSats = 50_000, IsUnlocked = true });

            Key("v1", "aa", 0, retired: true, holders: 90, threshold: 50);
            Key("v1", "bb", 1, retired: false, holders: 146, threshold: 81);
            Coin("t1:0", "aa", 40_000, VaultCoinStatus.Unspent);             // left at the retired address
            Coin("t2:0", "bb", 500_000, VaultCoinStatus.Unspent);
            Coin("t3:0", "bb", 20_000, VaultCoinStatus.Pinned);              // pinned: still in the vault
            Coin("t4:0", "bb", 70_000, VaultCoinStatus.Spent);               // gone

            var json = JObject.Parse(await new VBTCController().GetSecurityFigures());
            Assert.True(json["Success"]!.Value<bool>(), json.ToString());
            var f = json["Figures"]!;
            Assert.Equal(2_000, f["AsOfHeight"]!.Value<long>());
            Assert.Equal(3, f["Bonds"]!.Value<int>());
            Assert.Equal(15_000M, f["BondedVfx"]!.Value<decimal>());
            Assert.Equal(200_000, f["BridgeLockedSats"]!.Value<long>());
            Assert.Equal(560_000, f["PublicVaultSats"]!.Value<long>());
            Assert.Equal(40_000, f["RetiredAddressSats"]!.Value<long>());

            var addresses = f["PublicVaultAddresses"]!.ToObject<List<JObject>>()!;
            Assert.Equal(2, addresses.Count);
            var current = addresses.Single(a => a["Generation"]!.Value<int>() == 1);
            Assert.Equal(146, current["Holders"]!.Value<int>());
            Assert.Equal(81, current["Threshold"]!.Value<int>());
            Assert.Equal(520_000, current["BitcoinSats"]!.Value<long>());
            Assert.True(addresses.Single(a => a["Generation"]!.Value<int>() == 0)["Retired"]!.Value<bool>());
        }

        [Fact]
        public async Task WithNothingOnChain_TheRouteAnswersWithZeros()
        {
            var json = JObject.Parse(await new VBTCController().GetSecurityFigures());
            Assert.True(json["Success"]!.Value<bool>(), json.ToString());
            Assert.Equal(0, json["Figures"]!["Bonds"]!.Value<int>());
            Assert.Empty(json["Figures"]!["PublicVaultAddresses"]!);
        }
    }
}
