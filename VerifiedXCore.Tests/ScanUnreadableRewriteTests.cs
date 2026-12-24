using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The audit replay scan and the fund-loss history scan judge a contract call the payload reader cannot read (a
    /// non-text MD5List) as a violation: the reader sees no rewrite there while the dispatcher still runs it, so a vault
    /// rewrite carried that way passed both scans. A readable rewrite that resends the code is still clean.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ScanUnreadableRewriteTests : IDisposable
    {
        private const string Owner = "xScanOwner000000000000000000000001";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public ScanUnreadableRewriteTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"scan_unreadable_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = "scan:v2", ContractData = VbtcTestContracts.VbtcV2ContractData });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Transaction Call(TransactionType type, string function, string uid, string body, object md5List) => new()
        {
            TransactionType = type, FromAddress = Owner, ToAddress = Owner, Hash = Guid.NewGuid().ToString("N"),
            Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = md5List } }),
        };

        [Fact]
        public void ReplayScan_FlagsAnUnreadableVaultRewrite()
        {
            var hits = AuditReplayScanService.CheckTransaction(Call(TransactionType.TKNZ_TX, "Transfer()", "scan:v2", "replaced code", new[] { "x" }), 5);
            Assert.Contains(hits, h => h.Rule == "contract call unreadable");
        }

        [Fact]
        public void ReplayScan_PassesAReadableTransferThatResendsTheCode()
        {
            var hits = AuditReplayScanService.CheckTransaction(Call(TransactionType.TKNZ_TX, "Transfer()", "scan:v2", VbtcTestContracts.VbtcV2ContractData, "NA"), 5);
            Assert.DoesNotContain(hits, h => h.Rule == "contract call unreadable" || h.Rule.StartsWith("NEW-26"));
        }

        /// <summary>Both scans tell what a contract is to the chain: one whose read counts more than this node's own reads may is still a vault.</summary>
        [Fact]
        public void BothScans_ReadAVaultAsTheChainDoes_NotAsThisNodesOwnReads()
        {
            const string uid = "0123456789abcdef0123456789abcdef:1736000009";
            var body = ContractOwnReadsTests.OverTheReadLimits(VbtcTestContracts.VaultContractData(uid, Owner, "bc1qscanvault0000000000000000000000000000000"));
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = Owner, OwnerAddress = Owner });
            Assert.False(VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid))); // to its own reads

            var transfer = new Transaction
            {
                TransactionType = TransactionType.VBTC_V2_TRANSFER, FromAddress = Owner, ToAddress = Owner, Hash = Guid.NewGuid().ToString("N"),
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = Owner, ToAddress = Owner, Amount = 0.1M }),
            };
            Assert.DoesNotContain(AuditReplayScanService.CheckTransaction(transfer, 5), h => h.Rule.StartsWith("VX-01 contract-type"));
            var mint = Call(TransactionType.NFT_MINT, "Mint()", uid, body, "NA");
            var result = FundLossHistoryScanService.Scan(new List<Block> { new() { Height = 1, Transactions = new List<Transaction> { mint } } });
            Assert.Equal(1, result.Counters.GetValueOrDefault("creations.vault"));
        }

        /// <summary>So does what the replay scan asks of a whole block: two creations of such vaults with one deposit address are told.</summary>
        [Fact]
        public void ReplayScan_TellsTwoVaultsOfOneAddressInABlock_HoweverMuchTheirCodeCounts()
        {
            var (priorRule, priorTip) = (Globals.PathAuditRulesHeight, Globals.LastBlock);
            var address = new NBitcoin.Key().PubKey.GetAddress(NBitcoin.ScriptPubKeyType.Segwit, VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.ConsensusNetwork).ToString();
            Transaction Create(string uid) => Call(TransactionType.VBTC_V2_CONTRACT_CREATE, "Mint()", uid,
                ContractOwnReadsTests.OverTheReadLimits(VbtcTestContracts.VaultContractData(uid, Owner, address)), "NA");
            var block = new Block { Height = 1, Transactions = new List<Transaction> { Create("1123456789abcdef0123456789abcdef:1736000009"), Create("2123456789abcdef0123456789abcdef:1736000009") } };
            try
            {
                Globals.PathAuditRulesHeight = 1;
                BlockchainData.GetBlocks().Insert(block);
                Globals.LastBlock = block;
                Assert.Contains(AuditReplayScanService.ScanChain().Hits, h => h.Reason == LedgerIntegrityRules.SameDepositAddressInBlock);
            }
            finally { (Globals.PathAuditRulesHeight, Globals.LastBlock) = (priorRule, priorTip); }
        }

        /// <summary>A vault the chain watches is one, whatever a read of its code says now.</summary>
        [Fact]
        public void ReplayScan_TakesAWatchedVaultAsOne_WithoutReadingIt()
        {
            const string uid = "3123456789abcdef0123456789abcdef:1736000009";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = VbtcTestContracts.PlainNftContractData, MinterAddress = Owner, OwnerAddress = Owner });
            bool Told() => AuditReplayScanService.CheckTransaction(new Transaction
            {
                TransactionType = TransactionType.VBTC_V2_TRANSFER, FromAddress = Owner, ToAddress = Owner, Hash = Guid.NewGuid().ToString("N"),
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = Owner, ToAddress = Owner, Amount = 0.1M }),
            }, 5).Any(h => h.Rule.StartsWith("VX-01 contract-type"));
            Assert.True(Told());
            VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.SaveScript(new VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow
                { ScriptHex = uid[..32], SmartContractUID = uid, KeyUID = uid, Holders = new List<string>(), MinSigners = 1, CreatedAtVfxHeight = 1 });
            Assert.False(Told());
        }

        [Fact]
        public void HistoryScan_FlagsAnUnreadableRewriteOfAPlainNft()
        {
            var mint = Call(TransactionType.NFT_MINT, "Mint()", "plain:1", VbtcTestContracts.PlainNftContractData, "NA");
            var rewrite = Call(TransactionType.NFT_TX, "Transfer()", "plain:1", VbtcTestContracts.VbtcV2ContractData, new[] { "x" });
            var blocks = new List<Block>
            {
                new() { Height = 1, Transactions = new List<Transaction> { mint } },
                new() { Height = 2, Transactions = new List<Transaction> { rewrite } },
            };
            var result = FundLossHistoryScanService.Scan(blocks);
            Assert.Equal(1, result.Counters.GetValueOrDefault("rewrites.unreadable"));
            Assert.Contains(result.Hits, h => h.Item == "4/9 unreadable rewrite" && h.Height == 2);
        }

        [Fact]
        public void HistoryScan_TracksTheBodyAnUnreadableRewriteCarried()
        {
            var mint = Call(TransactionType.NFT_MINT, "Mint()", "plain:3", VbtcTestContracts.PlainNftContractData, "NA");
            var unreadable = Call(TransactionType.NFT_TX, "Transfer()", "plain:3", VbtcTestContracts.VbtcV2ContractData, new[] { "x" });
            var resend = Call(TransactionType.NFT_TX, "Transfer()", "plain:3", VbtcTestContracts.VbtcV2ContractData, "NA");
            var result = FundLossHistoryScanService.Scan(new List<Block>
            {
                new() { Height = 1, Transactions = new List<Transaction> { mint } },
                new() { Height = 2, Transactions = new List<Transaction> { unreadable } },
                new() { Height = 3, Transactions = new List<Transaction> { resend } },
            });
            // The vault code the unreadable rewrite carried is judged there, once; the readable resend matches the tracked body.
            Assert.Single(result.Hits, h => h.Item.StartsWith("4 rewrite adds TokenizationV2"));
            Assert.Contains(result.Hits, h => h.Item.StartsWith("4 rewrite adds TokenizationV2") && h.Height == 2);
            Assert.DoesNotContain(result.Hits, h => h.Height == 3);
        }

        [Fact]
        public void HistoryScan_ReportsARewriteAfterAnUnreadableBody()
        {
            var mint = Call(TransactionType.NFT_MINT, "Mint()", "plain:4", VbtcTestContracts.PlainNftContractData, "NA");
            var lost = new Transaction
            {
                TransactionType = TransactionType.NFT_TX, FromAddress = Owner, ToAddress = Owner, Hash = Guid.NewGuid().ToString("N"),
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = "plain:4", Data = new { Body = "not text" }, MD5List = "NA" } }),
            };
            var later = Call(TransactionType.NFT_TX, "Transfer()", "plain:4", VbtcTestContracts.PlainNftContractData, "NA");
            var result = FundLossHistoryScanService.Scan(new List<Block>
            {
                new() { Height = 1, Transactions = new List<Transaction> { mint } },
                new() { Height = 2, Transactions = new List<Transaction> { lost } },
                new() { Height = 3, Transactions = new List<Transaction> { later } },
            });
            Assert.Contains(result.Hits, h => h.Item == "4/9 unreadable rewrite" && h.Height == 2);
            Assert.Contains(result.Hits, h => h.Item.StartsWith("4/9 rewrite of a contract whose body") && h.Height == 3);
        }

        [Fact]
        public void HistoryScan_PassesAReadableTransferThatResendsTheBody()
        {
            var mint = Call(TransactionType.NFT_MINT, "Mint()", "plain:2", VbtcTestContracts.PlainNftContractData, "NA");
            var transfer = Call(TransactionType.NFT_TX, "Transfer()", "plain:2", VbtcTestContracts.PlainNftContractData, "NA");
            var result = FundLossHistoryScanService.Scan(new List<Block>
            {
                new() { Height = 1, Transactions = new List<Transaction> { mint } },
                new() { Height = 2, Transactions = new List<Transaction> { transfer } },
            });
            Assert.False(result.Counters.ContainsKey("rewrites.unreadable"));
            Assert.Empty(result.Hits);
        }
    }
}
