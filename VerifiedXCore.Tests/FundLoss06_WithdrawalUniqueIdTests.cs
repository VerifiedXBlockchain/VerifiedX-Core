using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Newtonsoft.Json.Linq;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Fund-loss audit item 6 (Globals.WithdrawalUniqueIdRulesHeight): a withdrawal REQUEST reusing a
    /// (requester, UniqueId, contract) key under which a request was already mined is refused, and the row store never
    /// overwrites a mined row with a later request's (it used to reset the old row's status and keep its Amount, so a
    /// dust request reopened a completed withdrawal at the old amount for cancel-refund or payout).
    /// </summary>
    [Collection("DbContextSequential")]
    public class FundLoss06_WithdrawalUniqueIdTests : IDisposable
    {
        private const long Gate = 1000;
        private const string BtcDest = "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorGate;
        private readonly (PrivateKey Key, string Pub, string Address) _holder;
        private readonly string _vault;

        public FundLoss06_WithdrawalUniqueIdTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fl06_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorGate = Globals.WithdrawalUniqueIdRulesHeight;
            Globals.WithdrawalUniqueIdRulesHeight = Gate;
            DbContext.Initialize();
            _holder = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _holder.Address, Balance = 1000M, Nonce = 0 });
            _vault = Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = _vault, ContractData = VbtcTestContracts.VaultContractData(_vault, "xMinter", BtcDest),
                MinterAddress = "xMinter", OwnerAddress = "xMinter", Nonce = 0,
            });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.WithdrawalUniqueIdRulesHeight = _priorGate;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private VBTCWithdrawalRequest MinedRow(string uniqueId, string txHash, decimal amount, long height, VBTCWithdrawalStatus status) => new VBTCWithdrawalRequest
        {
            RequestorAddress = _holder.Address, OriginalUniqueId = uniqueId, SmartContractUID = _vault, TransactionHash = txHash,
            Amount = amount, BTCDestination = BtcDest, FeeRate = 10, Timestamp = TimeUtil.GetTime(), RequestBlockHeight = height,
            Status = status, IsCompleted = status == VBTCWithdrawalStatus.Completed || status == VBTCWithdrawalStatus.Cancelled,
        };

        private Transaction Request(string uniqueId, decimal amount)
        {
            var tx = new Transaction
            {
                FromAddress = _holder.Address, ToAddress = _holder.Address, Amount = 0M, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = _vault, BTCAddress = BtcDest, Amount = amount, FeeRate = 10, UniqueId = uniqueId }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _holder.Key, _holder.Pub);
            return tx;
        }

        // ── Row store ─────────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void LaterRequestWithTheSameKey_OverwroteTheMinedRowBelowGate_IsItsOwnRowAtGate()
        {
            var uniqueId = Guid.NewGuid().ToString("N");

            // Below the gate: the released rule, which every node applied and a replay reproduces (the hole validation
            // closes at the gate). A completed 1.0 withdrawal is reopened by a 0.0001 request under the same key.
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "H1", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "H2", 0.0001M, Gate - 1, VBTCWithdrawalStatus.Requested), update: true));
            var reopened = VBTCWithdrawalRequest.GetByTransactionHash("H2", _vault);
            Assert.NotNull(reopened);
            Assert.Equal(VBTCWithdrawalStatus.Requested, reopened!.Status);
            Assert.Equal(1.0M, reopened.Amount); // the OLD amount, now Requested again: refundable and payable
            Assert.Null(VBTCWithdrawalRequest.GetByTransactionHash("H1", _vault)); // the Completed row (and its owner add-back) is gone

            // At the gate: the mined row stays as it is; the later request gets its own row.
            var uniqueId2 = Guid.NewGuid().ToString("N");
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId2, "H3", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId2, "H4", 0.0001M, Gate, VBTCWithdrawalStatus.Requested), update: true));
            var old = VBTCWithdrawalRequest.GetByTransactionHash("H3", _vault);
            var later = VBTCWithdrawalRequest.GetByTransactionHash("H4", _vault);
            Assert.NotNull(old);
            Assert.Equal(VBTCWithdrawalStatus.Completed, old!.Status);
            Assert.Equal(1.0M, old.Amount);
            Assert.NotNull(later);
            Assert.Equal(0.0001M, later!.Amount);
            Assert.Equal(VBTCWithdrawalStatus.Requested, later.Status);
        }

        [Fact]
        public void LocalPreRegistrationRow_IsStillUpgradedByItsMinedRecord_AtGate()
        {
            var uniqueId = Guid.NewGuid().ToString("N");
            var local = MinedRow(uniqueId, "", 0.5M, 0, VBTCWithdrawalStatus.Requested); // the API node's row: no hash yet
            Assert.True(VBTCWithdrawalRequest.Save(local));
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "H5", 0.5M, Gate, VBTCWithdrawalStatus.Requested), update: true));
            var rows = VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!.Query().Where(x => x.OriginalUniqueId == uniqueId).ToList();
            var row = Assert.Single(rows);
            Assert.Equal("H5", row.TransactionHash);
            Assert.Equal(Gate, row.RequestBlockHeight);
        }

        /// <summary>This node's note of a request (no hash yet) is refused under a key a mined request holds: a mined request is inserted on its own, a note is not.</summary>
        [Fact]
        public void LocalPreRegistration_UnderAKeyAMinedRequestHolds_IsRefused()
        {
            var uniqueId = Guid.NewGuid().ToString("N");
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "H9", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));
            Assert.False(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "", 0.5M, 0, VBTCWithdrawalStatus.Requested)));
            var row = Assert.Single(VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!.Query().Where(x => x.OriginalUniqueId == uniqueId).ToList());
            Assert.Equal("H9", row.TransactionHash);
        }

        [Fact]
        public void ReuseError_MinedKeyOnly()
        {
            var uniqueId = Guid.NewGuid().ToString("N");
            Assert.Null(VBTCWithdrawalRequest.UniqueIdReuseError(_holder.Address, uniqueId, _vault, "HNEW"));
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "", 0.5M, 0, VBTCWithdrawalStatus.Requested)));
            Assert.Null(VBTCWithdrawalRequest.UniqueIdReuseError(_holder.Address, uniqueId, _vault, "HNEW")); // pre-registration only
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "H6", 0.5M, Gate, VBTCWithdrawalStatus.Completed), update: true));
            Assert.Null(VBTCWithdrawalRequest.UniqueIdReuseError(_holder.Address, uniqueId, _vault, "H6"));    // the same request re-validated
            Assert.NotNull(VBTCWithdrawalRequest.UniqueIdReuseError(_holder.Address, uniqueId, _vault, "HNEW")); // a different request
            Assert.Null(VBTCWithdrawalRequest.UniqueIdReuseError(NewKey().Address, uniqueId, _vault, "HNEW"));   // another requester's key
            Assert.Null(VBTCWithdrawalRequest.UniqueIdReuseError(_holder.Address, uniqueId, "other:1", "HNEW")); // another contract
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ProposalChecksTheMinedKeyAtTheRuleHeightForEachVault(bool multi)
        {
            var uniqueId = Guid.NewGuid().ToString("N");
            var tx = Request(uniqueId, 0.0001M);
            if (multi)
            {
                var data = JObject.Parse(tx.Data);
                data["Function"] = VerifiedXCore.Bitcoin.Services.VBTCService.MultiWithdrawalFunction;
                data.Remove("ContractUID");
                data.Remove("Amount");
                data["Inputs"] = JArray.FromObject(new[] { new { SCUID = "other:1", Amount = 0.0001M }, new { SCUID = _vault, Amount = 0.0001M } });
                data["TotalAmount"] = 0.0002M;
                tx.Data = data.ToString(Formatting.None);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, _holder.Key, _holder.Pub);
            }
            Globals.LastBlock = new Block { Height = Gate - 1 };
            try
            {
                var check = new ProposalPrecheck(Gate);
                Assert.Null(check.DeadReason(tx));
                Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "mined", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));
                var reason = VBTCWithdrawalRequest.UniqueIdReuseError(_holder.Address, uniqueId, _vault, tx.Hash, Gate);
                Assert.Contains("cannot be reused", reason);
                Assert.Null(new ProposalPrecheck(Gate - 1).DeadReason(tx));
                Assert.Equal(reason, check.DeadReason(tx));
            }
            finally { CandidateFacts.Forget(tx.Hash); }
        }

        [Fact]
        public void AProposalChecksTheIndexOnce_AndAsksForAllVaultsOfEachRequestTogether()
        {
            Globals.LastBlock = new Block { Height = Gate - 1 };
            const string used = "used-on-the-last-vault";
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(used, "mined", 1M, Gate - 10, VBTCWithdrawalStatus.Completed)));
            var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_VBTCWithdrawalRequests, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS);
            DbContext.DB_VBTCWithdrawalRequests = db;
            var check = new ProposalPrecheck(Gate);
            var vaults = Enumerable.Range(1, VerifiedXCore.Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs - 1)
                .Select(i => "other:" + i).Append(_vault).ToArray();
            foreach (var id in new[] { "first", "second", used })
            {
                var tx = Request(id, 0.0001M);
                tx.Data = JsonConvert.SerializeObject(new
                {
                    Function = VerifiedXCore.Bitcoin.Services.VBTCService.MultiWithdrawalFunction,
                    Inputs = vaults.Select(uid => new { SCUID = uid, Amount = 0.0001M }),
                    TotalAmount = vaults.Length * 0.0001M, UniqueId = id, BTCAddress = BtcDest, FeeRate = 10
                });
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, _holder.Key, _holder.Pub);
                try
                {
                    counted.Clear();
                    var reason = check.DeadReason(tx);
                    if (id == used) Assert.Contains("mined", reason);
                    else Assert.Null(reason);
                    // Two index ends on the first request and one lookup per request.
                    Assert.Equal(id == "first" ? 3 : 1, counted.Plans.Count);
                }
                finally { CandidateFacts.Forget(tx.Hash); }
            }
        }

        // ── Consensus ─────────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task RequestReusingAMinedUniqueId_IsRefusedAtGate_NotBelow()
        {
            var uniqueId = Guid.NewGuid().ToString("N");
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "H7", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));

            Globals.LastBlock = new Block { Height = Gate - 2 };
            var (_, msgBelow) = await TransactionValidatorService.VerifyTX(Request(uniqueId, 0.0001M));
            Assert.DoesNotContain("cannot be reused", msgBelow);

            Globals.LastBlock = new Block { Height = Gate - 1 };
            var (ok, msg) = await TransactionValidatorService.VerifyTX(Request(uniqueId, 0.0001M));
            Assert.False(ok);
            Assert.Contains("cannot be reused", msg);
            Assert.Contains("H7", msg);

            var (_, fresh) = await TransactionValidatorService.VerifyTX(Request(Guid.NewGuid().ToString("N"), 0.0001M));
            Assert.DoesNotContain("cannot be reused", fresh);
        }

        /// <summary>
        /// From DataDatesAsTextHeight a date-shaped UniqueId is read as the text it is. Read as a date it was turned into this
        /// node's local time and back into text, so the same request was a reuse in one time zone and not in another.
        /// </summary>
        [Fact]
        public async Task FromTheDatesHeight_ADateShapedUniqueId_IsJudgedAsTheTextItIs()
        {
            const string dated = "2026-11-18T12:00:00+00:00";
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(dated, "HD", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));
            var prior = Globals.DataDatesAsTextHeight;
            try
            {
                Globals.LastBlock = new Block { Height = Gate + 9 }; // judged for Gate + 10

                Globals.DataDatesAsTextHeight = Gate + 10;
                var (ok, msg) = await TransactionValidatorService.VerifyTX(Request(dated, 0.0001M));
                Assert.False(ok);
                Assert.Contains("cannot be reused", msg); // the very text of the mined key: a reuse, in every time zone
                Assert.Equal(dated, ConsensusData.ParseObjectNoDates("{\"UniqueId\":\"" + dated + "\"}", Gate + 10)["UniqueId"]!.ToObject<string>());

                // Below the height it was read as a date in this node's time zone, and so was other text than the key.
                Globals.DataDatesAsTextHeight = Gate + 11;
                var (_, below) = await TransactionValidatorService.VerifyTX(Request(dated, 0.0001M));
                Assert.DoesNotContain("cannot be reused", below);
                Assert.NotEqual(dated, ConsensusData.ParseObjectNoDates("{\"UniqueId\":\"" + dated + "\"}", Gate + 10)["UniqueId"]!.ToObject<string>());
            }
            finally { Globals.DataDatesAsTextHeight = prior; }
        }

        /// <summary>A withdrawal row rebuilt from the chain keeps a date-shaped UniqueId as the text the apply stored, from the height.</summary>
        [Fact]
        public void ARebuiltRequestRow_KeepsADateShapedUniqueIdAsTheApplyStoresIt()
        {
            const string dated = "2026-11-18T12:00:00+00:00";
            var prior = Globals.DataDatesAsTextHeight;
            try
            {
                Globals.DataDatesAsTextHeight = Gate;
                var tx = Request(dated, 0.0001M);
                tx.Height = Gate;
                Assert.True(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.TryBuildRequestRows(tx, out var rows));
                Assert.Equal(dated, Assert.Single(rows!).OriginalUniqueId);

                Assert.True(VBTCWithdrawalRequest.Save(rows![0]));
                Assert.NotNull(VBTCWithdrawalRequest.UniqueIdReuseError(_holder.Address, dated, _vault, "HNEW")); // found under its text

                tx.Height = Gate - 1; // below: read as a date in this node's time zone, as the apply read it then
                Assert.True(VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.TryBuildRequestRows(tx, out var below));
                Assert.NotEqual(dated, Assert.Single(below!).OriginalUniqueId);
            }
            finally { Globals.DataDatesAsTextHeight = prior; }
        }

        /// <summary>
        /// The reader from DataDatesAsTextHeight refuses and accepts what JObject.Parse does: text after the object throws, a
        /// trailing comment does not. Only dates differ.
        /// </summary>
        [Theory]
        [InlineData("{\"a\":1} junk", false)]
        [InlineData("{\"a\":1} {\"b\":2}", false)]
        [InlineData("{\"a\":1} /* note */", true)]
        [InlineData("{\"a\":1}", true)]
        public void TheDatesReader_RefusesWhatJObjectParseRefuses(string data, bool accepted)
        {
            static bool Reads(Func<JObject> read) { try { read(); return true; } catch (JsonReaderException) { return false; } }
            Assert.Equal(accepted, Reads(() => JObject.Parse(data)));
            var prior = Globals.DataDatesAsTextHeight;
            try
            {
                Globals.DataDatesAsTextHeight = 0; // the reader with dates kept as text
                Assert.Equal(accepted, Reads(() => ConsensusData.ParseObjectNoDates(data, 1)));
            }
            finally { Globals.DataDatesAsTextHeight = prior; }
        }

        /// <summary>
        /// The store trims a row's text when it keeps it, and the reuse check looked the UniqueId up as given: a padded
        /// UniqueId passed it and was filed under the unpadded key, so one requester could gather many rows under one key.
        /// From Globals.WithdrawalUniqueIdUnpaddedHeight a UniqueId with spaces at either end is refused, at admission and
        /// in a block.
        /// </summary>
        [Fact]
        public async Task FromTheUnpaddedHeight_AUniqueIdWithSpacesAtAnEnd_IsRefused_AtAdmissionAndInABlock()
        {
            var uniqueId = Guid.NewGuid().ToString("N");
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "HP", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));
            var prior = Globals.WithdrawalUniqueIdUnpaddedHeight;
            try
            {
                Globals.WithdrawalUniqueIdUnpaddedHeight = Gate + 10;
                // Below the height a padded UniqueId passes the reuse check, though the store keeps it as the mined key.
                var (_, below) = await TransactionValidatorService.VerifyTX(Request(" " + uniqueId, 0.0001M), blockVerify: true, blockHeight: Gate + 9);
                Assert.DoesNotContain("cannot be reused", below);
                Assert.DoesNotContain("no spaces at either end", below);

                foreach (var padded in new[] { " " + uniqueId, uniqueId + " ", "  " + uniqueId + "  " })
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(Request(padded, 0.0001M), blockVerify: true, blockHeight: Gate + 10);
                    Assert.False(ok);
                    Assert.Contains("no spaces at either end", why);
                }
                Globals.LastBlock = new Block { Height = Gate + 9 };                       // admission, for the block at the height
                var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(Request(uniqueId + " ", 0.0001M));
                Assert.False(admitted);
                Assert.Contains("no spaces at either end", admittedWhy);
                var (_, fresh) = await TransactionValidatorService.VerifyTX(Request("a b " + Guid.NewGuid().ToString("N"), 0.0001M));
                Assert.DoesNotContain("no spaces at either end", fresh);                // a space inside is the request's own
            }
            finally { Globals.WithdrawalUniqueIdUnpaddedHeight = prior; }
        }

        [Fact]
        public async Task BlockPath_JudgesAtTheBlocksHeight()
        {
            var uniqueId = Guid.NewGuid().ToString("N");
            Assert.True(VBTCWithdrawalRequest.Save(MinedRow(uniqueId, "H8", 1.0M, Gate - 10, VBTCWithdrawalStatus.Completed)));
            Globals.LastBlock = new Block { Height = Gate + 5000 };
            var (_, historical) = await TransactionValidatorService.VerifyTX(Request(uniqueId, 0.0001M), blockDownloads: true, blockVerify: true, blockHeight: Gate - 1);
            Assert.DoesNotContain("cannot be reused", historical);

            Globals.LastBlock = new Block { Height = 10 };
            var (ok, atGate) = await TransactionValidatorService.VerifyTX(Request(uniqueId, 0.0001M), blockVerify: true, blockHeight: Gate);
            Assert.False(ok);
            Assert.Contains("cannot be reused", atGate);
        }
    }
}
