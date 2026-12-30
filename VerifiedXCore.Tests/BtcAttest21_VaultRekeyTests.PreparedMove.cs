using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static ExecuteS3CVaultMoveRawPayload SignedMove(JObject p, string vault, V who)
        {
            string S(string m) => SignatureService.CreateSignature(m, who.Key, who.Pub);
            var (sid, t) = ((string)p["SessionId"]!, (long)p["StartTimestamp"]!);
            return new ExecuteS3CVaultMoveRawPayload
            {
                SmartContractUID = vault, OwnerAddress = who.Address, CeremonyId = (string)p["CeremonyId"]!, SessionId = sid,
                StartTimestamp = t, StartSignature = S($"{sid}.{who.Address}.{t}"),
                ShareDistributionTimestamp = t + 1, ShareDistributionSignature = S($"{sid}.{who.Address}.{t + 1}"),
                DelegationSignature = p["CoordinatorAddress"]?.Type == JTokenType.String
                    ? S(FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, (string)p["CeremonyId"]!, (string)p["CoordinatorAddress"]!)) : null!,
            };
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AStartedMove_CanTakeOnlyOneNewTimePerSecond(bool signed)
        {
            var next = Guid.NewGuid().ToString("N");
            var count = 0;
            string NewId() => $"{next}:{++count}";
            var at = DateTime.UtcNow.AddSeconds(-5);
            var prepared = FrostCoordinatorKeys.PrepareMove(next, "owner", 1, signed, NewId, at);
            Assert.NotNull(prepared.Id);
            var key = FrostCoordinatorKeys.Peek(prepared.Id!);
            Assert.Equal(signed, key != null);
            Assert.True(FrostCoordinatorKeys.TakeMove(prepared.Id!, key, at));
            for (int i = 0; i < 300; i++)
                Assert.True(FrostCoordinatorKeys.PrepareMove(next, "owner", 1, signed, NewId, at.AddMilliseconds(i)).Wait);
            Assert.Equal(1, count);
            var later = FrostCoordinatorKeys.PrepareMove(next, "owner", 1, signed, NewId, at.AddSeconds(1));
            Assert.NotNull(later.Id);
            Assert.NotEqual(prepared.Id, later.Id);
            Assert.True(FrostCoordinatorKeys.TakeMove(later.Id!, FrostCoordinatorKeys.Peek(later.Id!), at.AddSeconds(1)));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefusedMoveExecution_LeavesTheNextKeyTimeInPlace(bool signed)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight);
            string? held = null;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Tip + 1;
                Globals.CeremonyStartSignedHeight = signed ? Tip + 1 : long.MaxValue;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                var api = new VBTCController();
                var ask = new VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address };
                long NextTime() => long.Parse(BtcVaultKeys.KeyUidTime(BtcVaultKeys.NewKeyUid(key)));
                var before = NextTime();
                for (int i = 0; i < 300; i++)
                {
                    var prepared = JObject.Parse(api.PrepareS3CVaultMoveRaw(ask));
                    held = (string)prepared["CeremonyId"]!;
                    var answer = JObject.Parse(await api.ExecuteS3CVaultMoveRaw(SignedMove(prepared, vault, Signers[0])));
                    Assert.False((bool)answer["Success"]!);
                }
                Assert.InRange(NextTime(), before + 1, Math.Max(before, TimeUtil.GetTime()) + 2);
            }
            finally
            {
                if (held != null && FrostCoordinatorKeys.Peek(held) is { } waiting) FrostCoordinatorKeys.Claim(held, waiting);
                if (!signed && held != null) FrostCoordinatorKeys.TakeMove(held, null, DateTime.UtcNow);
                (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight) = prior;
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(300)]
        public async Task VaultCreation_LeavesAPreparedMoveAndItsKeyTimeWithTheOwner(int attempts)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight);
            string? held = null;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Globals.CeremonyStartSignedHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var api = new VBTCController();
                var ask = new VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address };
                JObject Prepare() => JObject.Parse(api.PrepareS3CVaultMoveRaw(ask));
                var owner = SignedMove(Prepare(), vault, Minter);
                held = owner.CeremonyId;
                var waiting = FrostCoordinatorKeys.Peek(held);
                Assert.NotNull(waiting);
                for (int i = 0; i < attempts; i++)
                {
                    var move = SignedMove(Prepare(), vault, Signers[0]);
                    Assert.Equal(held, move.CeremonyId);
                    var creation = new ExecuteMPCCeremonyRawPayload
                    {
                        OwnerAddress = move.OwnerAddress, CeremonyId = move.CeremonyId, SessionId = move.SessionId,
                        StartTimestamp = move.StartTimestamp, StartSignature = move.StartSignature,
                        ShareDistributionTimestamp = move.ShareDistributionTimestamp,
                        ShareDistributionSignature = move.ShareDistributionSignature, DelegationSignature = move.DelegationSignature
                    };
                    var reply = JObject.Parse(await api.ExecuteMPCCeremonyRaw(creation));
                    Assert.False((bool)reply["Success"]!);
                    Assert.Contains("vault creation", (string)reply["Message"]!);
                    Assert.Same(waiting, FrostCoordinatorKeys.Peek(held));
                }
                Assert.Equal(held, (string)Prepare()["CeremonyId"]!);
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                var preparedAt = long.Parse(BtcVaultKeys.KeyUidTime(held));
                var next = long.Parse(BtcVaultKeys.KeyUidTime(BtcVaultKeys.NewKeyUid(key)));
                Assert.InRange(next, preparedAt + 1, Math.Max(preparedAt + 1, TimeUtil.GetTime()));
                Assert.Contains("cannot be reached", await api.ExecuteS3CVaultMoveRaw(owner));
            }
            finally
            {
                if (held != null && FrostCoordinatorKeys.Peek(held) is { } waiting) FrostCoordinatorKeys.Claim(held, waiting);
                (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight) = prior;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APreparedMove_StaysWithItsOwnerUntilTheCeremonyCanStart(bool anotherAddress)
        {
            var prior = (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight);
            string? held = null;
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Globals.CeremonyStartSignedHeight = Tip + 1;
                await Apply(Tip + 1, MoveBy(Minter, vault));
                var api = new VBTCController();
                var ask = new VBTCS3CVaultMovePayload { SmartContractUID = vault, OwnerAddress = Minter.Address };
                JObject Prepare() => JObject.Parse(api.PrepareS3CVaultMoveRaw(ask));
                var prepared = Prepare();
                held = (string)prepared["CeremonyId"]!;
                var own = SignedMove(prepared, vault, Minter);
                if (anotherAddress)
                {
                    var refused = JObject.Parse(await api.ExecuteS3CVaultMoveRaw(SignedMove(Prepare(), vault, Signers[0])));
                    Assert.False((bool)refused["Success"]!);
                }
                else
                {
                    var key = BtcAttestStore.ScriptRowForVault(vault)!;
                    key.MoveRequestedBy = Signers[0].Address;
                    BtcAttestStore.SaveScript(key);
                    Assert.Contains("earlier owner", await api.ExecuteS3CVaultMoveRaw(own));
                    key.MoveRequestedBy = Minter.Address;
                    key.Generation++;
                    BtcAttestStore.SaveScript(key);
                    Assert.Contains("this vault's next key", await api.ExecuteS3CVaultMoveRaw(own));
                    key.Generation--;
                    BtcAttestStore.SaveScript(key);
                }

                // The owner's request reaches the named validators, which are offline in this fixture.
                var answer = JObject.Parse(await api.ExecuteS3CVaultMoveRaw(own));
                Assert.Contains("cannot be reached", (string)answer["Message"]!);
                Assert.Equal(held, (string)Prepare()["CeremonyId"]!);
            }
            finally
            {
                if (held != null && FrostCoordinatorKeys.Peek(held) is { } waiting) FrostCoordinatorKeys.Claim(held, waiting);
                (Globals.S3CVaultMoveHeight, Globals.CeremonyStartSignedHeight) = prior;
            }
        }
    }
}
