using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A list of validators that a peer sends (<see cref="P2PValidatorServer.SendNetworkValidatorList"/>) is looked at once for each address in it, and few lists at a time, of all
    /// peers together. What a list says of each validator is taken as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ValidatorListTests : BtcAttestTestBase
    {
        private readonly (bool, long) _prior = (Globals.ValidatorLivenessSweepComplete, Globals.GossipCooldownUntil);

        public ValidatorListTests() : base(realMainnetRules: false)
        {
            Globals.BannedIPs ??= new();
            Clear();
            (Globals.ValidatorLivenessSweepComplete, Globals.GossipCooldownUntil) = (false, 0); // a new one is not dialled first
        }

        public override void Dispose()
        {
            Clear();
            (Globals.ValidatorLivenessSweepComplete, Globals.GossipCooldownUntil) = _prior;
            base.Dispose();
        }

        private static void Clear()
        {
            Globals.NetworkValidators.Clear();
            Globals.MessageLocks.Clear();
            foreach (var ip in Globals.BannedIPs.Keys.Where(ip => ip.StartsWith("172.30."))) Globals.BannedIPs.TryRemove(ip, out _);
        }

        /// <summary>What a validator says of itself, signed so many seconds ago.</summary>
        private static NetworkValidator Said(V who, int secondsAgo = 0)
        {
            var message = $"{who.Address}:{TimeUtil.GetTime() - secondsAgo}:{who.Pub}";
            return new() { IPAddress = "93.184.216.34", Address = who.Address, UniqueName = "v", PublicKey = who.Pub, SignatureMessage = message, Signature = SignatureService.CreateSignature(message, who.Key, who.Pub) };
        }

        private static V Known()
        {
            var who = NewKey();
            Globals.NetworkValidators[who.Address] = Said(who);
            return who;
        }

        private static Task Send(int from, IEnumerable<NetworkValidator> list) =>
            new P2PValidatorServer { Context = RefusedTransactionPlacesTests.Caller(RefusedTransactionPlacesTests.AddressOf(from)) }.SendNetworkValidatorList(JsonConvert.SerializeObject(list));

        private static bool Banned(int from) => Globals.BannedIPs.ContainsKey(RefusedTransactionPlacesTests.AddressOf(from));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AList_IsCheckedOnce_ForEachAddressInIt(bool signedAnew)
        {
            await Start();
            var (one, other) = (Known(), Known());
            Globals.NetworkValidators[one.Address].CheckFailCount = Globals.NetworkValidators[other.Address].CheckFailCount = 7;
            using var judged = new RefusedTransactionPlacesTests.Judgements(one.Address, other.Address);

            await Send(1, Enumerable.Range(0, 100).Select(i => Said(one, signedAnew ? i : 0)).Append(Said(other)));

            Assert.Equal(2, judged.Begun);
            Assert.All(new[] { one, other }, v => Assert.Equal(0, Globals.NetworkValidators[v.Address].CheckFailCount));
            Assert.False(Banned(1));
        }

        /// <summary>Each of a list's entries still counts towards the ban of a peer that sends mostly wrong ones, checked or not.</summary>
        [Fact]
        public async Task AListOfWrongEntries_StillBansItsSender()
        {
            await Start();
            var wrong = Said(NewKey());
            wrong.Signature = Said(NewKey()).Signature;
            await Send(2, Enumerable.Repeat(wrong, 6));
            Assert.True(Banned(2));
            await Send(3, Enumerable.Repeat(wrong, 5));
            Assert.False(Banned(3));
        }

        [Fact]
        public async Task BesideABlock_FewListsBegin_OfAllAddressesTogether_AndEveryListIsTakenInTheEnd()
        {
            await Start();
            var known = Enumerable.Range(0, 60).Select(_ => Known()).ToArray();
            foreach (var v in Globals.NetworkValidators.Values) v.CheckFailCount = 7;
            var unknown = NewKey(); // it gets in once peers enough have named it
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = unknown.Address, Balance = 5_000M, Nonce = 0 });
            await Task.Delay(2_000); // an earlier test may have used up what begins at once
            using var judged = new RefusedTransactionPlacesTests.Judgements(known.Select(k => k.Address).ToArray());
            var before = (Globals.PeerRequestBytes, Globals.GlobalConnectionCount);
            Task[] lists;
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                var watch = Stopwatch.StartNew();
                lists = known.Select((k, i) => Task.Run(() => Send(10 + i, new[] { Said(k), Said(unknown) }))).ToArray();
                await Task.Delay(1_500);
                Assert.InRange(judged.Begun, 1, RefusedTransactionPlacesTests.MostBesideABlock(watch.ElapsedMilliseconds));
            }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
            await Task.WhenAll(lists).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(known.Length, judged.Begun);
            Assert.All(known.Append(unknown), v => Assert.Equal(0, Globals.NetworkValidators[v.Address].CheckFailCount));
            Assert.Equal(before, (Globals.PeerRequestBytes, Globals.GlobalConnectionCount));
            Assert.DoesNotContain(Enumerable.Range(10, 60), Banned);
        }

        /// <summary>A long list takes a turn for each part of it: beside a block it is looked at no faster than short ones, and after it to its end.</summary>
        [Fact]
        public async Task BesideABlock_ALongListIsLookedAtInParts_AndToItsEndAfterIt()
        {
            await Start();
            var known = Enumerable.Range(0, 1_000).Select(_ => Known()).ToArray();
            foreach (var v in Globals.NetworkValidators.Values) v.CheckFailCount = 7;
            var list = known.Select(k => Said(k)).ToArray();
            await Task.Delay(2_000); // an earlier test may have used up what begins at once
            using var judged = new RefusedTransactionPlacesTests.Judgements(known.Select(k => k.Address).ToArray());
            Task sent;
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try
            {
                var watch = Stopwatch.StartNew();
                sent = Task.Run(() => Send(1, list));
                await Task.Delay(1_500);
                Assert.InRange(judged.Begun, 1, 25 * RefusedTransactionPlacesTests.MostBesideABlock(watch.ElapsedMilliseconds));
            }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
            await sent.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(known.Length, judged.Begun);
            Assert.All(Globals.NetworkValidators.Values, v => Assert.Equal(0, v.CheckFailCount));
            Assert.False(Banned(1));
        }
    }
}
