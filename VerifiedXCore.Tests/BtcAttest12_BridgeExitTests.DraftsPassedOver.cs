using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A caster that holds a burn's exit over a rewind votes for another producer than one whose draft makes that exit on another vault, or cancels it, while there is
    /// another. It never holds the chain up: a few are passed over in a round, in the first two rounds of a height, they are taken when no other is left, and a block the
    /// casters agreed on is taken as any.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>Producers that answer a caster's checks, each serving its draft.</summary>
        private sealed class Producers : HttpMessageHandler, IHttpClientFactory, IDisposable
        {
            private readonly (IHttpClientFactory, ConcurrentDictionary<string, NetworkValidator>, ConcurrentBag<Peers>) _prior = (Globals.HttpClientFactory, Globals.NetworkValidators, Globals.BlockCasters);
            private readonly Dictionary<string, Models.Block> _drafts = new();
            private readonly HashSet<string> _onProbation = new();
            private readonly Queue<V> _keys = new(Enumerable.Range(0, 8).Select(_ => NewKey()).OrderBy(v => ProofUtility.ComputeVrf(v.Pub, Globals.LastBlock.Height + 1, Globals.LastBlock.Hash).VrfNumber));
            public List<Proof> Proofs { get; } = new();

            public Producers() => (Globals.HttpClientFactory, Globals.NetworkValidators, Globals.BlockCasters) = (this, new(), new());

            /// <summary>One more producer, behind those there are.</summary>
            public string Add(bool onProbation, params VfxTx[] carries)
            {
                var (by, at, height) = (_keys.Dequeue(), $"10.7.0.{Proofs.Count + 1}", Globals.LastBlock.Height + 1);
                Globals.NetworkValidators[by.Address] = new NetworkValidator { Address = by.Address, IPAddress = at, PublicKey = by.Pub, IsFullyTrusted = true, LastSeen = TimeUtil.GetTime(), CheckFailCount = 0 };
                var reward = new VfxTx { FromAddress = "Coinbase_BlkRwd", ToAddress = by.Address, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Amount = 0.0M };
                reward.Build();
                var block = new Models.Block
                {
                    Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = Globals.LastBlock.Hash, Validator = by.Address, ChainRefId = BlockchainData.ChainRef,
                    Transactions = carries.Prepend(reward).ToList(), Timestamp = TimeUtil.GetTime(), NumOfTx = carries.Length + 1, ValidatorAnswer = ProofUtility.ComputeVrf(by.Pub, height, Globals.LastBlock.Hash).ProofHash,
                };
                block.MerkleRoot = block.MerkleRootOf();
                block.Hash = block.GetBlockHash();
                block.ValidatorSignature = VerifiedXCore.Services.SignatureService.CreateSignature(block.Hash, by.Key, by.Pub);
                _drafts[at] = block;
                if (onProbation) _onProbation.Add(at);
                var vrf = ProofUtility.ComputeVrf(by.Pub, height, Globals.LastBlock.Hash);
                Proofs.Add(new Proof { Address = by.Address, IPAddress = at, BlockHeight = height, PublicKey = by.Pub, PreviousBlockHash = Globals.LastBlock.Hash, VRFNumber = vrf.VrfNumber, ProofHash = vrf.ProofHash });
                return by.Address;
            }

            /// <summary>A round's search for a producer, as the casting loop runs it: the one found, those checked, and those the check is counted against.</summary>
            public async Task<(string? Winner, List<string> Checked, List<string> Counted)> Round()
            {
                ProofUtility.StartOfSearch();
                var height = Globals.LastBlock.Height + 1;
                List<string> excluded = new(), asked = new(), counted = new();
                var candidate = Proofs.First();
                while (candidate != null)
                {
                    Assert.True(asked.Count < 20, "the search ends");
                    asked.Add(candidate.Address);
                    if ((await ProofUtility.VerifyWinnerAvailability(candidate, height)).Item1) break;
                    if (BlockcasterNode.CountsAgainstCandidate(Globals.NetworkValidators[candidate.Address], candidate.Address, height)) counted.Add(candidate.Address);
                    excluded.Add(candidate.Address);
                    candidate = await BlockcasterNode.NextCandidateAsync(Proofs, excluded);
                }
                return (candidate?.Address, asked, counted);
            }

            public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var (path, at) = (request.RequestUri!.AbsolutePath, request.RequestUri.Host);
                var body = path.Contains("/GetWalletVersion") ? "999.0.0" : path.Contains("/GetBlockHeight") ? "999999" : path.Contains("/ProducerReady") ? _onProbation.Contains(at) ? "probation" : "true"
                    : path.Contains("/VerifyBlock/") && _drafts.TryGetValue(at, out var block) ? JsonConvert.SerializeObject(block) : "0";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            }

            void IDisposable.Dispose()
            {
                (Globals.HttpClientFactory, Globals.NetworkValidators, Globals.BlockCasters) = _prior;
                ProofUtility.StartOfSearch();
                Dispose();
            }
        }

        /// <summary>A burn whose exit a restore removed, that exit, and one of the same burn on another vault.</summary>
        private async Task<(string Vault, string Burn, VfxTx Exit, VfxTx Elsewhere)> AnExitHeldAndOneElsewhere()
        {
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var second = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(second.Script, 1_000_000);
            var secondLock = await Lock(second.Uid, 0.004M);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            await ARestoreRemoves(() => Mine(exit));
            Globals.LastBlock.Hash = $"tip-{Guid.NewGuid():N}";                                           // no other test's tip: the rounds on one are counted
            return (vault, burn, exit, HoldersExit(burn, (secondLock, second.Uid, 0.004M)));
        }

        [Theory]
        [InlineData("elsewhere", true)]
        [InlineData("cancelled", true)]
        [InlineData("raised", false)]
        [InlineData("as it was", false)]
        [InlineData("elsewhere, and nothing is held here", false)]
        public async Task ADraftThatTakesTheExitElsewhere_IsPassedOver_WhileThereIsAnother(string draft, bool passedOver)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (_, burn, exit, elsewhere) = await AnExitHeldAndOneElsewhere();
            using var producers = new Producers();
            if (draft.EndsWith("held here")) DbContext.DB_vBTC.DropCollection(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CollectionName);
            var first = producers.Add(false, draft switch { "as it was" => exit, "cancelled" => Control(burn, BtcWithdrawals.CancelAction), "raised" => Control(burn, BtcWithdrawals.RateAction, 20), _ => elsewhere });
            var other = producers.Add(false);
            foreach (var skipped in new[] { passedOver, passedOver, false })                              // casters that cannot agree so go along in the third round
            {
                var (winner, asked, counted) = await producers.Round();
                Assert.Equal(skipped ? other : first, winner);
                Assert.Equal(skipped ? new[] { first, other } : new[] { first }, asked);
                Assert.Empty(counted);
            }
        }

        /// <summary>
        /// Every caster names the first producer until its own search is over, and those that know nothing of the exit after it. A caster that holds the exit votes for the other
        /// one whatever they name, so three of five elect that one; the others go by the count.
        /// </summary>
        [Fact]
        public async Task ACastersVote_LeavesOutWhomItPassedOver_WhateverTheOthersName()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (_, _, _, elsewhere) = await AnExitHeldAndOneElsewhere();
            using var producers = new Producers();
            var (first, other) = (producers.Add(false, elsewhere), producers.Add(false));
            string? Vote(int nameTheOther) => BlockcasterNode.ThisCastersVote(Enumerable.Range(0, 5).Select(i => producers.Proofs[i < nameTheOther ? 1 : 0]).ToList(), Globals.LastBlock.Height + 1)?.Key;

            Assert.Equal(other, (await producers.Round()).Winner);
            Assert.All(new[] { 1, 2, 3, 5 }, named => Assert.Equal(other, Vote(named)));
            Assert.Equal(first, Vote(0));                                                                 // nobody has another
            await producers.Round();
            ProofUtility.TakeThePassedOver();
            Assert.Equal(first, Vote(1));
            Assert.Equal(first, (await producers.Round()).Winner);                                        // the third round of the height
            Assert.Equal(first, Vote(1));

            DbContext.DB_vBTC.DropCollection(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CollectionName);
            Globals.LastBlock.Hash += "x";                                                                // another tip, for a caster that holds nothing
            foreach (var proof in producers.Proofs) (proof.PreviousBlockHash, proof.ProofHash) = (Globals.LastBlock.Hash, "");
            ProofUtility.StartOfSearch();
            Assert.Equal(new[] { first, first, other }, new[] { 1, 2, 3 }.Select(Vote));
        }

        /// <summary>
        /// The exit that goes elsewhere is found behind as many others as a block may carry: what is held of a burn is read once a draft, and an exit no block can carry for its
        /// size is not read at all. A draft of thousands costs a caster no more than its share of the round's window.
        /// </summary>
        [Fact]
        public async Task ADraftOfManyExits_IsLookedThrough_WithinItsShareOfTheWindow()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (_, burn, exit, elsewhere) = await AnExitHeldAndOneElsewhere();
            var held = DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.Carried>(VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.CollectionName);
            var row = Assert.Single(held.FindAll().ToList(), r => r.ExitParts.Count > 0);
            row.ExitParts.AddRange(Enumerable.Repeat(row.ExitParts[0], 60).ToList());                     // one look at what is held of the burn takes a while
            held.Update(row);
            (bool Found, long Ms) Look(IEnumerable<VfxTx> before)
            {
                var looking = System.Diagnostics.Stopwatch.StartNew();
                return (VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.DraftRefusal(new Models.Block { Transactions = before.Append(elsewhere).ToList() }) != null, looking.ElapsedMilliseconds);
            }
            Look(new[] { exit });
            Assert.All(new[] { Look(Enumerable.Repeat(exit, 60)), Look(Enumerable.Range(0, 100).Select(i => Control(NewBurn(), BtcWithdrawals.CancelAction)).ToList()) }, look => Assert.True(look.Found, $"{look.Ms} ms"));

            var tooLarge = Newtonsoft.Json.Linq.JObject.Parse(exit.Data);
            tooLarge["Allocations"] = new Newtonsoft.Json.Linq.JArray(Enumerable.Repeat(new Newtonsoft.Json.Linq.JObject { ["LockId"] = "a" }, 50_000));
            var (found, ms) = Look(new[] { new VfxTx { TransactionType = exit.TransactionType, Data = tooLarge.ToString(Formatting.None) } });
            Assert.True(found && ms < 1_000, $"{found}, {ms} ms");

            var thousands = Look(Enumerable.Repeat(Control(burn, BtcWithdrawals.RateAction, 20), 12_000));
            Assert.True(thousands.Ms < 4_000, $"{thousands.Ms} ms");
        }

        [Fact]
        public async Task DraftsPassedOver_NeverLeaveTheRoundWithoutAProducer()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            var (_, _, _, elsewhere) = await AnExitHeldAndOneElsewhere();
            using var producers = new Producers();
            var all = new List<string> { producers.Add(false, elsewhere) };

            // The only one there is: taken after all. And the casters agreed on it: its block is fetched as any.
            var (winner, asked, counted) = await producers.Round();
            Assert.Equal((all[0], 2, 0), (winner, asked.Count, counted.Count));
            Assert.True((await ProofUtility.VerifyValAvailability("10.7.0.1", all[0], Globals.LastBlock.Height + 1)).Item1);

            // Every node's draft has it: the round checks four more, not one for each, beside the two on probation it passes over.
            all.AddRange(Enumerable.Range(0, 7).Select(i => producers.Add(onProbation: i < 2, elsewhere)));
            (winner, asked, counted) = await producers.Round();
            Assert.Equal(all[ProofUtility.MaxPassedOverForAnExit + ProofUtility.MaxPassedOverOnProbation], winner);
            Assert.Equal(all.Take(7), asked);
            Assert.Empty(counted);
        }
    }
}
