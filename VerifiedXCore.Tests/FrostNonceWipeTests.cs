using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signing nonce is held as bytes that are zeroed once it is signed with or its session is given up, and a text
    /// the signing library hands over is overwritten before its buffer goes back to the library.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostNonceWipeTests
    {
        private static readonly Lazy<(Dictionary<string, string> KeyPackages, string PubkeyPackage)> Dkg = new(FrostAggregateParticipantOrderTests.RealDkg);

        /// <summary>A buffer as the library gives one, and what it held at the moment it was handed back.</summary>
        private static (IntPtr Ptr, Func<byte[]> AtRelease, Action<IntPtr> Release) LibraryText(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            byte[]? seen = null;
            return (ptr, () => seen ?? throw new InvalidOperationException("never released"), released =>
            {
                Assert.Equal(ptr, released);
                seen = new byte[bytes.Length + 1];
                Marshal.Copy(released, seen, 0, seen.Length);
                Marshal.FreeHGlobal(released);
            });
        }

        private static void AssertOverwritten(byte[] atRelease)
        {
            Assert.All(atRelease.Take(atRelease.Length - 1), b => Assert.Equal(FrostNative.WipedFill, b));
            Assert.Equal(0, atRelease[^1]); // the terminator stays: the library measures the buffer it frees by it
        }

        [Fact]
        public void ALibraryText_IsReadWhole_AndOverwrittenBeforeItsBufferGoesBack()
        {
            var (ptr, atRelease, release) = LibraryText("{\"hiding\":\"aa\",\"binding\":\"bb\"}");
            Assert.Equal("{\"hiding\":\"aa\",\"binding\":\"bb\"}", FrostNative.TakeString(ptr, release));
            AssertOverwritten(atRelease());
        }

        [Fact]
        public void ASecretText_ComesBackAsItsTerminatedBytes_AndItsBufferIsOverwritten()
        {
            var (ptr, atRelease, release) = LibraryText("0a1b2c");
            var held = FrostNative.TakeSecret(ptr, release);
            Assert.Equal(Encoding.ASCII.GetBytes("0a1b2c\0"), held);
            AssertOverwritten(atRelease());
        }

        [Fact]
        public void NoText_IsNothingToReadOrRelease()
        {
            Assert.Equal("", FrostNative.TakeString(IntPtr.Zero, _ => throw new InvalidOperationException()));
            Assert.Empty(FrostNative.TakeSecret(IntPtr.Zero, _ => throw new InvalidOperationException()));
        }

        /// <summary>The library's own nonces, held as bytes, sign: the shares aggregate under the group key. Each nonce is zeroed by its signing.</summary>
        [Fact]
        public void ANonceFromTheLibrary_SignsOnce_AndIsZeroedByTheSigning()
        {
            var signers = Dkg.Value.KeyPackages.Keys.OrderBy(a => a, StringComparer.Ordinal).Take(3).ToList();
            var ids = FrostMPCService.BuildAddressToFrostIdentifierMap(FrostAggregateParticipantOrderTests.DkgParticipants);
            var hash = new string('5', 64);
            var commitments = new JObject();
            var secrets = new Dictionary<string, byte[]>();
            foreach (var signer in signers)
            {
                var (commitment, secret, e) = FrostNative.SignRound1Nonces(Dkg.Value.KeyPackages[signer]);
                Assert.Equal(FrostNative.SUCCESS, e);
                Assert.True(secret.Length > 1);
                Assert.Equal(0, secret[^1]);
                Assert.DoesNotContain((byte)0, secret.Take(secret.Length - 1));
                commitments[ids[signer]] = JToken.Parse(commitment);
                secrets[signer] = secret;
            }
            var commitmentsJson = commitments.ToString(Newtonsoft.Json.Formatting.None);

            var shares = new JObject();
            foreach (var signer in signers)
            {
                var (share, e) = FrostNative.SignRound2Signature(Dkg.Value.KeyPackages[signer], secrets[signer], commitmentsJson, hash);
                Assert.Equal(FrostNative.SUCCESS, e);
                shares[ids[signer]] = JToken.Parse(share);
                Assert.All(secrets[signer], b => Assert.Equal(0, b));
            }
            var (signature, error) = FrostNative.SignAggregate(shares.ToString(Newtonsoft.Json.Formatting.None), commitmentsJson, hash, Dkg.Value.PubkeyPackage);
            Assert.Equal(FrostNative.SUCCESS, error);
            Assert.False(string.IsNullOrEmpty(signature));

            // The zeroed bytes are no nonce: a second signing with them gives no share.
            var (again, againError) = FrostNative.SignRound2Signature(Dkg.Value.KeyPackages[signers[0]], secrets[signers[0]], commitmentsJson, hash);
            Assert.NotEqual(FrostNative.SUCCESS, againError);
            Assert.Equal("", again);
        }

        [Fact]
        public void ANonceIsZeroed_WhenTheSigningFails()
        {
            var signer = Dkg.Value.KeyPackages.Keys.First();
            var (_, secret, e) = FrostNative.SignRound1Nonces(Dkg.Value.KeyPackages[signer]);
            Assert.Equal(FrostNative.SUCCESS, e);
            var (share, error) = FrostNative.SignRound2Signature(Dkg.Value.KeyPackages[signer], secret, "not a commitment set", new string('5', 64));
            Assert.NotEqual(FrostNative.SUCCESS, error);
            Assert.Equal("", share);
            Assert.All(secret, b => Assert.Equal(0, b));
        }

        /// <summary>Bytes with no terminator would be read past their end: they are refused before the library sees them, and zeroed.</summary>
        [Fact]
        public void NonceBytesWithoutATerminator_AreRefused_AndZeroed()
        {
            var unterminated = Encoding.ASCII.GetBytes("0a1b2c");
            var (share, error) = FrostNative.SignRound2Signature("key", unterminated, "{}", new string('5', 64));
            Assert.Equal(FrostNative.ERROR_INVALID_PARAMETER, error);
            Assert.Equal("", share);
            Assert.All(unterminated, b => Assert.Equal(0, b));
            Assert.Equal(FrostNative.ERROR_INVALID_PARAMETER, FrostNative.SignRound2Signature("key", Array.Empty<byte>(), "{}", new string('5', 64)).errorCode);
        }

        private static byte[] Nonce() => Encoding.ASCII.GetBytes("0a1b2c\0");

        private static SigningSession Open(string tag, byte[] nonce, long startedSecondsAgo = 0) => new()
        {
            SessionId = tag + "-" + Guid.NewGuid().ToString("N"), LeaderAddress = tag + "-leader", MessageHash = tag + "-hash", SmartContractUID = tag + "-vault",
            WithdrawalRequestHash = tag + "-request", StartTimestamp = TimeUtil.GetTime() - startedSecondsAgo, LeaderStartTimestamp = 1_000,
            SignerAddresses = new List<string>(), NonceSecret = nonce,
        };

        [Fact]
        public void ANonceHandedOut_IsNotZeroedByTheSession_AndTheSessionKeepsNoReference()
        {
            var nonce = Nonce();
            var session = Open("handed", nonce);
            Assert.True(session.TryConsumeNonceSecret(out var handed));
            Assert.Same(nonce, handed);
            Assert.Null(session.NonceSecret);
            session.WipeNonceSecret(); // the session given up afterwards does not reach the bytes being signed with
            Assert.Equal(Nonce(), nonce);
        }

        [Fact]
        public void ASessionGivenUpBeforeItsRound2_HasItsNonceZeroed_AndGivesNoneAfterwards()
        {
            var nonce = Nonce();
            var session = Open("dropped", nonce);
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(session.SessionId, session));
            Assert.True(FrostSessionStorage.DropSigningSession(session.SessionId));
            Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(session.SessionId));
            Assert.All(nonce, b => Assert.Equal(0, b));
            Assert.Null(session.NonceSecret);
            Assert.False(session.TryConsumeNonceSecret(out var handed));
            Assert.Null(handed);
            Assert.False(session.NonceConsumed);
            Assert.False(FrostSessionStorage.DropSigningSession(session.SessionId));
        }

        [Fact]
        public void ASessionPastItsTime_IsCleanedUpWithItsNonceZeroed()
        {
            var stale = Nonce();
            var fresh = Nonce();
            var old = Open("stale", stale, startedSecondsAgo: FrostSessionStorage.SIGNING_UNPROGRESSED_SECONDS + 5);
            var live = Open("fresh", fresh);
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(old.SessionId, old));
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(live.SessionId, live));
            try
            {
                FrostSessionStorage.CleanupOldSessions();
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(old.SessionId));
                Assert.All(stale, b => Assert.Equal(0, b));
                Assert.True(FrostSessionStorage.SigningSessions.ContainsKey(live.SessionId));
                Assert.Equal(Nonce(), fresh);
            }
            finally
            {
                FrostSessionStorage.SigningSessions.TryRemove(old.SessionId, out _);
                FrostSessionStorage.SigningSessions.TryRemove(live.SessionId, out _);
            }
        }

        [Fact]
        public void ASessionSupersededByALaterStart_HasItsNonceZeroed()
        {
            var nonce = Nonce();
            var earlier = Open("superseded", nonce);
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(earlier.SessionId, earlier));
            try
            {
                FrostSessionStorage.DropSupersededSigningSessions(earlier.LeaderAddress, earlier.SmartContractUID, earlier.WithdrawalRequestHash, earlier.InputIndex, 2_000, "the-later-start");
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(earlier.SessionId));
                Assert.All(nonce, b => Assert.Equal(0, b));
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(earlier.SessionId, out _); }
        }

        [Fact]
        public void ASessionNotKept_HasItsNonceZeroed_AndTheOneKeptKeepsIts()
        {
            var keptNonce = Nonce();
            var kept = Open("keep", keptNonce);
            Assert.Null(FrostSessionStorage.TryKeepSigningSession(kept, out _));
            try
            {
                // Its id is another session's.
                var sameIdNonce = Nonce();
                var sameId = Open("keep-other", sameIdNonce);
                sameId.SessionId = kept.SessionId;
                Assert.NotNull(FrostSessionStorage.TryKeepSigningSession(sameId, out var idTaken));
                Assert.True(idTaken);
                Assert.All(sameIdNonce, b => Assert.Equal(0, b));

                // Its room has no place for it: its leader has a session open for the same input.
                var noRoomNonce = Nonce();
                var noRoom = Open("keep", noRoomNonce);
                Assert.NotNull(FrostSessionStorage.TryKeepSigningSession(noRoom, out idTaken));
                Assert.False(idTaken);
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(noRoom.SessionId));
                Assert.All(noRoomNonce, b => Assert.Equal(0, b));

                Assert.Same(kept, FrostSessionStorage.SigningSessions[kept.SessionId]);
                Assert.Equal(Nonce(), keptNonce);
                Assert.True(kept.TryConsumeNonceSecret(out var handed));
                Assert.Same(keptNonce, handed);
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(kept.SessionId, out _); }
        }
    }
}
