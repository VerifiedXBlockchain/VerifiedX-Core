using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A watched vault is what the apply of its creation read, on every node and in every block after it. Code that catches a limit can
    /// answer otherwise to a read with other limits (one judged between Globals.StoredReadBudgetHeight and
    /// Globals.ContractTextReadCountHeight, or any read with run limits of a vault made before Globals.ContractRunLimitsHeight): whichever
    /// read a node happens to make first, it is not what the vault is taken for.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private sealed class ReadHeights : IDisposable
        {
            private readonly long[] _prior = { Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight, Globals.ContractRunLimitsHeight, Globals.ContractReadLimitsHeight, Globals.ContractBlockReadBudgetHeight,
                Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.CeremonyLivenessHeight, Globals.CheckBlockHealthHeight };

            /// <summary>As on testnet: every rule on reads but the last is in force, and the last one is to come.</summary>
            public ReadHeights()
            {
                Globals.StoredReadBudgetHeight = Globals.ContractRunLimitsHeight = Globals.ContractReadLimitsHeight = Globals.ContractBlockReadBudgetHeight = Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = 1;
                Globals.ContractTextReadCountHeight = long.MaxValue;
            }

            /// <summary>As on mainnet, which gives them all one height.</summary>
            public static void All(long height) =>
                Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight = Globals.ContractRunLimitsHeight = Globals.ContractReadLimitsHeight = Globals.ContractBlockReadBudgetHeight
                    = Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = height;

            public void Dispose()
            {
                (Globals.StoredReadBudgetHeight, Globals.ContractTextReadCountHeight, Globals.ContractRunLimitsHeight, Globals.ContractReadLimitsHeight, Globals.ContractBlockReadBudgetHeight) = (_prior[0], _prior[1], _prior[2], _prior[3], _prior[4]);
                (Globals.StoredReadOncePerBlockHeight, Globals.StoredBodyReadCountHeight, Globals.CeremonyLivenessHeight, Globals.CheckBlockHealthHeight) = (_prior[5], _prior[6], _prior[7], _prior[8]);
                Restart();
            }
        }

        /// <summary>Forgets all a node keeps of contract code, as a start does.</summary>
        private static void Restart()
        {
            ForgetVaults();
            LedgerIntegrityRules.ForgetStoredFeatureReads();
        }

        /// <summary>Texts of two million characters made in one run: within a run's limits with what else a read of its own makes, not with what the runs before it made.</summary>
        private const int PastWhatAJudgedReadHas = 15;

        /// <summary>As many as one run may not make under the run limits, and may without them.</summary>
        private const int PastARunsLimits = 17;

        /// <summary>
        /// A vault's code that makes <paramref name="texts"/> long texts where a built-in catches a limit's stop, and answers by whether it was
        /// stopped. Not stopped it is an S3C vault; stopped, a public one, or with <paramref name="hidden"/> (which makes the texts in the read's
        /// first run) no vault at all. With <paramref name="names"/> it is what <paramref name="body"/> says, but not stopped it names what these
        /// lines of code put in "names" as its holders. <paramref name="dkgProof"/>: its proof.
        /// </summary>
        private static string AnswersByALimit(string body, string minter, int texts, bool hidden = false, string? names = null, string dkgProof = "proof")
        {
            string Repeated(string line, int times) => string.Concat(Enumerable.Repeat(line + "\n", times));
            var source = NEW29_ContractCodeTests.Source(body);
            void Instead(string function, string next, string code)
            {
                int from = source.IndexOf($"function {function}("), to = source.IndexOf($"function {next}(");
                Assert.True(from >= 0 && to > from, function);
                source = source[..from] + code + "\n" + source[to..];
            }
            var proof = JsonConvert.SerializeObject(dkgProof + "|->1");
            // Nothing after the stopped run may make a text: the read would be stopped there, and refused.
            Instead("NftMain", "GetNFTId", $"function NftMain(data : string) : string\n{{\nreturn \"vBTC|->test fixture|->{minter}\"\n}}");
            Instead("GetDKGProof", "GetImageBase", $"function GetDKGProof() : string\n{{\nreturn {proof}\n}}");
            Instead("GetAssetInfo", "GetFrostGroupPublicKey", "");
            const string work = "getTokenDetails(Heavy(), \"T\", 2, 1, false, false, \"0\", \"0\")\n";
            if (hidden)
            {
                source = source.Replace("function GetNFTId() : string", "function NamedId() : string");
                source = source.Replace("function GetNFTFeatures() : string", "function NamedFeatures() : string");
                source += $"\nfunction GetNFTId() : string\n{{\n{work}return NamedId()\n}}\nfunction GetNFTFeatures() : string\n{{\nif finished == 1 {{ return NamedFeatures() }}\nreturn \"\"\n}}";
            }
            else if (names != null)
            {
                source = source.Replace("function GetValidatorSnapshot() : string", "function NamedHolders() : string");
                source += $"\nfunction OtherHolders() : string\n{{\nvar names = \"\"\n{names}\nreturn names\n}}\nfunction GetValidatorSnapshot() : string\n{{\nif finished == 1 {{ return OtherHolders() }}\nreturn NamedHolders()\n}}";
            }
            else Instead("GetIsStC", "GetLinkedContractUID", "function GetIsStC() : string\n{\nif finished == 1 { return \"true\" }\nreturn \"false\"\n}");
            return NEW29_ContractCodeTests.Body($@"var finished = 0
var Long = ""x""
{Repeated("Long = Long + Long", 21)}var made = """"
let Zero = 0
let Properties = ""a:b""
function Heavy() : string
{{
{Repeated("made = Long + \"\"", texts)}finished = 1
return ""T""
}}
{source}
function getProperties(p : string) : any
{{
{(hidden ? "" : work)}return getVotingRules(1 / Zero, ""a"", 1, true)
}}
");
        }

        private VfxTx CreationOf(int texts, out string uid, out string body, bool hidden = false, bool repeatNames = false)
        {
            uid = FrostDkgAttestation.NewContractUid();
            var names = Signers.Select(s => s.Address).ToList();
            if (repeatNames)
                names.AddRange(Enumerable.Repeat(names[0], FrostDkgAttestation.MaxParticipants + 1 - names.Count));
            body = AnswersByALimit(VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress(), snapshot: names), Minter.Address, texts, hidden);
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Build();
            return tx;
        }

        private VfxTx LockOf(string uid) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
            new { Function = "VBTCBridgeLock()", ContractUID = uid, LockId = Guid.NewGuid().ToString("N"), Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x" + new string('a', 40) });

        private VfxTx TransferOf(string uid) => SignedBy(Minter, Signers[0].Address, TransactionType.VBTC_V2_TRANSFER,
            new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = Minter.Address, ToAddress = Signers[0].Address, Amount = 0.001M });

        /// <summary>What <paramref name="uid"/> is to the apply of the next block, to a transaction judged for it and to the node itself.</summary>
        private static (bool? Applied, bool? Judged, bool? Itself) IsS3C(string uid)
        {
            bool? View() => VBTCChainView.GetVault(uid)?.Feature.IsS3C;
            bool? applied, judged;
            using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
            using (ContractReadScope.Suspend()) applied = View();
            using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
            using (Tip + 1 >= Globals.StoredReadBudgetHeight ? ContractReadScope.Begin(Tip + 1) : ContractReadScope.Suspend()) judged = View();
            return (applied, judged, View());
        }

        /// <summary>The blocks to the one before the next epoch's first, a check block: <paramref name="running"/> validators announce themselves.</summary>
        private static async Task<long> ToTheBlockBeforeACheck(IEnumerable<V> running)
        {
            var check = H1 + ((Tip - H1) / BtcAttestRules.EpochBlocks + 1) * BtcAttestRules.EpochBlocks;
            var h = check - 20;
            foreach (var v in running)
            {
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = h, Hash = $"h{h}-{Guid.NewGuid():N}", Transactions = new List<VfxTx> { Lifecycle(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h) } });
                h++;
            }
            await Apply(check - 1);
            return check;
        }

        /// <summary>
        /// The vault, watched, with one of its four holders gone: of an S3C vault's key it still counts while its bond holds, of a public one's
        /// it does not, and the key is due for replacement. So a check block writes what the node takes the vault for.
        /// </summary>
        private async Task<(string Uid, List<V> StillHere)> VaultWithAHolderGone(int texts, bool hidden = false)
        {
            await Start();
            var create = CreationOf(texts, out var uid, out _, hidden);
            await Apply(Tip + 1, create);
            Assert.NotNull(BtcAttestStore.ScriptRowForVault(uid));
            await Deposit(ScriptOf(BtcAttestStore.ScriptRowForVault(uid)!.DepositAddress), 300_000);
            await BondsAndHoldsStart();
            await Apply(Tip + 1, Lifecycle(Signers[3], TransactionType.VBTC_V2_VALIDATOR_EXIT, Tip + 1));
            Globals.CeremonyLivenessHeight = Globals.CheckBlockHealthHeight = Tip + 1;
            return (uid, Signers.Take(3).ToList());
        }

        private static (int Healthy, long DueSince) Stored(string uid) => BtcAttestStore.ScriptRowForVault(uid) is { } row ? (row.HealthyHolders, row.RekeyDueSinceVfxHeight) : default;

        private async Task ReadFirstBy(string first, string uid)
        {
            Restart();
            switch (first)
            {
                case "a lock's judgement": await Verify(LockOf(uid), Tip + 1); break;
                case "a transfer's judgement": await Verify(TransferOf(uid), Tip + 1); break;
                case "admission": await TransactionValidatorService.VerifyTX(LockOf(uid)); break;
                case "the node itself": VBTCChainView.GetVault(uid); VBTCService.ResolveContractIsS3C(uid); break;
                default: Assert.Equal("the apply", first); break;
            }
        }

        [Theory]
        [InlineData("the apply")]
        [InlineData("a lock's judgement")]
        [InlineData("a transfer's judgement")]
        [InlineData("admission")]
        [InlineData("the node itself")]
        public async Task AVaultJudgedOtherwiseThanItWasApplied_HasTheSameRowsOnEveryNode(string first)
        {
            using var gates = new KeyShareHoldGates();
            using var heights = new ReadHeights();
            var (uid, stillHere) = await VaultWithAHolderGone(PastWhatAJudgedReadHas);

            var check = await ToTheBlockBeforeACheck(stillHere);
            await ReadFirstBy(first, uid);
            await Apply(check);
            Assert.Equal((4, 0), Stored(uid));
            Assert.Equal((true, true, true), IsS3C(uid));

            Globals.ContractTextReadCountHeight = await ToTheBlockBeforeACheck(stillHere);                           // from the height on, with what the node kept
            await Apply(Tip + 1);
            Assert.Equal((4, 0), Stored(uid));
            Assert.Equal((true, true, true), IsS3C(uid));

            await ToTheBlockBeforeACheck(stillHere);
            await ReadFirstBy(first, uid);
            await Apply(Tip + 1);
            Assert.Equal((4, 0), Stored(uid));
            Assert.Equal((true, true, true), IsS3C(uid));
        }

        /// <summary>The apply of a creation below the run limits' height ran the code without them; no read since does, but this one's.</summary>
        [Theory]
        [InlineData("the apply")]
        [InlineData("the node itself")]
        [InlineData("admission")]
        public async Task AVaultMadeBeforeTheRunLimits_IsWhatItsCreationsApplyRead_BelowThemAndFromThem(string first)
        {
            using var gates = new KeyShareHoldGates();
            using var heights = new ReadHeights();
            ReadHeights.All(long.MaxValue);
            var (uid, stillHere) = await VaultWithAHolderGone(PastARunsLimits);

            var check = await ToTheBlockBeforeACheck(stillHere);
            await ReadFirstBy(first, uid);
            await Apply(check);
            Assert.Equal((4, 0), Stored(uid));
            Assert.Equal((true, true, true), IsS3C(uid));

            foreach (var restarted in new[] { false, true })
            {
                ReadHeights.All(await ToTheBlockBeforeACheck(stillHere));
                if (restarted) await ReadFirstBy(first, uid);
                await Refused(LockOf(uid), "bridge is not available for S3C contracts");
                await Apply(Tip + 1);
                Assert.Equal((4, 0), Stored(uid));
                Assert.Equal((true, true, true), IsS3C(uid));
            }
        }

        /// <summary>
        /// Below the height a judgement that finds no vault lets the code of a watched one be replaced, by code that is no vault's: that reads
        /// the clock, and so says one thing or another by when it is read, that has a second feature, that fails each time, or a text that is no
        /// code at all. It is none to any node, whenever it read it first, and nothing is bridged from it.
        /// </summary>
        [Theory]
        [InlineData("reads the clock")]
        [InlineData("has a second feature")]
        [InlineData("fails")]
        [InlineData("is no code")]
        public async Task AWatchedVaultsCode_ReplacedByOneThatIsNoVaults_IsNoVaultsOnAnyNode(string which)
        {
            using var gates = new KeyShareHoldGates();
            using var heights = new ReadHeights();
            var (uid, stillHere) = await VaultWithAHolderGone(PastWhatAJudgedReadHas, hidden: true);
            var now = TimeUtil.GetTime();
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.VaultContractData(uid, Minter.Address, BtcAttestStore.ScriptRowForVault(uid)!.DepositAddress, isS3C: true, snapshot: Signers.Select(s => s.Address)));
            var body = which == "fails" ? NEW29_ContractCodeTests.Body("var x = 1\n") : which == "is no code" ? "this is no contract body!"
                : which == "has a second feature" ? AnswersByALimit(NEW29_ContractCodeTests.Body(source.Replace("function GetNFTFeatures() : string", "function OneFeature() : string")
                    + "\nlet MultiAssetCount = 0\nfunction GetNFTFeatures() : string\n{\nreturn \"14:2\"\n}\n"), Minter.Address, PastWhatAJudgedReadHas, hidden: true)
                : NEW29_ContractCodeTests.Body(source.Replace("function GetIsStC() : string", "function NamedStC() : string")
                + $"\nfunction GetIsStC() : string\n{{\nif(dateProc(\"{DateTimeOffset.FromUnixTimeSeconds(now - 60).UtcDateTime.Ticks}\") == true) {{ return \"true\" }}\nreturn \"false\"\n}}\n");
            var update = SignedBy(Minter, Minter.Address, TransactionType.NFT_TX, new[] { new { Function = "Update()", ContractUID = uid, Data = body, MD5List = "NA" } });
            var (ok, why) = await Verify(update, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, update);
            Assert.Equal(body, SmartContractStateTrei.GetSmartContractState(uid)!.ContractData);

            var seen = new List<(int Healthy, bool Due, string Lock)>();
            foreach (var fromTheHeight in new[] { false, true })
                foreach (var firstReadAt in new long?[] { now - 120, null })                                             // by a block from before the date, or not before the check
                {
                    await ToTheBlockBeforeACheck(stillHere);
                    if (fromTheHeight) Globals.ContractTextReadCountHeight = Tip + 1;
                    Restart();
                    if (firstReadAt is long before)
                        using (ContractClock.ForBlock(before, Tip + 1))
                        using (ContractReadScope.Suspend())
                            VBTCChainView.GetVault(uid);
                    await Apply(Tip + 1);
                    var (healthy, dueSince) = Stored(uid);
                    seen.Add((healthy, dueSince > 0, fromTheHeight ? (await Verify(LockOf(uid), Tip + 1)).Why : ""));
                }
            Assert.Equal(new[] { (3, true), (3, true), (3, true), (3, true) }, seen.Select(s => (s.Healthy, s.Due)));
            Assert.All(seen.Skip(2), s => Assert.Contains("bridge is not available for S3C contracts", s.Lock));
        }

        /// <summary>A block that needs one such vault does not wait for another's code, and the reads no block makes are one at a time.</summary>
        [Fact]
        public async Task ABlock_DoesNotWaitForAnotherVaultsReadWithoutLimits()
        {
            using var heights = new ReadHeights();
            ReadHeights.All(long.MaxValue);
            await Start();
            var bodies = new List<string>();
            var uids = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                await Apply(Tip + 1, CreationOf(1, out var uid, out var body));
                (uids, bodies) = (uids.Append(uid).ToList(), bodies.Append(body).ToList());
            }
            ReadHeights.All(Tip + 1);
            Restart();
            using var held = new System.Threading.ManualResetEventSlim();
            using var started = new System.Threading.ManualResetEventSlim();
            var secondRead = 0;
            try
            {
                SmartContractMain.DecompileForTests = read =>
                {
                    if (read == bodies[0]) { started.Set(); held.Wait(20_000); }
                    if (read == bodies[1]) System.Threading.Interlocked.Increment(ref secondRead);
                };
                Task<bool> Own(string uid) => Task.Factory.StartNew(() => VBTCChainView.GetVault(uid) != null, TaskCreationOptions.LongRunning);
                var own = Own(uids[0]);
                Assert.True(started.Wait(20_000));
                var next = Own(uids[1]);
                var block = Task.Factory.StartNew(() =>
                {
                    using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                    using (ContractReadScope.Suspend()) return VBTCChainView.GetVault(uids[2]) != null;
                }, TaskCreationOptions.LongRunning);
                Assert.Same(block, await Task.WhenAny(block, Task.Delay(15_000)));
                Assert.True(await block);
                Assert.False(own.IsCompleted);
                Assert.Equal(0, secondRead);
                held.Set();
                Assert.True(await own && await next);
            }
            finally { held.Set(); SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>Nor do transactions offered to a node run more than one such read at once, on a network below the heights.</summary>
        [Fact]
        public async Task TransactionsOfferedAtOnce_RunOneReadWithoutLimitsAtATime()
        {
            using var heights = new ReadHeights();
            ReadHeights.All(long.MaxValue);
            await Start();
            var uids = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                await Apply(Tip + 1, CreationOf(1, out var uid, out _));
                uids.Add(uid);
            }
            Restart();
            int free = 0, most = 0, reads = 0;
            var one = new object();
            try
            {
                SmartContractMain.DecompileForTests = _ =>
                {
                    if (!(ContractClock.BlockHeight is long at && at < Globals.ContractRunLimitsHeight)) return;
                    lock (one) { reads++; most = Math.Max(most, ++free); }
                    System.Threading.Thread.Sleep(200);
                    lock (one) free--;
                };
                var locks = uids.Select(LockOf).ToList();
                await Task.WhenAll(locks.Select(tx => Task.Factory.StartNew(() => TransactionValidatorService.VerifyTX(tx).GetAwaiter().GetResult(), TaskCreationOptions.LongRunning)));
                Assert.Equal((uids.Count, 1), (reads, most));
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>Such code runs without limits: once, however many requests ask for the vault after a start.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AVaultMadeBeforeTheRunLimits_IsReadOnce_HoweverManyAskAtOnce(bool repeatNames)
        {
            using var heights = new ReadHeights();
            ReadHeights.All(long.MaxValue);
            await Start();
            await Apply(Tip + 1, CreationOf(PastARunsLimits, out var uid, out var body, repeatNames: repeatNames));
            ReadHeights.All(Tip + 1);
            Restart();
            int reads = 0, atOnce = 0, most = 0;
            try
            {
                SmartContractMain.DecompileForTests = read =>
                {
                    if (read != body) return;
                    System.Threading.Interlocked.Increment(ref reads);
                    most = Math.Max(most, System.Threading.Interlocked.Increment(ref atOnce));
                    System.Threading.Thread.Sleep(300);
                    System.Threading.Interlocked.Decrement(ref atOnce);
                };
                Assert.False(VBTCChainView.AnswerKept(uid));
                var asked = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() => VBTCChainView.GetVault(uid)?.Feature.IsS3C, TaskCreationOptions.LongRunning)));
                Assert.All(asked, s3c => Assert.True(s3c));
                Assert.True(VBTCChainView.AnswerKept(uid)); // a page that has no time left for code shows it
                Assert.Equal((1, 1), (reads, most));
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>A vault made before the read budget is never frozen for its code. Its S3C class is judged at the height as its creation was applied.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FromTheHeight_ALockOfAVaultMadeBeforeTheReadBudget_IsJudgedAlike_WhateverTheNodeKept(bool restarted)
        {
            using var heights = new ReadHeights();
            await Start();
            Globals.StoredReadBudgetHeight = Tip + 2;
            await Apply(Tip + 1, CreationOf(PastWhatAJudgedReadHas, out var uid, out _));
            var (_, below) = await Verify(LockOf(uid), Tip + 1);                                                      // judged with a read budget, this node keeps what that read found
            Assert.DoesNotContain("S3C", below);

            Globals.ContractTextReadCountHeight = Tip + 1;
            if (restarted) Restart();
            Assert.False(BtcLegacyFreeze.IsFrozenForItsCode(uid, Tip + 1));
            await Refused(LockOf(uid), "bridge is not available for S3C contracts");
        }

        /// <summary>
        /// A block's judgement below the height can find no vault where the apply finds one. When the creation is applied again (its block was
        /// taken back), it is watched again: the apply does not take that answer.
        /// </summary>
        [Fact]
        public async Task ACreationAppliedAgain_IsWatched_ThoughAJudgedReadFoundNoVault()
        {
            using var heights = new ReadHeights();
            await Start();
            var create = CreationOf(PastWhatAJudgedReadHas, out var uid, out _, hidden: true);
            await Apply(Tip + 1, create);
            var made = BtcAttestStore.ScriptRowForVault(uid);
            Assert.NotNull(made);
            await Refused(TransferOf(uid), "is not a vBTC V2 contract");

            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).DeleteMany(k => k.SmartContractUID == uid);
            SmartContractStateTrei.DeleteSmartContract(SmartContractStateTrei.GetSmartContractState(uid)!);
            Assert.Null(BtcAttestStore.ScriptRowForVault(uid));
            await Apply(Tip + 1, create);
            Assert.Equal((made!.ScriptHex, made.MinSigners), (BtcAttestStore.ScriptRowForVault(uid)?.ScriptHex, BtcAttestStore.ScriptRowForVault(uid)?.MinSigners));
            await Refused(TransferOf(uid), "is not a vBTC V2 contract");                                              // and the judgement not the apply's
        }

        /// <summary>
        /// A read a node makes for itself, or for a transaction offered to it, can fail for its own reasons (its memory, a race), three times
        /// in a row too: no block takes that for the vault's.
        /// </summary>
        [Theory]
        [InlineData("the node itself", false, "memory")]
        [InlineData("the node itself", false, "a race")]
        [InlineData("the node itself", true, "a race")]
        [InlineData("a transaction offered", false, "a race")]
        [InlineData("a transaction offered", true, "a race")]
        [InlineData("a transaction offered below the read budget", false, "a race")]
        [InlineData("a transaction offered below the read budget", true, "a race")]
        public async Task ReadsNoBlockMadeThatFail_DoNotDecideWhatABlockStores(string by, bool theText, string fault)
        {
            using var gates = new KeyShareHoldGates();
            using var heights = new ReadHeights();
            var (uid, stillHere) = await VaultWithAHolderGone(PastWhatAJudgedReadHas);
            await ToTheBlockBeforeACheck(stillHere);
            Globals.ContractTextReadCountHeight = Tip + 1;
            if (by.EndsWith("below the read budget"))
                Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight = Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Tip + 100;
            Restart();
            if (by.EndsWith("below the read budget"))
                using (ContractReadScope.Suspend()) Assert.True(VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid))); // (which a node keeps)
            ForgetTexts();
            var (code, faults) = (SmartContractStateTrei.GetSmartContractState(uid)!.ContractData, 0);
            void Fail(string read)
            {
                if (read != code) return;
                faults++;
                throw fault == "memory" ? new OutOfMemoryException() : new InvalidOperationException("collection was modified");
            }
            try
            {
                if (theText) LedgerIntegrityRules.ParseFactsForTests = Fail; else SmartContractMain.DecompileForTests = Fail;
                for (var i = 0; i < 4; i++)
                    if (by == "the node itself") Assert.Null(VBTCChainView.GetVault(uid));
                    else Assert.False((await TransactionValidatorService.VerifyTX(LockOf(uid))).Item1);
                Assert.Equal(fault == "memory" ? 12 : 3, faults);                                                       // held for the next of its kind
            }
            finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; }
            await Apply(Tip + 1);
            Assert.Equal((4, 0), Stored(uid));
        }

        /// <summary>
        /// Nor does the block's own rule that no S3C vault moves beside a change of its owner, which is asked once the transaction's judgement
        /// is over. (The block's read of the text lacks memory here, so nothing of the judgement is kept for it.)
        /// </summary>
        [Fact]
        public async Task AFailureOfAnOfferedTransaction_DoesNotDecideTheBlocksRuleOnMoves()
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var heights = new ReadHeights();
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Globals.ContractTextReadCountHeight = Tip + 1;
                Restart();
                ForgetTexts();
                var code = SmartContractStateTrei.GetSmartContractState(vault)!.ContractData;
                var move = MoveBy(Minter, vault);
                var transfer = new VfxTx { TransactionType = TransactionType.NFT_TX, FromAddress = Minter.Address, ToAddress = Signers[1].Address, Hash = Guid.NewGuid().ToString("N"),
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = vault } }) };
                SmartContractMain.DecompileForTests = read => { if (read == code) throw new InvalidOperationException("collection was modified"); };
                Assert.False((await TransactionValidatorService.VerifyTX(move)).Item1);
                SmartContractMain.DecompileForTests = null;
                ForgetTexts();
                LedgerIntegrityRules.ParseFactsForTests = read => { if (read == code) throw new OutOfMemoryException(); };
                using (ContractReadScope.Suspend())                                                                    // as BlockValidatorService.ValidateBlock
                {
                    var (ok, why) = await Verify(move, Tip + 1);
                    Assert.True(ok, why);
                    var state = new BtcAttestBlockRules.State();
                    Assert.True(BtcAttestBlockRules.TryRegister(move, state).Ok);
                    Assert.Equal((false, BtcAttestBlockRules.MoveAndOwnerChangeReason), BtcAttestBlockRules.TryRegister(transfer, state));
                }
            }
            finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>A producer that cannot read the code of a vault to be moved, once it has judged the move, leaves the move for a later block and makes this one.</summary>
        [Fact]
        public async Task AMoveWhoseVaultCannotBeReadNow_WaitsForALaterBlock()
        {
            var prior = Globals.S3CVaultMoveHeight;
            using var heights = new ReadHeights();
            try
            {
                var vault = await S3CVaultAndANewPool();
                Globals.S3CVaultMoveHeight = Globals.ContractTextReadCountHeight = Tip + 1;
                Restart();
                ForgetTexts();
                var code = SmartContractStateTrei.GetSmartContractState(vault)!.ContractData;
                var move = MoveBy(Minter, vault);
                var other = new VfxTx { TransactionType = TransactionType.TX, FromAddress = Signers[1].Address, ToAddress = Minter.Address, Hash = Guid.NewGuid().ToString("N") };
                List<string> Kept() => BtcAttestBlockRules.KeepOnePerBlock(new List<VfxTx> { move, other }).Select(t => t.Hash).ToList();
                var faults = 0;
                LedgerIntegrityRules.ReadTextForTests = read => { if (read == code) { faults++; throw new OutOfMemoryException(); } };
                Assert.Equal(new[] { other.Hash }, Kept());
                Assert.True(faults > 0);
                LedgerIntegrityRules.ReadTextForTests = null;
                Assert.Equal(new[] { move.Hash, other.Hash }, Kept());
            }
            finally { LedgerIntegrityRules.ReadTextForTests = null; Globals.S3CVaultMoveHeight = prior; }
        }

        /// <summary>
        /// A fault of this node while it reads the code's text for a block is no answer about the vault: the block stores what every other
        /// node stores, and the text is read again by the next that asks. From the height a lock is judged as there too.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AFaultWhileABlockReadsTheCodesText_IsNoAnswerAboutTheVault(bool fromTheHeight)
        {
            using var gates = new KeyShareHoldGates();
            using var heights = new ReadHeights();
            var (uid, stillHere) = await VaultWithAHolderGone(PastWhatAJudgedReadHas);
            await ToTheBlockBeforeACheck(stillHere);
            if (fromTheHeight) Globals.ContractTextReadCountHeight = Tip + 1;
            Restart();
            ForgetTexts();
            var code = SmartContractStateTrei.GetSmartContractState(uid)!.ContractData;
            var faults = 0;
            try
            {
                LedgerIntegrityRules.ParseFactsForTests = read => { if (read == code) { faults++; throw new OutOfMemoryException(); } };
                if (fromTheHeight) await Refused(LockOf(uid), "bridge is not available for S3C contracts");
                await Apply(Tip + 1);
                Assert.Equal((4, 0), Stored(uid));
                Assert.True(faults > 0);
            }
            finally { LedgerIntegrityRules.ParseFactsForTests = null; }
            var reads = 0;
            try
            {
                SmartContractMain.DecompileForTests = read => { if (read == code) reads++; };
                for (var i = 0; i < 2; i++) Assert.True(VBTCChainView.GetVault(uid)!.Feature.IsS3C);
                Assert.Equal(1, reads);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>
        /// A block's apply that cannot run a vault's code for a fault of this node writes nothing made of that: a creation is not left out as no
        /// vault's, and a check block counts no key by the wrong class. The apply says that it is not whole, for which its caller marks the state.
        /// </summary>
        [Theory]
        [InlineData(true, "memory")]
        [InlineData(true, "disk")]
        [InlineData(false, "memory")]
        [InlineData(false, "disk")]
        public async Task AnApplyThatCannotRunAVaultsCode_IsFlagged_AndTakesItForNoOther(bool itsCreation, string fault)
        {
            using var gates = new KeyShareHoldGates();
            using var heights = new ReadHeights();
            string uid;
            string? code;
            VfxTx[] txs;
            if (itsCreation)
            {
                await Start();
                txs = new[] { CreationOf(1, out uid, out code) };
            }
            else
            {
                (uid, var stillHere) = await VaultWithAHolderGone(PastWhatAJudgedReadHas);
                await ToTheBlockBeforeACheck(stillHere);
                (txs, code) = (Array.Empty<VfxTx>(), SmartContractStateTrei.GetSmartContractState(uid)!.ContractData);
            }
            Globals.ContractTextReadCountHeight = Tip + 1;
            Restart();
            ForgetTexts();
            var faults = 0;
            try
            {
                SmartContractMain.DecompileForTests = read => { if (read == code) { faults++; throw fault == "memory" ? new OutOfMemoryException() : new System.IO.IOException("the disk"); } };
                var block = new Block { Height = Tip + 1, Hash = $"b{Tip + 1}", StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = txs.ToList() };
                Assert.False(await StateData.UpdateTreis(block));
                Assert.True(faults > 0);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }

        /// <summary>
        /// A node with no memory left to shorten what it read of a vault still knows what its code says: the creation's apply watches the
        /// vault, as every other node's does, and a later read keeps it. Any other reader is told of the lack, in a block too, and never given
        /// the texts as they are written, which other nodes do not judge by. After a start it is read as the same vault.
        /// </summary>
        [Fact]
        public async Task AnApplyWithNoMemoryToShortenAVault_StillWatchesIt()
        {
            using var heights = new ReadHeights();
            ReadHeights.All(long.MaxValue);
            await Start();
            var create = CreationOf(PastARunsLimits, out var uid, out _, repeatNames: true);
            var tried = 0;
            try
            {
                VBTCChainView.ShorteningForTests = () => { tried++; throw new OutOfMemoryException(); };
                await Apply(Tip + 1, create);
                Assert.Equal(3, tried);
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                using (ContractReadScope.Suspend()) Assert.Throws<NodeStateFaultException>(() => VBTCChainView.GetVault(uid));
                Assert.Null(VBTCChainView.FromState(SmartContractStateTrei.GetSmartContractState(uid), out var failed));
                Assert.True(failed);
                Assert.False(VBTCChainView.AnswerKept(uid));
                tried = 0;
                VBTCChainView.ShorteningForTests = () => { if (++tried < 3) throw new OutOfMemoryException(); };
                Assert.NotNull(VBTCChainView.GetVault(uid));                                                             // the third time it had it
                Restart();
            }
            finally { VBTCChainView.ShorteningForTests = null; }
            var watched = BtcAttestStore.ScriptRowForVault(uid);
            Assert.NotNull(watched);
            Assert.False(VBTCChainView.AnswerKept(uid));

            Assert.True(VBTCChainView.GetVault(uid)!.Feature.IsS3C);
            Assert.True(VBTCChainView.AnswerKept(uid));
            var holders = VBTCChainView.GetVault(uid)!.Feature.ValidatorAddressesSnapshot;
            Assert.Equal(holders.Distinct(StringComparer.Ordinal), holders);
            Restart();
            Assert.Equal(holders, VBTCChainView.GetVault(uid)!.Feature.ValidatorAddressesSnapshot);
            Assert.Equal(watched!.DepositAddress, BtcAttestStore.ScriptRowForVault(uid)!.DepositAddress);
        }

        /// <summary>Forgets what the texts of contract bodies say, as a start does.</summary>
        private static void ForgetTexts()
        {
            var facts = typeof(LedgerIntegrityRules).GetField("_bodyFacts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            facts.GetType().GetMethod("Clear")!.Invoke(facts, null);
        }

        /// <summary>
        /// A vault's code that cannot be read at one moment on one node, for its memory, its disk or a race, is read again: a lock is judged there
        /// as on every other node, of an ordinary vault and of an S3C one. A node whose memory or disk fails for longer while the code runs judges
        /// neither lock: it says nothing of them. (Where only the read of the text fails, the run, which reads it for itself, answers.)
        /// </summary>
        [Theory]
        [InlineData(false, "memory", 2)]
        [InlineData(false, "memory", int.MaxValue)]
        [InlineData(false, "disk", 2)]
        [InlineData(false, "disk", int.MaxValue)]
        [InlineData(false, "race", 2)]
        [InlineData(true, "memory", 2)]
        [InlineData(true, "memory", int.MaxValue)]
        [InlineData(true, "race", 2)]
        [InlineData(true, "memory, then a race", 3)]
        public async Task ALockOfAVaultWhoseCodeCannotBeReadNow_IsJudgedAsOnEveryNode(bool theText, string fault, int times)
        {
            using var heights = new ReadHeights();
            await Start();
            var vaults = new[] { await CreateVault(Tip + 1, keyHolders: Signers), await CreateVault(Tip + 1, keyHolders: Signers, isS3C: true) };
            await Deposit(vaults[0].Script, 300_000);
            for (var i = 0; i < 10; i++) await Apply(Tip + 1);
            Globals.ContractTextReadCountHeight = Tip + 1;
            Restart();
            ForgetTexts();
            var codes = vaults.Select(v => SmartContractStateTrei.GetSmartContractState(v.Uid)!.ContractData).ToList();
            var faults = new int[2];
            void Fail(string read)
            {
                var of = codes.IndexOf(read);
                if (of < 0 || faults[of] >= times) return;
                faults[of]++;
                throw fault == "memory" || (fault != "race" && fault != "disk" && faults[of] < 3) ? new OutOfMemoryException() : fault == "disk" ? new System.IO.IOException("disk") : new InvalidOperationException("collection was modified");
            }
            try
            {
                if (theText) LedgerIntegrityRules.ParseFactsForTests = Fail; else SmartContractMain.DecompileForTests = Fail;
                if (!theText && times > 2)
                {
                    foreach (var vault in vaults) await Assert.ThrowsAsync<NodeStateFaultException>(() => Verify(LockOf(vault.Uid), Tip + 1));
                    Assert.All(faults, count => Assert.True(count >= 3));
                    if (fault == "disk") Assert.Throws<NodeStateFaultException>(() => VBTCChainView.GetVault(vaults[1].Uid));    // passed on, as before
                    else Assert.Null(VBTCChainView.GetVault(vaults[1].Uid));                                          // a read of this node's own: not now
                    return;
                }
                var (ok, why) = await Verify(LockOf(vaults[0].Uid), Tip + 1);
                Assert.True(ok, why);
                Assert.True(faults[0] > 0);
                await Refused(LockOf(vaults[1].Uid), "bridge is not available for S3C contracts");
                Assert.True(faults[1] > 0);
            }
            finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; }
        }

        /// <summary>
        /// Code that fails three times in a row, or whose text does, is run no more for a while, and is no vault's: to a block's apply, to its
        /// judgement of a lock and at admission. It is asked again after that: whatever failed it on this node alone is not kept.
        /// </summary>
        [Theory]
        [InlineData(false, "a block's apply")]
        [InlineData(true, "a block's apply")]
        [InlineData(false, "a lock's judgement")]
        [InlineData(true, "a lock's judgement")]
        [InlineData(false, "admission")]
        [InlineData(true, "admission")]
        public async Task AVaultsCodeThatFailsEachTime_IsHeldForAWhile_AndReadAgain(bool theText, string by)
        {
            using var heights = new ReadHeights();
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await Deposit(vault.Script, 300_000);
            for (var i = 0; i < 10; i++) await Apply(Tip + 1);
            Globals.ContractTextReadCountHeight = Tip + 1;
            Restart();
            ForgetTexts();
            var code = SmartContractStateTrei.GetSmartContractState(vault.Uid)!.ContractData;
            var (failing, tries, now, clock) = (true, 0, 5_000_000L, VBTCService.DecompileClockMs);
            void Fail(string read)
            {
                if (read != code || !failing) return;
                tries++;
                throw new InvalidOperationException("collection was modified");
            }
            async Task<bool> IsAVaults()
            {
                if (by != "a block's apply")
                {
                    var (ok, why) = by == "admission" ? await TransactionValidatorService.VerifyTX(LockOf(vault.Uid)) : await Verify(LockOf(vault.Uid), Tip + 1);
                    return ok || !why.Contains("not available for S3C contracts");
                }
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                using (ContractReadScope.Suspend()) return VBTCChainView.GetVault(vault.Uid) != null;
            }
            try
            {
                VBTCService.DecompileClockMs = () => now;
                if (theText) LedgerIntegrityRules.ParseFactsForTests = Fail; else SmartContractMain.DecompileForTests = Fail;
                for (var i = 0; i < 5; i++) Assert.False(await IsAVaults());
                Assert.Equal(3, tries);
                failing = false;
                Assert.False(await IsAVaults());
                now += VBTCService.DecompileFailureHoldMs + 1;
                Assert.True(await IsAVaults());
            }
            finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; VBTCService.DecompileClockMs = clock; }
        }

        /// <summary>
        /// A pass over contracts, which runs a vault's code itself, is told a failure from an answer: it tries that vault again, and not
        /// before the failure is no longer held.
        /// </summary>
        [Theory]
        [InlineData(false, "a race")]
        [InlineData(true, "a race")]
        [InlineData(false, "memory")]
        [InlineData(false, "a limit of its own reads")]
        public async Task APassIsToldThatAVaultsReadFailed(bool theText, string fault)
        {
            using var heights = new ReadHeights();
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            Restart();
            ForgetTexts();
            var header = SmartContractStateTrei.GetSmartContractHeader(vault.Uid)!;
            var (now, clock) = (5_000_000L, VBTCService.DecompileClockMs);
            void Fail(string read)
            {
                if (read == header.ContractData) throw fault == "memory" ? new OutOfMemoryException() : fault == "a race" ? new InvalidOperationException("collection was modified")
                    : new ContractReadLimitException("the read was stopped");
            }
            try
            {
                VBTCService.DecompileClockMs = () => now;
                if (theText) LedgerIntegrityRules.ParseFactsForTests = Fail; else SmartContractMain.DecompileForTests = Fail;
                for (var i = 0; i < 2; i++)
                {
                    Assert.Null(VBTCChainView.FromState(header.CodeOnly(), out var failed));
                    Assert.Equal((fault != "a limit of its own reads", fault == "a race"), (failed, VBTCService.VaultFailureHeld(header)));
                }
                SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null;
                now += VBTCService.DecompileFailureHoldMs + 1;
                Assert.False(VBTCService.VaultFailureHeld(header));
                Assert.NotNull(VBTCChainView.FromState(header.CodeOnly(), out var stillFailed));
                Assert.False(stillFailed);
            }
            finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; VBTCService.DecompileClockMs = clock; }
        }

        /// <summary>
        /// A watched vault's code replaced by code that reads the clock (as in <see cref="AWatchedVaultsCode_ReplacedByOneThatIsNoVaults_IsNoVaultsOnAnyNode"/>)
        /// is no vault's as soon as its text was read, on a node that lacked the memory for it at first too: it is not run for that.
        /// </summary>
        [Fact]
        public async Task AfterALackOfMemory_ReplacedCodeThatReadsTheClock_IsNoVaults()
        {
            using var gates = new KeyShareHoldGates();
            using var heights = new ReadHeights();
            var (uid, _) = await VaultWithAHolderGone(PastWhatAJudgedReadHas, hidden: true);
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.VaultContractData(uid, Minter.Address, BtcAttestStore.ScriptRowForVault(uid)!.DepositAddress, snapshot: Signers.Select(s => s.Address)));
            var body = NEW29_ContractCodeTests.Body(source + "\nfunction Later() : bool\n{\nreturn dateProc(\"1\")\n}\n");
            var update = SignedBy(Minter, Minter.Address, TransactionType.NFT_TX, new[] { new { Function = "Update()", ContractUID = uid, Data = body, MD5List = "NA" } });
            var (ok, why) = await Verify(update, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, update);
            Globals.ContractTextReadCountHeight = Tip + 1;
            Restart();
            ForgetTexts();
            var faults = 0;
            try
            {
                LedgerIntegrityRules.ParseFactsForTests = read => { if (read == body && faults < 2) { faults++; throw new OutOfMemoryException(); } };
                await Refused(LockOf(uid), "bridge is not available for S3C contracts");
                Assert.Equal(2, faults);
            }
            finally { LedgerIntegrityRules.ParseFactsForTests = null; }
        }

        /// <summary>A lack of memory is over when it is over: however often a block's reads failed for it, with no answer, the next is made, and a lock is judged by it.</summary>
        [Fact]
        public async Task AfterALackOfMemory_AVaultsCodeIsReadAtOnce()
        {
            using var heights = new ReadHeights();
            await Start();
            var vaults = new[] { await CreateVault(Tip + 1, keyHolders: Signers), await CreateVault(Tip + 1, keyHolders: Signers, isS3C: true) };
            await Deposit(vaults[0].Script, 300_000);
            for (var i = 0; i < 10; i++) await Apply(Tip + 1);
            Globals.ContractTextReadCountHeight = Tip + 1;
            Restart();
            try
            {
                SmartContractMain.DecompileForTests = _ => throw new OutOfMemoryException();
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                using (ContractReadScope.Suspend())
                    for (var i = 0; i < 4; i++) Assert.All(vaults, v => Assert.Throws<NodeStateFaultException>(() => VBTCChainView.GetVault(v.Uid)));
            }
            finally { SmartContractMain.DecompileForTests = null; }
            await Refused(LockOf(vaults[1].Uid), "bridge is not available for S3C contracts");
            var (ok, why) = await Verify(LockOf(vaults[0].Uid), Tip + 1);
            Assert.True(ok, why);
        }

        /// <summary>
        /// The withdrawal store worked out again from the chain counts a vote as its block did: the code of a vault the chain does not watch
        /// (of a watched one it holds no votes) is read as of that block, without the limits that came later.
        /// </summary>
        [Fact]
        public async Task ARebuiltWithdrawalStore_CountsAVoteAsItsBlockDid()
        {
            using var heights = new ReadHeights();
            ReadHeights.All(long.MaxValue);
            await Start();
            Globals.VbtcCancellationVoteRulesHeight = long.MaxValue; // (the test base puts it back)
            await Apply(Tip + 1, CreationOf(PastARunsLimits, out var uid, out _, hidden: true));
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).DeleteMany(k => k.SmartContractUID == uid);
            var at = Tip + 1;
            void Open()
            {
                VBTCWithdrawalCancellation.GetDb()!.DeleteAllSafe();
                VBTCWithdrawalCancellation.SaveCancellation(new VBTCWithdrawalCancellation
                {
                    CancellationUID = "one", SmartContractUID = uid, OwnerAddress = Minter.Address, WithdrawalRequestHash = "request", BTCTxHash = "", FailureProof = "", ValidatorVotes = new Dictionary<string, bool>(),
                });
            }
            Open();
            VfxTx Vote(V by)
            {
                var vote = SignedBy(by, by.Address, TransactionType.VBTC_V2_WITHDRAWAL_VOTE, new { Function = "VBTCWithdrawalVote()", ContractUID = uid, CancellationUID = "one", Approve = true });
                vote.Height = at;
                return vote;
            }
            var block = new Block { Height = at, Hash = $"b{at}-{Guid.NewGuid():N}", StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = new List<VfxTx> { Vote(Unfunded), Vote(Signers[0]) } };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.NotNull(VBTCValidatorRegistry.GetValidatorAt(Unfunded.Address, at));                                // a validator, and no holder of the vault's key
            IEnumerable<string> Counted() => VBTCWithdrawalCancellation.GetCancellation("one")!.ValidatorVotes.Keys;
            Assert.True(await StateData.UpdateTreis(block));
            Assert.Equal(new[] { Signers[0].Address }, Counted());

            Open();                                                                                                   // the store as it was before the block
            ReadHeights.All(at + 1);
            Restart();
            var rebuilt = await VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test");
            Assert.True(rebuilt.Success, rebuilt.Message);
            Assert.Equal(new[] { Signers[0].Address }, Counted());
        }

        /// <summary>A vault whose code answers alike is one read for every reader of it, before the height and from it.</summary>
        [Fact]
        public async Task AnOrdinaryVaultsCode_IsReadOnceForAllWhoAskWhatItIs()
        {
            using var heights = new ReadHeights();
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers, isS3C: true);
            Restart();
            var reads = 0;
            try
            {
                SmartContractMain.DecompileForTests = _ => reads++;
                using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
                using (ContractReadScope.Suspend())
                    for (var i = 0; i < 2; i++) Assert.True(VBTCChainView.GetVault(vault.Uid)!.Feature.IsS3C);
                Assert.True(VBTCChainView.GetVault(vault.Uid)!.Feature.IsS3C);
                Assert.True(VBTCService.ResolveContractIsS3C(vault.Uid));
                Assert.Equal(1, reads);
                Assert.Equal((true, true, true), IsS3C(vault.Uid));                                                   // a judgement below the height reads it within its budget too
                Assert.Equal(2, reads);
                Globals.ContractTextReadCountHeight = Tip + 1;
                Assert.Equal((true, true, true), IsS3C(vault.Uid));
                await Refused(LockOf(vault.Uid), "bridge is not available for S3C contracts");
                Assert.Equal(2, reads);
            }
            finally { SmartContractMain.DecompileForTests = null; }
        }
    }
}
