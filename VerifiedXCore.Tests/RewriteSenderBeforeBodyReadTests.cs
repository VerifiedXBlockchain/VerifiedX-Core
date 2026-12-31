using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// VerifyTX refuses an Update(), Transfer() or Evolve function from an address that may not make it before any rule
    /// reads a contract body: the royalty and evolving rules run the stored body, and a refused call pays no fee. The
    /// refusal is the one the function dispatch gives; the sender's own rewrites still have their bodies read and pass.
    /// Every contract run on the call's flow is counted by a <see cref="ContractReadBudget"/> the test opens around
    /// VerifyTX (the body rules' own reads are counted in their nested budget, not this one).
    /// </summary>
    [Collection("DbContextSequential")]
    public class RewriteSenderBeforeBodyReadTests : IDisposable
    {
        private const long Rules = 1000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorRoyaltyRules = Globals.RoyaltyRewriteRulesHeight;
        private readonly long _priorEvolveRules = Globals.EvolveRulesHeight;
        private readonly (PrivateKey Key, string Pub, string Address) _minter = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _stranger = NewKey();

        public RewriteSenderBeforeBodyReadTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"rewrite_sender_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.RoyaltyRewriteRulesHeight = Rules;
            Globals.EvolveRulesHeight = Rules;
            Globals.LastBlock = new Block { Height = Rules - 1 };
            foreach (var account in new[] { _minter, _owner, _stranger })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = account.Address, Balance = 1000M, Nonce = 0 });
        }

        public void Dispose()
        {
            Globals.RoyaltyRewriteRulesHeight = _priorRoyaltyRules;
            Globals.EvolveRulesHeight = _priorEvolveRules;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        /// <summary>A body with a 5% royalty to the minter and the Evolving feature.</summary>
        private string Body(string uid, string description = "fixture")
        {
            var features = new List<SmartContractFeatures>
            {
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Royalty,
                    FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = _minter.Address }),
                },
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Evolving,
                    FeatureFeatures = JArray.FromObject(new[]
                    {
                        new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" },
                        new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" },
                    }),
                },
            };
            return VbtcTestContracts.BuildContractData(uid, _minter.Address, features, description: description);
        }

        /// <summary>An NFT minted by the minter and sold to the owner, unlocked.</summary>
        private (string Uid, string Body) SoldNft()
        {
            var uid = Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
            var body = Body(uid);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = _minter.Address, OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0,
            });
            return (uid, body);
        }

        private static Transaction Call(string function, string uid, string? body, (PrivateKey Key, string Pub, string Address) sender, string to)
        {
            var call = body == null
                ? JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, MD5List = "NA", ToAddress = to } })
                : JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = "NA", ToAddress = to } });
            var tx = new Transaction
            {
                FromAddress = sender.Address, ToAddress = to, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.NFT_TX, Data = call,
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        /// <summary>VerifyTX at admission, with the contract runs it made outside the body rules' own budget.</summary>
        private static async Task<(bool Ok, string Message, int Runs)> Verify(Transaction tx)
        {
            using var budget = ContractReadBudget.Begin();
            var (ok, message) = await TransactionValidatorService.VerifyTX(tx);
            return (ok, message, budget.Spent.Runs);
        }

        [Fact]
        public async Task A_strangers_transfer_or_update_is_refused_as_not_the_owner_before_any_body_is_read()
        {
            var (uid, _) = SoldNft();
            var calls = new[]
            {
                (Call("Transfer()", uid, null, _stranger, _stranger.Address), "You are attempting to transfer a Smart contract you don't own."),
                (Call("Transfer()", uid, "", _stranger, _stranger.Address), "You are attempting to transfer a Smart contract you don't own."),
                (Call("Transfer()", uid, Body(uid, "other"), _stranger, _stranger.Address), "You are attempting to transfer a Smart contract you don't own."),
                (Call("Update()", uid, null, _stranger, _stranger.Address), "You are attempting to update a SC you don't own."),
                (Call("Update()", uid, Body(uid, "other"), _stranger, _stranger.Address), "You are attempting to update a SC you don't own."),
                // The minter no longer owns what it sold.
                (Call("Update()", uid, "", _minter, _minter.Address), "You are attempting to update a SC you don't own."),
            };
            foreach (var (tx, refusal) in calls)
            {
                var (ok, message, runs) = await Verify(tx);
                Assert.False(ok);
                Assert.Equal(refusal, message);
                Assert.Equal(0, runs);
            }
        }

        [Fact]
        public async Task An_evolution_by_anyone_but_the_minter_or_to_anyone_but_the_owner_is_refused_before_any_body_is_read()
        {
            var (uid, _) = SoldNft();
            var calls = new[]
            {
                (Call("Evolve()", uid, null, _stranger, _owner.Address), "You are attempting to evolve a Smart contract you don't own."),
                (Call("Evolve()", uid, Body(uid, "stage 2"), _owner, _owner.Address), "You are attempting to evolve a Smart contract you don't own."),
                (Call("Evolve()", uid, Body(uid, "stage 2"), _minter, _stranger.Address), "You are attempting to evolve a Smart contract you don't own."),
                (Call("Devolve()", uid, "", _stranger, _owner.Address), "You are attempting to devolve a Smart contract you don't own."),
                (Call("ChangeEvolveStateSpecific()", uid, Body(uid, "stage 2"), _stranger, _owner.Address), "You are attempting to devolve/evolve a Smart contract you don't own."),
            };
            foreach (var (tx, refusal) in calls)
            {
                var (ok, message, runs) = await Verify(tx);
                Assert.False(ok);
                Assert.Equal(refusal, message);
                Assert.Equal(0, runs);
            }
        }

        [Fact]
        public async Task The_owners_transfer_and_update_and_the_minters_evolution_still_pass_with_their_bodies_read()
        {
            var (uid, body) = SoldNft();

            var (okTransfer, transferMessage, _) = await Verify(Call("Transfer()", uid, body, _owner, _stranger.Address));
            Assert.True(okTransfer, transferMessage);

            var (okUpdate, updateMessage, updateRuns) = await Verify(Call("Update()", uid, Body(uid, "updated"), _owner, _owner.Address));
            Assert.True(okUpdate, updateMessage);
            Assert.True(updateRuns > 0, "the royalty rule reads the stored and the carried body of a rewrite");

            // Update also reads and keeps the stored Evolving feature. Exercise the evolution's own read.
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            var (okEvolve, evolveMessage, evolveRuns) = await Verify(Call("Evolve()", uid, Body(uid, "stage 2"), _minter, _owner.Address));
            Assert.True(okEvolve, evolveMessage);
            Assert.True(evolveRuns > 0);
        }

        [Fact]
        public async Task The_owner_is_still_refused_by_the_body_rules_after_the_sender_check()
        {
            var (uid, _) = SoldNft();
            var (ok, message, runs) = await Verify(Call("Update()", uid, "", _owner, _owner.Address));
            Assert.False(ok);
            Assert.StartsWith("A contract's Royalty feature cannot be changed after creation", message);
            Assert.True(runs > 0);

            // The stored body's features were read once and kept: the same refusal again runs no contract code.
            var (okAgain, messageAgain, runsAgain) = await Verify(Call("Update()", uid, "", _owner, _owner.Address));
            Assert.False(okAgain);
            Assert.Equal(message, messageAgain);
            Assert.Equal(0, runsAgain);
        }

        [Fact]
        public async Task A_rewrite_of_a_locked_or_changing_hands_contract_is_refused_before_any_body_is_read()
        {
            var (uid, _) = SoldNft();
            var stored = SmartContractStateTrei.GetSmartContractState(uid)!;
            stored.IsLocked = true;
            SmartContractStateTrei.UpdateSmartContract(stored);
            var calls = new[]
            {
                (Call("Update()", uid, "", _owner, _owner.Address), "You are attempting to update a SC that is locked."),
                (Call("Transfer()", uid, "", _owner, _stranger.Address), "You are attempting to transfer a Smart contract that is locked."),
                (Call("Evolve()", uid, "", _minter, _owner.Address), "You are attempting to evolve a Smart contract that is locked."),
            };
            foreach (var (tx, refusal) in calls)
            {
                var (ok, message, runs) = await Verify(tx);
                Assert.False(ok);
                Assert.Equal(refusal, message);
                Assert.Equal(0, runs);
            }

            stored.IsLocked = false;
            stored.NextOwner = _stranger.Address;
            SmartContractStateTrei.UpdateSmartContract(stored);
            var (okNext, nextMessage, nextRuns) = await Verify(Call("Update()", uid, "", _owner, _owner.Address));
            Assert.False(okNext);
            Assert.Equal("You are attempting to update a SC that has a new owner assigned to it.", nextMessage);
            Assert.Equal(0, nextRuns);
        }

        [Fact]
        public async Task The_sender_is_checked_before_the_carried_body_is_read()
        {
            var (uid, _) = SoldNft();
            var refusedBody = NEW29_ContractCodeTests.WithCode(Body(uid), "var checked = validateSig(\"message\", \"xAddress\", \"c2ln.22\")");

            var (okStranger, strangerMessage, _) = await Verify(Call("Update()", uid, refusedBody, _stranger, _stranger.Address));
            Assert.False(okStranger);
            Assert.Equal("You are attempting to update a SC you don't own.", strangerMessage);

            var (okOwner, ownerMessage, _) = await Verify(Call("Update()", uid, refusedBody, _owner, _owner.Address));
            Assert.False(okOwner);
            Assert.Equal("Contract code may not call validateSig().", ownerMessage);
        }

        [Fact]
        public async Task With_the_strict_data_reader_the_call_is_read_as_the_dispatch_reads_it()
        {
            var priorStrict = Globals.StrictDataReaderHeight;
            try
            {
                Globals.StrictDataReaderHeight = Rules;
                var (uid, body) = SoldNft();

                var (ok, message, runs) = await Verify(Call("Transfer()", uid, null, _stranger, _stranger.Address));
                Assert.False(ok);
                Assert.Equal("You are attempting to transfer a Smart contract you don't own.", message);
                Assert.Equal(0, runs);

                var (okOwner, ownerMessage, _) = await Verify(Call("Transfer()", uid, body, _owner, _stranger.Address));
                Assert.True(okOwner, ownerMessage);
            }
            finally
            {
                Globals.StrictDataReaderHeight = priorStrict;
            }
        }

        [Fact]
        public async Task A_call_on_a_contract_that_does_not_exist_is_left_to_the_dispatch()
        {
            var (ok, message, runs) = await Verify(Call("Transfer()", "missing:1", null, _stranger, _stranger.Address));
            Assert.False(ok);
            Assert.Equal("SC does not exist.", message);
            Assert.Equal(0, runs);
        }
    }
}
