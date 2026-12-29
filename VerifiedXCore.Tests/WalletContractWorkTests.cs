using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A contract a block hands to an address of this node is read and saved behind the block (WalletContractWork): the
    /// block's apply waits for it a moment and goes on, so code that takes long to read does not hold up the chain on this
    /// node, and the wallet still ends up with the contracts it can read, in the order the blocks gave them. Driven through
    /// BlockValidatorService.ValidateBlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class WalletContractWorkTests : MembershipChainTestBase
    {
        private readonly bool _priorIgnoreNfts = Globals.IgnoreIncomingNFTs;
        private readonly int _priorTimeout = Globals.NFTTimeout;
        private readonly int _priorMost = WalletContractWork.MostWaiting;
        private readonly V _here = NewKey();
        private readonly V _elsewhere = NewKey();

        public WalletContractWorkTests()
        {
            Globals.IgnoreIncomingNFTs = false; // the config default
            Globals.NFTTimeout = 15;            // the config default
        }

        public override void Dispose()
        {
            SmartContractMain.SmartContractData.CreateForTests = null;
            WalletContractWork.MostWaiting = _priorMost;
            try
            {
                // Bounded: a piece that never ends fails this test instead of holding the whole run.
                if (!Drained().Wait(DrainLimit))
                    throw new TimeoutException($"The wallet's contract work did not drain within {DrainLimit}.");
            }
            finally
            {
                // Also after a timeout: later tests start from the settings and the store this one found.
                Globals.IgnoreIncomingNFTs = _priorIgnoreNfts;
                Globals.NFTTimeout = _priorTimeout;
                base.Dispose();
            }
        }

        /// <summary>How long a test waits for the wallet's work to drain before it fails.</summary>
        private static readonly TimeSpan DrainLimit = TimeSpan.FromMinutes(2);

        /// <summary>Everything the blocks left for the wallet so far is done.</summary>
        private static Task Drained() => WalletContractWork.RunAsync("", () => Task.CompletedTask);

        /// <summary>A piece that fails is noted by what its transaction names. When this node has no memory to read that, those after it run all the same.</summary>
        [Fact]
        public async Task APieceThatFails_WhileItsTransactionCannotBeRead_HoldsUpNoneAfterIt()
        {
            await StartWithAnAddressHere();
            var sent = Signed(new VfxTx { ToAddress = _elsewhere.Address, TransactionType = TransactionType.FTKN_TX, Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = NewUid(), FromAddress = _here.Address, ToAddress = _elsewhere.Address, Amount = 1M }) }, _here, 0);
            Task Within(Task piece) => Task.WhenAny(piece, Task.Delay(TimeSpan.FromSeconds(10)));
            var failed = await RawSendWaitingOverspendTests.OutOfMemoryIn("ReadDebits", () => Within(WalletContractWork.RunAsync(sent, _here.Address, () => throw new InvalidOperationException("this piece fails"))));
            Assert.True(failed > 0);
            var ran = false;
            await Within(WalletContractWork.RunAsync(_here.Address, () => { ran = true; return Task.CompletedTask; }));
            Assert.True(ran);
        }

        private async Task StartWithAnAddressHere()
        {
            await Start();
            foreach (var v in new[] { _here, _elsewhere })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 10M, Nonce = 0 });
            AccountData.GetAccounts().InsertSafe(new Account { Address = _here.Address, PublicKey = _here.Pub, PrivateKey = _here.Key.secret.ToString("x") });
        }

        private static int _uids;
        private static string NewUid() => $"{Interlocked.Increment(ref _uids):x32}:{TimeUtil.GetTime()}";

        /// <summary>
        /// Code whose feature list doubles itself ten times once a date has passed: short when it was minted, and more than a
        /// thousand entries, each read by a run of its own, now.
        /// </summary>
        private static string Grown(string uid, V minter)
        {
            var royalty = new SmartContractFeatures
            {
                FeatureName = FeatureName.Royalty,
                FeatureFeatures = Newtonsoft.Json.Linq.JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = minter.Address }),
            };
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, minter.Address, new List<SmartContractFeatures> { royalty }, name: "Grown")).Replace("\r\n", "\n");
            var at = source.IndexOf("let Features = ", StringComparison.Ordinal);
            Assert.True(at >= 0);
            var end = source.IndexOf('\n', at);
            var yesterday = DateTime.UtcNow.AddDays(-1).Ticks;
            return NEW29_ContractCodeTests.Body(source.Substring(0, at)
                + "var Features = \"1\"\nif(dateProc(\"" + yesterday + "\") == true)\n{\n"
                + string.Concat(Enumerable.Repeat("Features = Features + \":\" + Features\n", 10)) + "}\n"
                + source.Substring(end + 1));
        }

        private static string Plain(string uid, V minter) => VbtcTestContracts.BuildContractData(uid, minter.Address, null);

        /// <summary>A token contract of <paramref name="owner"/> on the chain.</summary>
        private static string Token(string uid, string body, V owner)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = owner.Address, OwnerAddress = owner.Address, IsToken = true,
                TokenDetails = new TokenDetails { ContractOwner = owner.Address, TokenName = "Token", TokenTicker = "TKN", StartingSupply = 0M, CurrentSupply = 0M, DecimalPlaces = 0 },
            });
            return uid;
        }

        private static VfxTx Signed(VfxTx tx, V by, long nonce)
        {
            tx.FromAddress = by.Address;
            tx.Nonce = nonce;
            tx.Timestamp = TimeUtil.GetTime();
            tx.Fee = 0.00000100M;
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private static VfxTx HandOver(string uid, V from, V to, long nonce = 0) => Signed(new VfxTx
        {
            ToAddress = to.Address, TransactionType = TransactionType.FTKN_TX,
            Data = JsonConvert.SerializeObject(new { Function = "TokenContractOwnerChange()", ContractUID = uid, FromAddress = from.Address, ToAddress = to.Address }),
        }, from, nonce);

        private static VfxTx Transfer(string uid, string body, V from, V to, long nonce = 0) => Signed(new VfxTx
        {
            ToAddress = to.Address, TransactionType = TransactionType.NFT_TX,
            Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = to.Address, Data = body, Locators = "NA", MD5List = "NA" } }),
        }, from, nonce);

        private async Task<TimeSpan> Apply(params VfxTx[] txs)
        {
            var block = Relayed(NextBlock(null, null, txs));
            var clock = Stopwatch.StartNew();
            var since = DateTime.UtcNow;
            Assert.True(await BlockValidatorService.ValidateBlock(block, false), string.Join(", ", StepsSince(since)));
            return clock.Elapsed;
        }

        // ── Code that takes long to read ────────────────────────────────────────────────────────────────────────

        /// <summary>The apply waited up to NFTTimeout (15 s) for each of the four, about a minute for this block.</summary>
        [Fact]
        public async Task TokensWhoseCodeHasGrown_HandedToAnAddressHere_DoNotHoldUpTheChain()
        {
            await StartWithAnAddressHere();
            var grown = Enumerable.Range(0, 4).Select(i => { var uid = NewUid(); return Token(uid, Grown(uid, Casters[i]), Casters[i]); }).ToList();
            var ordinaryUid = NewUid();
            var ordinary = Token(ordinaryUid, Plain(ordinaryUid, Casters[4]), Casters[4]);

            var took = await Apply(grown.Select((uid, i) => HandOver(uid, Casters[i], _here)).Append(HandOver(ordinary, Casters[4], _here)).ToArray());
            var next = await Apply();

            Assert.True(took < TimeSpan.FromSeconds(10), $"the block took {took.TotalSeconds:0.0} s");
            Assert.True(next < TimeSpan.FromSeconds(10), $"the next block took {next.TotalSeconds:0.0} s");
            foreach (var uid in grown.Append(ordinary))
                Assert.Equal(_here.Address, SmartContractStateTrei.GetSmartContractState(uid)!.TokenDetails!.ContractOwner); // on the chain, as every node has it

            await Drained();
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(ordinary)); // the one behind them reached the wallet
        }

        /// <summary>However long the reads take, and however many there are, one block waits for them no longer than its allowance.</summary>
        [Fact]
        public async Task ABlockWaitsForItsContracts_NoLongerThanItsAllowance_AndTheWalletStillGetsThem()
        {
            await StartWithAnAddressHere();
            var uids = Enumerable.Range(0, 5).Select(i => { var uid = NewUid(); return Token(uid, Plain(uid, Casters[i]), Casters[i]); }).ToList();
            using var hold = new ManualResetEventSlim(false);
            SmartContractMain.SmartContractData.CreateForTests = _ => hold.Wait(TimeSpan.FromSeconds(60));
            try
            {
                var took = await Apply(uids.Select((uid, i) => HandOver(uid, Casters[i], _here)).ToArray());
                Assert.True(took < TimeSpan.FromSeconds(10), $"the block took {took.TotalSeconds:0.0} s");
                Assert.All(uids, uid => Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(uid)));
            }
            finally { hold.Set(); }

            await Drained();
            Assert.All(uids, uid => Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid)));
        }

        /// <summary>An ordinary contract is in the wallet when its block is applied, as before.</summary>
        [Fact]
        public async Task AnOrdinaryContract_IsInTheWalletWhenItsBlockIsApplied()
        {
            await StartWithAnAddressHere();
            string first = NewUid(), second = NewUid();
            Token(first, Plain(first, Casters[0]), Casters[0]);
            Token(second, Plain(second, Casters[1]), Casters[1]);
            await Apply(HandOver(first, Casters[0], _here)); // compiles the reader in this process
            await Drained();

            await Apply(HandOver(second, Casters[1], _here));

            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(second));
        }

        // ── The copy a block leaves in the wallet ────────────────────────────────────────────────────────────────

        /// <summary>
        /// A contract whose code gives another id than the one the chain holds it under, sent here in a block: once the block's
        /// wallet work is done the wallet holds one copy, under the chain's id.
        /// </summary>
        [Fact]
        public async Task AContractWhoseCodeGivesAnotherId_SentHereInABlock_IsKeptUnderTheChainsId()
        {
            await StartWithAnAddressHere();
            var uid = NewUid();
            var source = NEW29_ContractCodeTests.Source(Plain(uid, Casters[0]));
            var own = $"let SmartContractUID = \"{uid}\"";
            Assert.Contains(own, source);
            var body = NEW29_ContractCodeTests.Body(source.Replace(own, $"let SmartContractUID = \"{NewUid()}\""));
            OnTheChain(uid, body, Casters[0], Casters[0]);

            await Apply(Transfer(uid, body, Casters[0], _here));
            await Drained();
            for (var i = 0; i < 100 && SmartContractMain.SmartContractData.GetSmartContract(uid) == null; i++) await Task.Delay(100);

            Assert.Equal(_here.Address, SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress);
            var copy = Assert.Single(SmartContractMain.SmartContractData.GetSCs().FindAll().ToList());
            Assert.Equal(uid, copy.SmartContractUID);
        }

        /// <summary>
        /// A contract whose code computes texts far past what its code may keep in a copy, sent here in a block: the wallet holds a
        /// copy without its texts, under the chain's id, a few hundred bytes.
        /// </summary>
        [Fact]
        public async Task AContractWhoseCodeComputesItsTexts_SentHereInABlock_IsKeptWithoutThem()
        {
            await StartWithAnAddressHere();
            var uid = NewUid();
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, Casters[0].Address, null, description: "PLACEHOLDER"));
            const string written = "let Description = \"PLACEHOLDER\"";
            Assert.Contains(written, source);
            var grown = $"var descriptionPart = \"{new string('a', 1_024)}\"\r\n" + string.Concat(Enumerable.Repeat("descriptionPart = descriptionPart + descriptionPart\r\n", 9)) + "let Description = descriptionPart\r\n";
            var body = NEW29_ContractCodeTests.Body(source.Replace(written, grown));
            OnTheChain(uid, body, Casters[0], Casters[0]);

            await Apply(Transfer(uid, body, Casters[0], _here));
            await Drained();
            for (var i = 0; i < 100 && SmartContractMain.SmartContractData.GetSmartContract(uid) == null; i++) await Task.Delay(100);

            var copy = Assert.Single(SmartContractMain.SmartContractData.GetSCs().FindAll().ToList());
            Assert.Equal(uid, copy.SmartContractUID);
            Assert.True(copy.TextsOnChain);
            Assert.True(string.IsNullOrEmpty(copy.Description));
            Assert.True(SmartContractMain.SmartContractData.StoredLength(copy) < 2_048);
        }

        // ── Order ───────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>A contract received and sent on while it was still being read: the wallet does not keep a copy of it.</summary>
        [Fact]
        public async Task AContractSentOnBeforeItWasRead_IsNotKept()
        {
            await StartWithAnAddressHere();
            var uid = NewUid();
            var body = Plain(uid, Casters[0]);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = Casters[0].Address, OwnerAddress = Casters[0].Address });
            using var hold = new ManualResetEventSlim(false);
            var reads = 0;
            SmartContractMain.SmartContractData.CreateForTests = _ => { Interlocked.Increment(ref reads); hold.Wait(TimeSpan.FromSeconds(60)); };
            try
            {
                await Apply(Transfer(uid, body, Casters[0], _here));
                await Apply(Transfer(uid, body, _here, _elsewhere));
                Assert.Equal(_elsewhere.Address, SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress);
            }
            finally { hold.Set(); }

            await Drained();
            Assert.Equal(1, reads);
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(uid));
        }

        // ── Bounds ──────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Past the most that may wait, a contract is left out and taken from the state once the rest is done.</summary>
        [Fact]
        public async Task PastTheMostThatMayWait_AnAddressIsBroughtInLineWithTheStateAfterwards()
        {
            await StartWithAnAddressHere();
            var uid = NewUid();
            using var hold = new SemaphoreSlim(0);
            var ran = 0;
            using (WalletContractWork.BeginBlock())
            {
                await WalletContractWork.RunAsync(_here.Address, () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                for (var i = 0; i < WalletContractWork.MostWaiting; i++)
                    await WalletContractWork.RunAsync(_here.Address, () => { Interlocked.Increment(ref ran); return Task.CompletedTask; });
                await WalletContractWork.RunAsync(_here.Address, () => { Interlocked.Add(ref ran, 1_000_000); return Task.CompletedTask; });
            }
            // What the piece left out was for: a contract the state says is this address's.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = Plain(uid, Casters[0]), MinterAddress = Casters[0].Address, OwnerAddress = _here.Address });
            hold.Release();

            for (var i = 0; i < 300 && SmartContractMain.SmartContractData.GetSmartContract(uid) == null; i++) await Task.Delay(100);
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid));
            Assert.Equal(WalletContractWork.MostWaiting, ran); // the others all ran, the one left out did not
        }

        private static string Evolving(string uid, V minter, int state)
        {
            var body = VbtcTestContracts.BuildContractData(uid, minter.Address, new List<SmartContractFeatures>
            {
                new()
                {
                    FeatureName = FeatureName.Evolving,
                    FeatureFeatures = Newtonsoft.Json.Linq.JArray.FromObject(new[]
                    {
                        new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" },
                        new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" },
                    }),
                },
            });
            return state == 0 ? body : NEW29_ContractCodeTests.Body(NEW29_ContractCodeTests.Source(body).Replace("{*0}", "{*" + state + "}"));
        }

        private static void InTheWallet(string uid, string body) =>
            SmartContractMain.SmartContractData.SaveSmartContract(SmartContractMain.GenerateSmartContractInMemory(body), null);

        private static void OnTheChain(string uid, string body, V minter, V owner, string files = "NA") =>
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = minter.Address, OwnerAddress = owner.Address, Nonce = 0, Locators = "NA", MD5List = files });

        private static VfxTx On(string function, TransactionType type, string uid, string? body, V from, V to, long nonce = 0, string locators = "NA") => Signed(new VfxTx
        {
            ToAddress = to.Address, TransactionType = type,
            Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, ToAddress = to.Address, FromAddress = from.Address, NewEvoState = 2, Locators = locators, MD5List = "NA" } }),
        }, from, nonce);

        /// <summary>
        /// Blocks whose wallet work found no place: a contract burned here is gone from the wallet, one that evolved has the
        /// state the chain has it in, one sent on is gone and one received is there, once the work before them is done.
        /// </summary>
        [Fact]
        public async Task WorkThatFoundNoPlace_StillEndsAsTheChainHasIt()
        {
            await StartWithAnAddressHere();
            string burned = NewUid(), evolved = NewUid(), sent = NewUid(), received = NewUid();
            var (one, two) = (Evolving(evolved, Casters[0], 0), Evolving(evolved, Casters[0], 2));
            Assert.NotEqual(one, two);
            foreach (var (uid, body, minter, owner) in new[] { (burned, Plain(burned, _here), _here, _here), (evolved, one, Casters[0], _here), (sent, Plain(sent, _here), _here, _here), (received, Plain(received, Casters[1]), Casters[1], Casters[1]) })
            {
                OnTheChain(uid, body, minter, owner, uid == received ? "one.png::11<>two.png::22" : "NA");
                if (owner == _here) InTheWallet(uid, body);
            }
            string StateHeld() => JsonConvert.SerializeObject(SmartContractMain.SmartContractData.GetSmartContract(evolved)!.Features);
            var before = StateHeld();

            var hold = new SemaphoreSlim(0); // not disposed while the piece below may wait on it (see the reserve test)
            try
            {
                using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                WalletContractWork.MostWaiting = 0; // that one runs, and nothing may wait behind it
                await Apply(
                    On("Burn()", TransactionType.NFT_BURN, burned, null, _here, _here),
                    On("Transfer()", TransactionType.NFT_TX, sent, Plain(sent, _here), _here, _elsewhere, 1),
                    On("Evolve()", TransactionType.NFT_TX, evolved, two, Casters[0], _here),
                    On("Transfer()", TransactionType.NFT_TX, received, Plain(received, Casters[1]), Casters[1], _here, locators: "a-beacon"));
                Assert.Null(SmartContractStateTrei.GetSmartContractState(burned));
                Assert.Equal(two, SmartContractStateTrei.GetSmartContractState(evolved)!.ContractData);
                Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(burned)); // its work found no place
            }
            finally
            {
                WalletContractWork.MostWaiting = _priorMost;
                hold.Release();
            }
            for (var i = 0; i < 300 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);

            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(burned));
            Assert.Null(SmartContractMain.SmartContractData.GetSmartContract(sent));
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(received));
            Assert.NotEqual(before, StateHeld());
            Assert.Equal(JsonConvert.SerializeObject(AccountData.ReadForRestore(evolved, two).Features), StateHeld());
            // The files of the one received are asked for, from where the chain says they are.
            var files = Assert.Single(AssetQueue.GetAssetQueue()!.Query().Where(x => x.SmartContractUID == received).ToList());
            Assert.Equal(("a-beacon", JsonConvert.SerializeObject(new[] { "one.png", "two.png" })), (files.Locator, files.MediaListJson));
        }

        /// <summary>
        /// Vaults a reserve account sends here, whole or in part, in a block whose wallet work found no place: the wallet has the
        /// vault's own record as well as the contract, though neither is this address's until the transfer is final. So also
        /// where the wallet had the contract already.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task VaultsAReserveAccountSendsHere_HaveTheirVaultRecord_WhenTheirWorkFoundNoPlace(bool contractHeld)
        {
            await StartWithAnAddressHere();
            (V reserve, string address) = (NewKey(), "");
            while (!(address = VerifiedXCore.Models.ReserveAccount.GetHumanAddress(reserve.Pub)).StartsWith("xRBX", StringComparison.Ordinal)) reserve = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 100M, Nonce = 0, RecoveryAccount = _elsewhere.Address });
            string part = NewUid(), whole = NewUid();
            foreach (var uid in new[] { part, whole })
            {
                var body = VbtcTestContracts.VaultContractData(uid, Casters[0].Address, "bcrt1p" + uid[..32]);
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = Casters[0].Address, OwnerAddress = address, Nonce = 0, Locators = "NA", MD5List = "NA" });
                if (contractHeld) InTheWallet(uid, body);
            }
            VfxTx Send(TransactionType type, object data, long nonce)
            {
                var tx = new VfxTx
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = address, ToAddress = _here.Address, Nonce = nonce, TransactionType = type,
                    Data = JsonConvert.SerializeObject(data), UnlockTime = TimeUtil.GetTime() + 25 * 3600,
                };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, reserve.Key, reserve.Pub);
                return tx;
            }

            // Not disposed while the piece below may still wait on it: a wait on a disposed semaphore never ends, and the
            // wallet's work (and every later test's drain) would wait behind it for ever.
            var hold = new SemaphoreSlim(0);
            try
            {
                using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                WalletContractWork.MostWaiting = 0; // that one runs, and nothing may wait behind it
                await Apply(
                    Send(TransactionType.VBTC_V2_TRANSFER, new { Function = "TransferVBTCV2()", ContractUID = part, FromAddress = address, ToAddress = _here.Address, Amount = 0.4M }, 0),
                    Send(TransactionType.TKNZ_TX, new[] { new { Function = "Transfer()", ContractUID = whole, ToAddress = _here.Address, Data = SmartContractStateTrei.GetSmartContractState(whole)!.ContractData, Locators = "NA", MD5List = "NA" } }, 1));
                Assert.All(new[] { part, whole }, uid => Assert.Equal(address, SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress)); // not final yet
                Assert.All(new[] { part, whole }, uid => Assert.Null(VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(uid)));
            }
            finally
            {
                WalletContractWork.MostWaiting = _priorMost;
                hold.Release();
            }
            for (var i = 0; i < 300 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);

            foreach (var uid in new[] { part, whole })
            {
                Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid));
                Assert.Equal("bcrt1p" + uid[..32], VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(uid)?.DepositAddress);
            }
        }

        /// <summary>
        /// A test that stops while a piece of the wallet's work is still held (an assertion failing before its release) does
        /// not hold up the ones after it: the held piece ends, and the queue drains within the limit.
        /// </summary>
        [Fact]
        public async Task APieceHeldWhenATestStops_StillEnds_AndTheQueueDrains()
        {
            await StartWithAnAddressHere();
            var hold = new SemaphoreSlim(0);
            var stopped = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                try
                {
                    using (WalletContractWork.BeginBlock()) await WalletContractWork.RunAsync("x", () => hold.WaitAsync(TimeSpan.FromSeconds(60)));
                    WalletContractWork.MostWaiting = 0;
                    throw new InvalidOperationException("an assertion failed here");
                }
                finally
                {
                    WalletContractWork.MostWaiting = _priorMost;
                    hold.Release();
                }
            });
            Assert.NotNull(stopped);
            var drained = Drained();
            Assert.Same(drained, await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(30))));
        }

        /// <summary>The stores are closed and opened again while a contract is being taken into the wallet: it is there afterwards, also where the work failed on it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AContractTheStoresWereClosedOver_IsStillTakenIntoTheWallet(bool fails)
        {
            await StartWithAnAddressHere();
            var uid = NewUid();
            var body = Plain(uid, Casters[0]);
            OnTheChain(uid, body, Casters[0], _here);
            var tx = On("Transfer()", TransactionType.NFT_TX, uid, body, Casters[0], _here);
            Task? closing = null;
            await WalletContractWork.RunAsync(tx, _here.Address, async () =>
            {
                closing = Task.Run(() => { using (DbBackgroundWork.BeginClose()) { } });
                for (var i = 0; i < 250 && !DbBackgroundWork.CloseRequested; i++) await Task.Delay(20);
                if (fails) throw new ObjectDisposedException("a store");
                SmartContractMain.SmartContractData.CreateSmartContract(body); // refused while the stores are being closed
            });
            await closing!;
            for (var i = 0; i < 300 && WalletContractWork.RunningForTests; i++) await Task.Delay(50);
            Assert.NotNull(SmartContractMain.SmartContractData.GetSmartContract(uid));
        }

        /// <summary>A fault in one contract's work is logged and the next one's runs.</summary>
        [Fact]
        public async Task AFaultInOne_LeavesTheOthersRunning()
        {
            var ran = false;
            await WalletContractWork.RunAsync("x", () => throw new InvalidOperationException("test"));
            await WalletContractWork.RunAsync("x", () => { ran = true; return Task.CompletedTask; });
            Assert.True(ran);
        }
    }
}
