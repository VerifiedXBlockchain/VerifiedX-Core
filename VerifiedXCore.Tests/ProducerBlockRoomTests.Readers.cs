using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The block's contract read allowance among the rows that may read code: from Globals.ContractBlockReadBudgetHeight they
    /// take their turns with the rest lane's readers, whatever their type, and the readers' order leaves no honest reader out
    /// for good behind cheaper reads.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        /// <summary>The contract read rules of the devnet in force from the next block, the read allowance among them.</summary>
        private static void ContractReadRules()
        {
            Globals.StoredReadOncePerBlockHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadBudgetHeight = Globals.ContractTextReadCountHeight = 1;
            Globals.VbtcV1RetirementHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = 1;
            Globals.RewriteRuleTypesHeight = Globals.RoyaltyRewriteRulesHeight = Globals.TypeDefinedFieldsHeight = 1;
            Globals.ContractBlockReadBudgetHeight = 1;
        }

        private static string NewContractUid() => Guid.NewGuid().ToString("N") + ":" + Now;

        /// <summary>A contract body whose reading costs a block's allowance: <paramref name="calls"/> calls of a thousand-line function, and 60 functions of <paramref name="chain"/> steps, then <paramref name="tail"/>.</summary>
        private static string HeavyBody(string uid, string minter, int calls, int chain, string tail = "")
        {
            static string Name(int i) { var s = ""; do { s = (char)('a' + i % 26) + s; i /= 26; } while (i > 0); return s; }
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, minter, null, name: "Plain")).Replace("\r\n", "\n");
            var leaf = "function Leaf() : int {\n var a = 0\n" + string.Concat(Enumerable.Repeat(" a = a + 1\n", 1_000)) + " return a\n}\n";
            var heavy = "function Heavy() : int { return " + string.Join(" + ", Enumerable.Repeat("Leaf()", calls)) + " }\n";
            var chains = chain == 0 ? "" : string.Concat(Enumerable.Range(0, 60).Select(f => "function Chain" + Name(f) + "() : int {\n var q = 0\n q = " + string.Concat(Enumerable.Repeat("q = ", chain)) + "1\n return q\n}\n"));
            return NEW29_ContractCodeTests.Body(source.Replace("   return SmartContractUID\n", "   var heavy = Heavy()\n   return SmartContractUID\n", StringComparison.Ordinal) + "\n" + leaf + heavy + chains + tail);
        }

        /// <summary>A mint of a contract of its own by a funded sender; with <paramref name="heavy"/>, one whose code takes a large part of the allowance.</summary>
        private static Transaction AMint(bool heavy, long? timestamp = null)
        {
            var minter = Funded();
            var uid = NewContractUid();
            return Sign(new Transaction
            {
                FromAddress = minter.Address, ToAddress = minter.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = heavy ? HeavyBody(uid, minter.Address, 1, 0) : VbtcTestContracts.BuildContractData(uid, minter.Address, null, name: "Plain") } }),
            }, minter, timestamp);
        }

        /// <summary>A validator's heartbeat or registration as a validator sends it; with <paramref name="code"/>, a field carrying contract code too.</summary>
        private static Transaction AValidatorRow(TransactionType type, string? code)
        {
            var v = AKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = v.Address, Balance = 60_000M, Nonce = 0 });
            var data = JObject.FromObject(new
            {
                ValidatorAddress = v.Address, IPAddress = "203.113.7.9", FrostPublicKey = v.Pub,
                BaseAddress = VerifiedXCore.Bitcoin.Services.ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(v.Pub),
                RegistrationBlockHeight = Tip, IsS3C = false, Signature = SignatureService.CreateSignature(v.Address, v.Priv, v.Pub),
            });
            if (type == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) { data.Remove("RegistrationBlockHeight"); data["ReactivationBlockHeight"] = Tip; data["PreviousIPAddress"] = ""; }
            if (code != null) data["Data"] = code;
            var tx = new Transaction { Timestamp = Now, FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M, Nonce = 0, TransactionType = type, Data = data.ToString(Formatting.None) };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Priv, v.Pub);
            return tx;
        }

        /// <summary>The transactions a producer puts in the next block, as BlockchainData.CraftNewBlock chooses them (within the cap and the read allowance).</summary>
        private static async Task<List<Transaction>> Proposed()
        {
            var (height, now) = (Tip + 1, Now);
            List<Transaction> passed;
            using (ContractClock.ForBlock(now, height)) passed = await TransactionData.ProcessTxPool();
            return LedgerIntegrityRules.WithinContractReadBudget(LedgerIntegrityRules.WithinTransactionCap(passed, 1, height), height, now);
        }

        /// <summary>Proposals until <paramref name="all"/> are in one (each proposal's rows then leave the pool, as a block takes them): the proposal they are in, or 0 after <paramref name="most"/>.</summary>
        private static async Task<int> ProposalTheyAreIn(IReadOnlyCollection<Transaction> all, int most)
        {
            var waiting = all.Select(t => t.Hash).ToHashSet();
            for (var proposal = 1; proposal <= most; proposal++)
            {
                var chosen = await Proposed();
                waiting.ExceptWith(chosen.Select(t => t.Hash));
                if (waiting.Count == 0) return proposal;
                foreach (var t in chosen) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash); // a block takes them
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
            return 0;
        }

        /// <summary>
        /// The first <paramref name="most"/> of <paramref name="texts"/>, each under a key named Data, or as many as a transaction has room for:
        /// how long a packed text is depends on the machine that packs it.
        /// </summary>
        private static string Carrying(int most, IEnumerable<string> texts)
        {
            var (taken, room) = (new List<object>(), LedgerIntegrityRules.DefaultMaxTxSizeBytes - 1_000); // what is not Data takes less than 1,000
            foreach (var text in texts.Take(most))
            {
                if ((room -= JsonConvert.SerializeObject(JsonConvert.SerializeObject(new { Data = text })).Length) < 0) break; // as it stands in the transaction
                taken.Add(new { Data = text });
            }
            Assert.NotEmpty(taken);
            return JsonConvert.SerializeObject(taken);
        }

        /// <summary>Up to 128 packed texts of about 60,000 '#' each: valid, and slow for a full check to read.</summary>
        private static string SlowData() => Carrying(128, Enumerable.Range(0, 128).Select(i => NEW29_ContractCodeTests.Body(new string('#', 60_000 + i))));

        /// <summary>A payment of a funded sender carrying <see cref="SlowData"/>.</summary>
        private static Transaction ASlowPayment(long at)
        {
            var from = Funded();
            return Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = AKey().Address, Amount = (0.1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX, Data = SlowData(),
            }, from, at);
        }

        /// <summary>
        /// The proposal's clock moves on by <paramref name="slowMs"/> for each full check of one of <paramref name="slow"/>, as a
        /// slow machine's does, and stands still otherwise.
        /// </summary>
        private static void SlowChecksOf(IEnumerable<Transaction> slow, long slowMs)
        {
            var hashes = slow.Select(t => t.Hash).ToHashSet();
            long clock = 0;
            TransactionData.ProposalMilliseconds = () => System.Threading.Interlocked.Read(ref clock);
            TransactionData.FullCheckingForTests = t => { if (hashes.Contains(t.Hash)) System.Threading.Interlocked.Add(ref clock, slowMs); };
        }

        /// <summary>
        /// Below the read allowance's height (none of its heights set, as on mainnet): ten payments carrying text that is slow to
        /// check, each taking 1.2 s of the proposal's time, dated before twenty honest payments. Rows that may read go behind
        /// the others at every height, as the time limits act at every height: the honest payments are in the first block.
        /// </summary>
        [Fact]
        public async Task BelowTheReadHeights_SlowPayments_GoBehind_AndHonestPaymentsGoIn()
        {
            try
            {
                await Start();
                Assert.True(Tip + 1 < Globals.ContractBlockReadBudgetHeight);
                var now = Now;
                var slow = new List<Transaction>();
                for (var i = 0; i < 10; i++)
                {
                    var tx = ASlowPayment(now - 300 + i);
                    Assert.True(await PeerTakes(tx), "a payment carrying slow text is taken");
                    slow.Add(tx);
                }
                Assert.True(CandidateFacts.Of(slow[0]).MayReadCode);
                var honest = await Payments(20);
                SlowChecksOf(slow, 1_200);

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.All(honest, p => Assert.Contains(p.Hash, hashes));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Below the read allowance's height, slow rows in all three lanes (heartbeats, payments and token transfers carrying text
        /// that is slow to check, 1.2 s each), dated before honest rows of each lane: the owner's Recover(), payments, token
        /// transfers and a mint, which reads code too and goes after the slow rows only by what they pay per read. All honest
        /// rows are in the first block.
        /// </summary>
        [Fact]
        public async Task BelowTheReadHeights_SlowRowsInEveryLane_GoBehind_AndHonestRowsGoIn()
        {
            try
            {
                await Start();
                var now = Now;
                var token = TokenUid(7);
                Token(token);
                var slow = new List<Transaction>();
                for (var i = 0; i < 3; i++) slow.Add(AValidatorRow(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, NEW29_ContractCodeTests.Body(new string('#', 60_000))));
                for (var i = 0; i < 3; i++) slow.Add(ASlowPayment(now - 300 + i));
                for (var i = 0; i < 2; i++)
                {
                    var from = Holder(token);
                    slow.Add(Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = AKey().Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.FTKN_TX,
                        Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = token, FromAddress = from.Address, ToAddress = AKey().Address, Amount = 1M, Data = NEW29_ContractCodeTests.Body(new string('#', 60_000)) }),
                    }, from, now - 290 + i));
                }
                foreach (var tx in slow) { Pooled(tx); MempoolEvictionUtility.NoteInserted(tx); }
                Assert.All(slow, t => Assert.True(CandidateFacts.Of(t).MayReadCode));
                var owners = Recover(AReserve());
                Assert.True(await PeerTakes(owners));
                var payments = await Payments(10);
                var transfers = new List<Transaction>();
                for (var i = 0; i < 3; i++) { var t = Transfer(Holder(token), token, AKey().Address, now - 10 + i); Assert.True(await PeerTakes(t)); transfers.Add(t); }
                var mint = AMint(heavy: false, now - 5);
                Assert.True(await PeerTakes(mint));
                SlowChecksOf(slow, 1_200);

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(owners.Hash, hashes);
                Assert.All(payments.Concat(transfers), t => Assert.Contains(t.Hash, hashes));
                Assert.Contains(mint.Hash, hashes);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>The forms a row's Data may take: the wallets' own calls and others no producer takes.</summary>
        private static readonly (string Name, string? Data, bool IsCall, bool IsNameCall)[] Forms =
        {
            ("null", null, false, false), ("empty", "", false, false), ("an empty list", "[]", false, false), ("an empty object", "{}", false, true),
            ("the text null", "null", false, false), ("a number", "5", false, false), ("a string", "\"s\"", false, false), ("a list of numbers", "[1,2]", false, false),
            ("no function", "{\"ContractUID\":\"abc:1\"}", false, true), ("no contract", "{\"Function\":\"Transfer()\"}", false, true),
            ("TransferCoinMulti()", "{\"Function\":\"TransferCoinMulti()\"}", true, true),
            ("a call in a list", "[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\",\"ToAddress\":\"xTo\",\"Locators\":\"\",\"MD5List\":\"\"}]", true, false),
            ("a call", "{\"Function\":\"TokenTransfer()\",\"ContractUID\":\"def:1\",\"FromAddress\":\"xFrom\",\"ToAddress\":\"xTo\",\"Amount\":1}", true, true),
            ("a name call", "{\"Function\":\"AdnrCreate()\",\"Name\":\"alice\"}", false, true),
            ("a BTC name call", "{\"Function\":\"BTCAdnrCreate()\",\"Name\":\"alice\",\"BTCAddress\":\"bc1q\",\"Message\":\"m\",\"Signature\":\"s\"}", false, true),
            ("a function that is no text", "{\"Function\":{\"a\":1},\"ContractUID\":\"abc:1\"}", false, false),
            ("a create whose name is no text", "{\"Function\":\"AdnrCreate()\",\"Name\":{}}", false, false),
            ("a delete whose name is no text", "{\"Function\":\"AdnrDelete()\",\"Name\":{}}", false, false),
            ("a transfer whose name is no text", "{\"Function\":\"AdnrTransfer()\",\"Name\":{}}", false, false),
        };

        /// <summary>
        /// For every type and every form: a row no producer takes (TransactionData.NoProducerTakes) is exactly one of a type that
        /// must call a contract whose Data names no function and contract, or a name transaction whose Data does not read as its
        /// call. The wallets' own calls of every type, and every form of the other types, are taken.
        /// </summary>
        [Fact]
        public void ARowNoProducerTakes_IsOnlyOneTheProducersPassRejectsForItsText()
        {
            foreach (var type in Enum.GetValues<TransactionType>())
                foreach (var (name, data, isCall, isNameCall) in Forms)
                {
                    var tx = new Transaction { TransactionType = type, Data = data, FromAddress = "xFrom", ToAddress = "xTo" };
                    var expected = type == TransactionType.ADNR ? !isNameCall
                        : TransactionData.TakesAContractCall(type) && !isCall;
                    Assert.True(expected == (TransactionData.NoProducerTakes(tx) != null), $"{type}, {name}: {TransactionData.NoProducerTakes(tx) ?? "taken"}");
                }
            Assert.True(TransactionData.TakesAContractCall(TransactionType.NFT_TX));
            Assert.True(TransactionData.TakesAContractCall(TransactionType.FTKN_BURN));
            Assert.False(TransactionData.TakesAContractCall(TransactionType.TX));
            Assert.False(TransactionData.TakesAContractCall(TransactionType.VBTC_V2_BTC_REPORT)); // an attestation's own rules
        }

        /// <summary>A contract transfer of a funded sender whose Data names no function or contract: valid by its own rules, taken by no producer.</summary>
        private static Transaction ATransferNamingNoCall(long at)
        {
            var by = Funded(1M);
            return Sign(new Transaction { FromAddress = by.Address, ToAddress = AKey().Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_TX, Data = "{}" }, by, at);
        }

        /// <summary>A peer's contract transfer whose Data names no call is refused at admission, for that reason, before its sender is read.</summary>
        [Fact]
        public async Task ARowNoProducerTakes_IsRefusedAtAdmission()
        {
            await Start();
            var tx = ATransferNamingNoCall(Now - 10);
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            Assert.False(ok);
            Assert.Equal(TransactionData.NoProducerTakes(tx), why);
            Assert.False(await PeerTakes(tx));
            Assert.False(InPool(tx));
        }

        /// <summary>
        /// 2,300 such rows in the pool (as an older node's pool keeps them), filled up again before every proposal, older than 44
        /// mints: the precheck finds them dead from their facts and removes them unchecked (a block's removals at a time), and every
        /// mint is in the first block.
        /// </summary>
        [Fact]
        public async Task RowsNoProducerTakes_AreRemovedUnchecked_AndTheMintsGoIn()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var now = Now;
                var mints = Enumerable.Range(0, 44).Select(i => AMint(heavy: i % 11 == 0, now - 20 + i % 10)).ToList();
                foreach (var m in mints) Assert.True(await PeerTakes(m));
                var bad = new List<Transaction>();
                for (var i = 0; i < 2_300; i++)
                {
                    var tx = ATransferNamingNoCall(now - 300 + i % 200);
                    Pooled(tx);
                    MempoolEvictionUtility.NoteInserted(tx);
                    bad.Add(tx);
                }
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var badHashes = bad.Select(t => t.Hash).ToHashSet();
                var checkedInFull = CountFullChecks(t => badHashes.Contains(t.Hash));

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(mints, m => Assert.Contains(m.Hash, chosen));
                Assert.Equal(0, checkedInFull());
                Assert.Equal(bad.Count - MempoolSizeUtility.MaxRemovalsPerBlock, bad.Count(InPool)); // removed up to a block's removals; the rest by the next
            }
            finally { RestoreLanes(); }
        }

        /// <summary>A BTC name create of a funded sender of its own, for <paramref name="name"/> at the Bitcoin address of <paramref name="btc"/>, signed by that key.</summary>
        private static Transaction ABtcNameCreate(NBitcoin.Key btc, string name, long at)
        {
            var from = Funded();
            var message = Now.ToString();
            var signature = VerifiedXCore.Bitcoin.Services.SignatureService.CreateSignature(btc.ToHex(), message);
            return Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = "Adnr_Base", Amount = Globals.ADNRRequiredRBX, Nonce = 0, TransactionType = TransactionType.ADNR,
                Data = JsonConvert.SerializeObject(new { Function = "BTCAdnrCreate()", Name = name, BTCAddress = btc.PubKey.GetAddress(NBitcoin.ScriptPubKeyType.Segwit, Globals.BTCNetwork).ToString(), Message = message, Signature = signature }),
            }, from, at);
        }

        /// <summary>
        /// 2,100 senders' BTC name creates of different names for one Bitcoin address, older than 20 token transfers: a block takes
        /// one name for an address, so the others wait for a later block, unchecked, and the transfers are in the first block.
        /// </summary>
        [Fact]
        public async Task BtcNamesForOneAddress_WaitUnchecked_AndTheOthersGoIn()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var btc = new NBitcoin.Key();
                var names = new List<Transaction>();
                for (var i = 0; i < 2_100; i++)
                {
                    var tx = ABtcNameCreate(btc, $"n{i}", Now - 300 + i % 200);
                    if (i == 0) { var (ok, why) = await TransactionValidatorService.VerifyTX(tx); Assert.True(ok, why); }
                    Assert.True(await PeerTakes(tx), "each is valid alone");
                    names.Add(tx);
                }
                var token = TokenUid(5);
                Token(token);
                var transfers = new List<Transaction>();
                for (var i = 0; i < 20; i++) { var t = Transfer(Holder(token), token, AKey().Address, Now - 10 + i % 5); Assert.True(await PeerTakes(t)); transfers.Add(t); }
                var nameHashes = names.Select(t => t.Hash).ToHashSet();
                var namesChecked = CountFullChecks(t => nameHashes.Contains(t.Hash));

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.Equal(1, names.Count(t => chosen.Contains(t.Hash))); // one name for the address
                Assert.All(transfers, t => Assert.Contains(t.Hash, chosen));
                Assert.Equal(1, namesChecked());
            }
            finally { RestoreLanes(); }
        }

        /// <summary><paramref name="tx"/> of <paramref name="by"/>, paying <paramref name="times"/> the smallest fee.</summary>
        private static Transaction SignAtFee(Transaction tx, Key by, decimal times, long? timestamp = null)
        {
            tx.Timestamp = timestamp ?? Now;
            tx.Fee = FeeCalcService.CalculateTXFee(tx) * times;
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Priv, by.Pub);
            return tx;
        }

        /// <summary>A vault creation of <paramref name="holders"/> key holders: about 200 KB at 440, read as a contract.</summary>
        private Transaction AVaultCreation(int holders, decimal times = 1M, Key? sender = null, long nonce = 0)
        {
            var by = sender ?? Funded();
            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid(by.Address);
            var rng = new Random();
            string R(int n) { var b = new byte[n]; rng.NextBytes(b); return Convert.ToBase64String(b); }
            var members = Enumerable.Range(0, holders).Select(_ => "R" + R(30).Replace("+", "a").Replace("/", "b").Substring(0, 33)).OrderBy(a => a, StringComparer.Ordinal).ToList();
            var proof = JsonConvert.SerializeObject(new { ProofType = "DKG_ATTESTED_V2", ContractUID = uid, Participants = members, Attestations = members.Select(m => new { ValidatorAddress = m, Signature = R(71) + "." + R(66) }) });
            var body = VbtcTestContracts.BuildContractData(uid, by.Address, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.TokenizationV2, FeatureFeatures = new VerifiedXCore.Models.SmartContracts.TokenizationV2Feature
                {
                    AssetName = "vBTC", AssetTicker = "vBTC", DepositAddress = NewTaprootAddress(), Version = 2, ValidatorAddressesSnapshot = members,
                    FrostGroupPublicKey = "02" + Convert.ToHexString(new NBitcoin.Key().PubKey.ToBytes()[1..]).ToLowerInvariant(), RequiredThreshold = 51,
                    DKGProof = proof.ToBase64(), ProofBlockHeight = 1, CeremonyId = uid, ImageBase = "default",
                } },
            }, name: "vBTC");
            return SignAtFee(new Transaction
            {
                FromAddress = by.Address, ToAddress = by.Address, Amount = 0.0M, Nonce = nonce, TransactionType = TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            }, by, times, Now - 20);
        }

        /// <summary>A RESERVE transaction with no Data from an ordinary address: valid, read as no contract code, about 640 bytes.</summary>
        private static Transaction AReserveRowWithNoData(long at)
        {
            var by = Funded(1M);
            return Sign(new Transaction { FromAddress = by.Address, ToAddress = "Reserve_Base", Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.RESERVE }, by, at);
        }

        /// <summary>Puts rows that read no code (<paramref name="restKb"/>) and padded payments (<paramref name="paymentsKb"/>) in the pool, older than the honest rows.</summary>
        private static void Crowd(int restKb, int paymentsKb)
        {
            for (long bytes = 0; bytes < restKb * 1024L;)
            {
                var t = AReserveRowWithNoData(Now - 200);
                Pooled(t);
                MempoolEvictionUtility.NoteInserted(t);
                bytes += PooledBytes(t);
            }
            for (long bytes = 0; bytes < paymentsKb * 1024L;)
            {
                var t = Pay(Funded(), 0, Now - 200, size: 27_000);
                Pooled(t);
                MempoolEvictionUtility.NoteInserted(t);
                bytes += PooledBytes(t);
            }
            MempoolEvictionUtility.InvalidateAdmissionStats();
        }

        /// <summary>The chain moves on by an empty block: the next proposal is for the next height.</summary>
        private async Task NextTip()
        {
            var tip = Tip;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null)), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>Proposals, the tip moving on after each and <paramref name="refill"/> run before each, until all of <paramref name="rows"/> are in one: the last proposal's number, or 0 after <paramref name="most"/>.</summary>
        private async Task<int> BlocksUntilIn(IReadOnlyCollection<Transaction> rows, int most, Action refill)
        {
            var waiting = rows.Select(t => t.Hash).ToHashSet();
            for (var proposal = 1; proposal <= most; proposal++)
            {
                refill();
                var chosen = await Proposed();
                waiting.ExceptWith(chosen.Select(t => t.Hash));
                if (waiting.Count == 0) return proposal;
                foreach (var t in chosen) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash); // a block takes them
                MempoolEvictionUtility.InvalidateAdmissionStats();
                await NextTip();
            }
            return 0;
        }

        /// <summary>A mint of a contract of its own at <paramref name="times"/> the smallest fee.</summary>
        private static Transaction AMintAt(decimal times, long? at = null)
        {
            var minter = Funded();
            var uid = NewContractUid();
            return SignAtFee(new Transaction { FromAddress = minter.Address, ToAddress = minter.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, minter.Address, null, name: "Plain"), MD5List = "NA" } }) }, minter, times, at ?? Now - 20);
        }

        /// <summary>
        /// Two vault creations of about 200 KB, beside 100 KB of rest-lane rows that read no code and a full payments lane, all
        /// filled up again before every proposal: by the lane's order they come after those rows and never fit what they leave
        /// of the lane's part. The first place goes to the best paid reader, one larger than a quarter of the lane's part in
        /// blocks of even height, so both are in within four proposals.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1_000)]
        public async Task LargeVaultCreations_BesideRowsThatReadNoCode_AreProposedWithinFourBlocks(int loadMs)
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            var priorLoaded = TransactionData.LoadedForTests;
            try
            {
                var clock = 0L;
                TransactionData.ProposalMilliseconds = () => System.Threading.Interlocked.Read(ref clock);
                TransactionData.LoadedForTests = () => System.Threading.Interlocked.Add(ref clock, loadMs);
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1; // a vault's creation may be up to 256 KB
                var vaults = new[] { AVaultCreation(440), AVaultCreation(440) };
                foreach (var v in vaults) Assert.True(await PeerTakes(v), "a vault creation is taken");
                Assert.True(PooledBytes(vaults[0]) > MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Rest) / 2);
                Assert.InRange(await BlocksUntilIn(vaults, 4, () => Crowd(100, 1_100)), 1, 4);
            }
            finally { TransactionData.LoadedForTests = priorLoaded; Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        [Fact]
        public async Task AReaderLargerThanTheRemainingShare_StillGoesBeforeACheaperReader()
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            var priorSearch = TransactionData.FirstReadersSearchForTests;
            try
            {
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var large = AVaultCreation(440, 10M);
                var small = AMintAt(1M);
                Assert.True(await PeerTakes(large));
                Assert.True(await PeerTakes(small));
                Assert.Equal(large.Hash, TransactionData.BestPaidReadsFirst(new() { small, large })[0].Hash);
                Crowd(110, 0);
                var part = MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Rest);
                Assert.True(PooledBytes(large) > part - 110 * 1024);
                Assert.True(PooledBytes(large) + PooledBytes(small) + 112 * 1024 < MempoolSizeUtility.PriorityLaneBytes);

                // Leave the ordinary price order to choose both readers after the non-readers.
                long clock = 0;
                TransactionData.ProposalMilliseconds = () => System.Threading.Interlocked.Read(ref clock);
                TransactionData.FirstReadersSearchForTests = () => System.Threading.Interlocked.Add(ref clock,
                    MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, MempoolSizeUtility.Lane.Rest) / 4);
                var checkedReaders = new List<string>();
                TransactionData.FullCheckingForTests = tx =>
                {
                    if (tx.Hash == large.Hash || tx.Hash == small.Hash) checkedReaders.Add(tx.Hash);
                };
                var chosen = await Proposed();
                Assert.Contains(chosen, t => t.Hash == small.Hash);
                Assert.Contains(chosen, t => t.Hash == large.Hash);
                Assert.Equal(new[] { large.Hash, small.Hash }, checkedReaders);
            }
            finally
            {
                TransactionData.FirstReadersSearchForTests = priorSearch;
                Globals.VbtcVaultTxSizeHeight = priorSize;
                RestoreLanes();
            }
        }

        /// <summary>
        /// A better-paid reader that does not fit the part has the shared room before a cheaper one, which waits with its own
        /// part: only at the front of its sender, for one block, and where the shared room is there for it. With payments that
        /// fill the block it is not, and the cheaper reader has its half at once.
        /// </summary>
        [Theory]
        [InlineData(true, 300)]
        [InlineData(false, 300)]
        [InlineData(false, 1_100)]
        public async Task AReaderReservesRoomOnlyAtTheFrontOfItsSenderAndForOneBlock(bool earlierWaiting, int paymentsKb)
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            var priorSearch = TransactionData.FirstReadersSearchForTests;
            try
            {
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var sender = Funded();
                if (earlierWaiting)
                {
                    var early = Pay(sender, 0, Now - 30);
                    Assert.True(await PeerTakes(early));
                    TransactionData.FullCheckRefusalForTests = t => t.Hash == early.Hash ? "still waiting" : null;
                }
                var large = AVaultCreation(440, 10M, sender, earlierWaiting ? 1 : 0);
                // The shared pass can leave almost one 27,000-byte payment free. Choose a
                // second reader that fits its own part but cannot use that remainder.
                var small = AVaultCreation(160, 1M);
                Assert.InRange(PooledBytes(small), 28_000L, 125 * 1024L);
                var (ok, why) = await TransactionValidatorService.VerifyTX(large);
                Assert.True(ok, why);
                Pooled(large);
                MempoolEvictionUtility.NoteInserted(large);
                Assert.True(await PeerTakes(small));
                Assert.Equal(large.Hash, TransactionData.BestPaidReadsFirst(new() { small, large })[0].Hash);
                Crowd(110, paymentsKb); // Only the smaller reader fits the part.

                // Spend the first-place search time, so the ordinary price order decides.
                long clock = 0;
                TransactionData.ProposalMilliseconds = () => System.Threading.Interlocked.Read(ref clock);
                TransactionData.FirstReadersSearchForTests = () => System.Threading.Interlocked.Add(ref clock,
                    MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, MempoolSizeUtility.Lane.Rest) / 4);
                var readers = new List<string>(); // in the order of their full checks
                TransactionData.FullCheckingForTests = t => { if (t.Hash == large.Hash || t.Hash == small.Hash) readers.Add(t.Hash); };
                var reserves = !earlierWaiting && paymentsKb < 1_100;

                var first = await Proposed();
                Assert.Contains(first, t => t.Hash == small.Hash);
                Assert.Equal(paymentsKb < 1_100, first.Any(t => t.Hash == large.Hash));
                Assert.Equal(reserves ? large.Hash : small.Hash, readers[0]);
                if (!reserves) return;
                await NextTip();
                readers.Clear();
                await Proposed(); // both still wait: the reservation was for one block
                Assert.Equal(new[] { small.Hash, large.Hash }, readers);
            }
            finally
            {
                TransactionData.FirstReadersSearchForTests = priorSearch;
                Globals.VbtcVaultTxSizeHeight = priorSize;
                RestoreLanes();
            }
        }

        /// <summary>
        /// A vault creation of about 256 KB at 1.2 times the smallest fee comes in every block, beside a full payments lane and 40
        /// token transfers that wait: one larger than a quarter of the rest lane's part takes the first place only in blocks
        /// of even height, so the lane's others keep half their part in every block, and the transfers are in within two blocks.
        /// </summary>
        [Fact]
        public async Task ALargeReaderEveryBlock_LeavesTheRestLanesOthersTheirPart()
        {
            var priorSize = Globals.VbtcVaultTxSizeHeight;
            try
            {
                ClockStandsStill();
                await Start();
                Globals.VbtcVaultTxSizeHeight = 1;
                var token = TokenUid(9);
                Token(token);
                var transfers = new List<Transaction>();
                for (var i = 0; i < 40; i++) { var t = Transfer(Holder(token), token, AKey().Address, Now - 100 + i); Assert.True(await PeerTakes(t)); transfers.Add(t); }
                var vaultsTaken = 0;
                var proposal = await BlocksUntilIn(transfers, 2, () =>
                {
                    var vault = AVaultCreation(560, 1.2M);
                    if (PeerTakes(vault).GetAwaiter().GetResult()) vaultsTaken++;
                    Crowd(0, 1_100);
                    for (var i = 0; i < 400; i++) { var small = Pay(Funded(), 0, Now - 200); Pooled(small); MempoolEvictionUtility.NoteInserted(small); }
                    MempoolEvictionUtility.InvalidateAdmissionStats();
                });
                Assert.True(vaultsTaken > 0);
                Assert.InRange(proposal, 1, 2);
            }
            finally { Globals.VbtcVaultTxSizeHeight = priorSize; RestoreLanes(); }
        }

        /// <summary>
        /// A hundred token transfers carrying packed text at twice the smallest fee, each a full check of 40 ms, whose senders the
        /// token's owner has banned since, come in every block beside 20 honest transfers of another token: the proposal sees the ban
        /// before any full check of them, so the honest transfers are in the first block.
        /// </summary>
        [Fact]
        public Task BannedReadersAtTheFirstPlace_TakeNoFullCheck_AndTheHonestGoIn() =>
            ReadersAheadOfHonestRows(banned: true);

        [Fact]
        public Task RefusedReadersAtTheFirstPlace_TakeOneCheckAProposal_AndTheHonestGoIn() =>
            ReadersAheadOfHonestRows(banned: false);

        private async Task ReadersAheadOfHonestRows(bool banned)
        {
            try
            {
                await Start();
                var (token, bad) = (TokenUid(7), TokenUid(8));
                Token(token);
                Token(bad);
                var honest = new List<Transaction>();
                for (var i = 0; i < 20; i++) { var t = Transfer(Holder(token), token, AKey().Address, Now - 100 + i); Assert.True(await PeerTakes(t)); honest.Add(t); }
                var slow = new List<Transaction>();
                for (var i = 0; i < 100; i++)
                {
                    var from = Holder(bad);
                    var to = AKey().Address;
                    var call = JObject.FromObject(new { Function = "TokenTransfer()", ContractUID = bad, FromAddress = from.Address, ToAddress = to, Amount = 1M });
                    foreach (var (key, k) in new[] { "Data", "data", "DATA", "dATA" }.Select((x, k) => (x, k))) call[key] = NEW29_ContractCodeTests.Body(new string('#', 60_000 + i * 4 + k));
                    var tx = SignAtFee(new Transaction { FromAddress = from.Address, ToAddress = to, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.FTKN_TX, Data = call.ToString(Formatting.None) }, from, 2M);
                    Assert.True(await PeerTakes(tx), "a transfer carrying text is taken");
                    slow.Add(tx);
                }
                var hashes = slow.Select(t => t.Hash).ToHashSet();
                if (banned)
                {
                    var contract = SmartContractStateTrei.GetSmartContractState(bad)!;
                    contract.TokenDetails!.AddressBlackList = (contract.TokenDetails.AddressBlackList ?? new List<string>()).Concat(slow.Select(t => t.FromAddress)).ToList();
                    SmartContractStateTrei.UpdateSmartContract(contract);
                }
                else TransactionData.FullCheckRefusalForTests = t => hashes.Contains(t.Hash) ? "refused at the full check" : null;
                long clock = 0;
                var slowChecked = 0;
                TransactionData.ProposalMilliseconds = () => System.Threading.Interlocked.Read(ref clock);
                TransactionData.FullCheckingForTests = t => { if (hashes.Contains(t.Hash)) { System.Threading.Interlocked.Add(ref clock, 40); slowChecked++; } };

                var chosen = (await Proposed()).Select(t => t.Hash).ToHashSet();

                Assert.All(honest, t => Assert.Contains(t.Hash, chosen));
                Assert.False(chosen.Overlaps(hashes));
                if (banned)
                {
                    Assert.Equal(0, slowChecked);
                    Assert.All(slow, t => Assert.False(InPool(t)));
                }
                else Assert.True(slowChecked >= 1);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Twelve token transfers carrying contract code, each offering a high fee, whose senders the token's owner has banned
        /// since, beside a crowd of rows that read no code and a full payments lane filled up again before every proposal: each
        /// refused at the first place is marked and the place goes to the next, so an honest mint at fifty times the smallest fee
        /// is in the first block.
        /// </summary>
        [Fact]
        public async Task RefusedReadersOfferingAHighFee_DoNotKeepTheFirstPlaceFromAnHonestOne()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var bad = TokenUid(8);
                Token(bad);
                var refused = new List<Transaction>();
                for (var i = 0; i < 12; i++)
                {
                    var from = Holder(bad);
                    var to = AKey().Address;
                    var uid = NewContractUid();
                    var tx = SignAtFee(new Transaction { FromAddress = from.Address, ToAddress = to, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.FTKN_TX,
                        Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = bad, FromAddress = from.Address, ToAddress = to, Amount = 1M, Data = VbtcTestContracts.BuildContractData(uid, from.Address, null, name: "Plain") }) }, from, 500M);
                    Assert.True(await PeerTakes(tx), "a transfer carrying code is taken");
                    refused.Add(tx);
                }
                var contract = SmartContractStateTrei.GetSmartContractState(bad)!; // its owner bans their senders since
                contract.TokenDetails!.AddressBlackList = refused.Select(t => t.FromAddress).ToList();
                SmartContractStateTrei.UpdateSmartContract(contract);
                var mint = AMintAt(50M);
                Assert.True(await PeerTakes(mint));
                Assert.True(refused[0].Fee > mint.Fee);

                Assert.Equal(1, await BlocksUntilIn(new[] { mint }, 10, () => Crowd(270, 1_100)));
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Right after a restart two mints at 50 and 20 times the smallest fee wait, not counted, and one new mint at the smallest
        /// fee comes in every block, counted as it is admitted: the place goes by the fee, counted or not, so the two are in
        /// within two blocks.
        /// </summary>
        [Fact]
        public async Task AfterARestart_ACheapNewReaderEveryBlock_DoesNotKeepBetterPaidOnesOut()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var mints = new[] { AMintAt(50M), AMintAt(20M) };
                foreach (var m in mints) Assert.True(await PeerTakes(m));
                ContractAdmissionReads.Forget();
                CandidateFacts.ForgetAllForTests();
                Assert.InRange(await BlocksUntilIn(mints, 12, () =>
                {
                    Assert.True(PeerTakes(AMintAt(1M, Now - 5)).GetAwaiter().GetResult());
                    Crowd(270, 1_100);
                }), 1, 2);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Right after a restart, when this node has counted no row's reads: two mints at 50 and 20 times the smallest fee beside
        /// 270 KB of rows that read no code and a full payments lane, filled up again before every proposal, compete for the
        /// first place by their text's length, and both are in within two proposals.
        /// </summary>
        [Fact]
        public async Task AfterARestart_ReadersStillTakeTheFirstPlace()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var mints = new[] { AMintAt(50M), AMintAt(20M) };
                foreach (var m in mints) Assert.True(await PeerTakes(m));
                ContractAdmissionReads.Forget();
                CandidateFacts.ForgetAllForTests();
                Assert.InRange(await BlocksUntilIn(mints, 2, () => Crowd(270, 1_100)), 1, 2);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Each rule that keeps a reader from the first place: marked, its counted reads more than a quarter of the allowance, or
        /// its sender's refused reads a quarter of what this node reads for one. The reader at a hundred times the smallest fee is
        /// passed over, and the one at ten times takes the place: of the lane's rows it is checked first, before the barred one.
        /// </summary>
        [Theory]
        [InlineData("marked")]
        [InlineData("reads more than a quarter of the allowance")]
        [InlineData("its sender's refused reads")]
        public async Task AReaderThatMayNotTakeTheFirstPlace_IsPassedOver(string why)
        {
            try
            {
                ClockStandsStill();
                await Start();
                var (barred, next) = (AMintAt(100M), AMintAt(10M));
                foreach (var m in new[] { barred, next }) Assert.True(await PeerTakes(m));
                Crowd(270, 1_100);
                switch (why)
                {
                    case "marked": CandidateFacts.Of(TransactionData.GetPool().FindOne(x => x.Hash == barred.Hash)).WaitedAt = "an earlier tip"; break;
                    case "reads more than a quarter of the allowance": ContractAdmissionReads.NoteBlockUnits(barred.Hash, Globals.MaxBlockContractReadWork / 10 * 9 / 4 + 1, false); break;
                    default: ContractAdmissionReads.ChargeRefused(barred.FromAddress, ContractAdmissionReads.MostUnitsPerSender / 4); break;
                }

                var rest = new List<string>(); // the lane's rows, in the order of their full checks
                TransactionData.FullCheckingForTests = t => { if (t.TransactionType != TransactionType.TX) rest.Add(t.Hash); };

                var chosen = (await Proposed()).Select(t => t.Hash).ToList();

                Assert.Contains(next.Hash, chosen);
                Assert.Equal(next.Hash, rest[0]);
                Assert.NotEqual(barred.Hash, rest[1]); // the others come next: it has its turn in the readers' half, not the place
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// The search for the first place runs once a proposal, its time in the lane's: when it takes a quarter of the rest lane's
        /// time, the place is given no more in that proposal, and the mint has its turn behind the rows that read no code, in the
        /// readers' half.
        /// </summary>
        [Fact]
        public async Task TheSearchForTheFirstPlace_RunsOnceAProposal_InTheLanesTime()
        {
            try
            {
                await Start();
                var mint = AMintAt(50M);
                Assert.True(await PeerTakes(mint));
                Crowd(270, 1_100);
                long clock = 0;
                var searches = 0;
                TransactionData.ProposalMilliseconds = () => System.Threading.Interlocked.Read(ref clock);
                TransactionData.FirstReadersSearchForTests = () =>
                {
                    searches++;
                    System.Threading.Interlocked.Add(ref clock, MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, MempoolSizeUtility.Lane.Rest) / 4);
                };

                var rest = new List<string>(); // the lane's rows, in the order of their full checks
                TransactionData.FullCheckingForTests = t => { if (t.TransactionType != TransactionType.TX) rest.Add(t.Hash); };

                var chosen = (await Proposed()).Select(t => t.Hash).ToList();

                Assert.Equal(1, searches);
                Assert.NotEqual(mint.Hash, rest[0]);
                Assert.Contains(mint.Hash, chosen);
            }
            finally { TransactionData.FirstReadersSearchForTests = null; RestoreLanes(); }
        }

        /// <summary>
        /// A reader that reads nothing (a sale whose function does nothing, valid at the smallest fee) does not hold the first
        /// place: the place goes by the fee, and a mint at fifty times the smallest fee is proposed first.
        /// </summary>
        [Fact]
        public async Task AReaderThatReadsNothing_DoesNotHoldTheFirstPlace()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var by = Funded();
                var sale = Sign(new Transaction { FromAddress = by.Address, ToAddress = by.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_SALE,
                    Data = JsonConvert.SerializeObject(new { Function = "Nothing()" }) }, by, Now - 300);
                Assert.True(await PeerTakes(sale), "an empty sale is taken");
                Assert.True(CandidateFacts.Of(sale).MayReadCode);
                var minter = Funded();
                var uid = NewContractUid();
                var mint = SignAtFee(new Transaction { FromAddress = minter.Address, ToAddress = minter.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, minter.Address, null, name: "Plain"), MD5List = "NA" } }) }, minter, 50M, Now - 20);
                Assert.True(await PeerTakes(mint));
                Crowd(270, 1_100);

                var chosen = (await Proposed()).Select(t => t.Hash).ToList();

                Assert.Contains(mint.Hash, chosen);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// A reader at a hundred times the smallest fee that its full check refuses for now (it stays in the pool) takes the first
        /// place once: given a full check there and not taken, it is marked, and the place goes to the next best paid reader in
        /// the same proposal; it is not first again.
        /// </summary>
        [Fact]
        public async Task AReaderRefusedAtTheFirstPlace_IsMarked_AndThePlaceMovesOn()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var (refused, next) = (AMintAt(100M), AMintAt(10M));
                foreach (var m in new[] { refused, next }) Assert.True(await PeerTakes(m));
                TransactionData.FullCheckRefusalForTests = t => t.Hash == refused.Hash ? "refused for now" : null;

                Assert.Equal(1, await BlocksUntilIn(new[] { next }, 2, () => Crowd(270, 1_100))); // the place goes on to the next

                Assert.True(InPool(refused));
                Assert.NotNull(CandidateFacts.Of(TransactionData.GetPool().FindOne(x => x.Hash == refused.Hash)).WaitedAt);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// The first place keeps a sender's order: a mint at fifty times the smallest fee whose sender has an earlier payment
        /// waiting (refused for now here) is not taken before that payment; another sender's mint at ten times takes the place.
        /// </summary>
        [Fact]
        public async Task TheFirstPlace_KeepsASendersOrder()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var sender = Funded();
                var early = Pay(sender, 0, Now - 5, size: 20_000);
                Assert.True(await PeerTakes(early));
                string uid1 = NewContractUid(), uid2 = NewContractUid();
                var late = SignAtFee(new Transaction { FromAddress = sender.Address, ToAddress = sender.Address, Amount = 0.0M, Nonce = 1, TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid1, Data = VbtcTestContracts.BuildContractData(uid1, sender.Address, null, name: "Plain"), MD5List = "NA" } }) }, sender, 50M, Now - 4);
                var (ok, why) = await TransactionValidatorService.VerifyTX(late); // judged alone, its reads counted
                Assert.True(ok, why);
                Assert.NotNull(ContractAdmissionReads.BlockUnitsOf(late.Hash));
                Pooled(late);
                MempoolEvictionUtility.NoteInserted(late);
                var other = Funded();
                var others = SignAtFee(new Transaction { FromAddress = other.Address, ToAddress = other.Address, Amount = 0.0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid2, Data = VbtcTestContracts.BuildContractData(uid2, other.Address, null, name: "Plain"), MD5List = "NA" } }) }, other, 10M, Now - 3);
                Assert.True(await PeerTakes(others));
                Crowd(270, 1_100); // more than the rest lane's part: a reader comes in by the first place or in the readers' half
                TransactionData.FullCheckRefusalForTests = t => t.Hash == early.Hash ? "refused for now" : null; // the payment keeps waiting
                var lateChecked = CountFullChecks(t => t.Hash == late.Hash);

                var chosen = (await Proposed()).Select(t => t.Hash).ToList();

                Assert.Contains(others.Hash, chosen);
                Assert.DoesNotContain(late.Hash, chosen);
                Assert.Equal(0, lateChecked()); // offered neither at the first place nor in the half while its sender's payment waits
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// Right after a restart, when this node has counted no row's reads: 12 valid payments carrying heavy contract code, each
        /// paying about twenty times what a larger mint pays and reading about 9.96 million units (nearly a block's allowance),
        /// older than two larger mints. The first place goes by the fee, so a payment takes it, one a block; the pass also reads
        /// one or two more each block up to its reading limit (twice the allowance), and a payment counted since reads more than a
        /// quarter of the allowance and takes the place no more. So the mints wait by price for as long as payments that pay more
        /// are taken or counted: about 12 / 2, six proposals here.
        /// </summary>
        [Fact]
        public async Task AfterARestart_LargerMints_WaitBehindBetterPaidPayments_AtMostSixProposals()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var now = Now;
                for (var i = 0; i < 12; i++)
                {
                    var from = Funded();
                    var bodies = Enumerable.Range(0, 21).Select(_ => HeavyBody(NewContractUid(), from.Address, 1, 13, "\nvar x = = 1\n")); // each with a line that does not compile
                    var payment = Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = AKey().Address, Amount = (0.1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                        Data = Carrying(21, bodies),
                    }, from, now - 100 + i);
                    Assert.True(await PeerTakes(payment), "a payment carrying code is taken");
                }
                var mints = new[] { AMint(heavy: true, now - 20), AMint(heavy: true, now - 19) };
                foreach (var m in mints) Assert.True(await PeerTakes(m));
                ContractAdmissionReads.Forget(); // a node just restarted has counted none of their reads
                Assert.Null(ContractAdmissionReads.BlockUnitsOf(mints[0].Hash));

                Assert.InRange(await ProposalTheyAreIn(mints, 6), 1, 6);
            }
            finally { RestoreLanes(); }
        }

        /// <summary>
        /// From the read allowance's height a Recover(), a heartbeat and a validator registration carrying no contract code keep
        /// their place in the priority lane; one carrying code takes its turn with the rest lane's readers.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.RESERVE, false)]
        [InlineData(TransactionType.RESERVE, true)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, false)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, true)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER, false)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_REGISTER, true)]
        public async Task APriorityRow_KeepsItsLane_UnlessItCarriesContractCode(TransactionType type, bool carriesCode)
        {
            ContractReadRules();
            await Start();
            var code = carriesCode ? HeavyBody(NewContractUid(), AKey().Address, 1, 13) : null;
            var tx = type == TransactionType.RESERVE ? Recover(AReserve(), code: code) : AValidatorRow(type, code);
            Pooled(tx);
            MempoolEvictionUtility.NoteInserted(tx);
            var row = TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash);
            Assert.Equal(carriesCode, CandidateFacts.Of(row).MayReadCode);
            Assert.Equal(carriesCode ? MempoolSizeUtility.Lane.Rest : MempoolSizeUtility.Lane.Priority,
                new MempoolSizeUtility.BlockCut(new List<Transaction> { row }, Globals.LastBlock.Hash).LaneOf(row));
        }

        /// <summary>
        /// 24 reserves' Recover()s carrying contract code, older than the owner's plain Recover() and two larger mints. No node takes one in any more; those that
        /// wait from before take their turn with the rest lane's readers, by what they pay for their reads, and the owner's
        /// Recover() and the mints are in the first block.
        /// </summary>
        [Fact]
        public async Task RecoversCarryingContractCode_TakeTheirTurnWithTheReaders_AndTheOwnersRecoverAndTheMintsGoIn()
        {
            try
            {
                ClockStandsStill();
                ContractReadRules();
                await Start();
                var now = Now;
                var carrying = new List<Transaction>();
                for (var i = 0; i < 24; i++)
                {
                    var r = AReserve(10M);
                    var tx = Recover(r, signedAt: now, timestamp: now - 300 + i, code: HeavyBody(NewContractUid(), r.Address, 1, 13));
                    Assert.False(await PeerTakes(tx), "a Recover() carrying code is taken");
                    Pooled(tx);
                    MempoolEvictionUtility.NoteInserted(tx);
                    carrying.Add(tx);
                }
                var owners = Recover(AReserve());
                Assert.True(await PeerTakes(owners));
                var mints = new[] { AMint(heavy: true, now - 20), AMint(heavy: true, now - 19) };
                foreach (var m in mints) Assert.True(await PeerTakes(m));

                var block = await CraftAndRelay();

                var hashes = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.Contains(owners.Hash, hashes);
                Assert.All(mints, m => Assert.Contains(m.Hash, hashes));
            }
            finally { RestoreLanes(); }
        }
    }
}
