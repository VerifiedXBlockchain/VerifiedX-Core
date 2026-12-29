using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        [Fact]
        public async Task OnlyCallsThatNeedAnExistingContractAreRefusedWhenItIsMissing()
        {
            var prior = SmartContractStateTrei.HeaderReadForTests;
            var priorHeight = Globals.SaleCompleteContractRulesHeight;
            try
            {
                await Start();
                Globals.SaleCompleteContractRulesHeight = Tip + 1;
                var precheck = new ProposalPrecheck(Tip + 1);
                var from = Funded();
                var uid = TokenUid(799);
                var reads = 0;
                SmartContractStateTrei.HeaderReadForTests = key => { if (key == uid) reads++; };
                Transaction Call(string function, TransactionType type)
                {
                    var call = new { Function = function, ContractUID = uid };
                    return Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = from.Address, TransactionType = type,
                        Data = type == TransactionType.NFT_SALE ? JsonConvert.SerializeObject(call) : JsonConvert.SerializeObject(new[] { call })
                    }, from);
                }
                foreach (var function in new[] { "Transfer()", "Update()", "Burn()", "Evolve()", "Devolve()", "ChangeEvolveStateSpecific()" })
                    Assert.Equal("SC does not exist.", precheck.DeadReason(Call(function, TransactionType.NFT_TX)));
                foreach (var function in new[] { "Sale_Cancel()", "Sale_Start()", "M_Sale_Start()", "Sale_Complete()", "M_Sale_Complete()" })
                    Assert.Equal("SC does not exist.", precheck.DeadReason(Call(function, TransactionType.NFT_SALE)));
                Assert.Equal(1, reads); // All eleven calls share the proposal reference.
                Assert.Null(precheck.DeadReason(Call("Mint()", TransactionType.NFT_MINT)));
                Assert.Equal(2, reads); // Creation checks the contract header separately.
                Assert.Null(precheck.DeadReason(Call("TokenMint()", TransactionType.FTKN_TX)));
                Assert.Equal(2, reads);
                Assert.Null(precheck.DeadReason(AMintAt(1M)));
                Assert.Null(precheck.DeadReason(AVaultCreation(1)));

                Globals.SaleCompleteContractRulesHeight = Tip + 2;
                var earlier = new ProposalPrecheck(Tip + 1);
                foreach (var function in new[] { "Evolve()", "Devolve()" })
                    Assert.Null(earlier.DeadReason(Call(function, TransactionType.NFT_TX)));
                foreach (var function in new[] { "Sale_Complete()", "M_Sale_Complete()" })
                    Assert.Null(earlier.DeadReason(Call(function, TransactionType.NFT_SALE)));
                Assert.Equal("SC does not exist.", earlier.DeadReason(Call("Sale_Start()", TransactionType.NFT_SALE)));
                Assert.Equal("SC does not exist.", earlier.DeadReason(Call("ChangeEvolveStateSpecific()", TransactionType.NFT_TX)));
            }
            finally
            {
                Globals.SaleCompleteContractRulesHeight = priorHeight;
                SmartContractStateTrei.HeaderReadForTests = prior;
                RestoreLanes();
            }
        }

        // Each row passes on its original state. A different sender keeps a valid call of the same kind.
        [Theory]
        [InlineData("TokenBurn()")]
        [InlineData("TokenTransfer()")]
        [InlineData("TokenPause()")]
        [InlineData("TokenContractOwnerChange()")]
        [InlineData("TokenBanAddress()")]
        [InlineData("TokenMint()")]
        [InlineData("TokenVoteTopicCreate()")]
        [InlineData("TokenVoteTopicCast()")]
        [InlineData("Transfer()")]
        public async Task AChangedContract_LeavesOnlyTheLiveCallForItsFullCheck(string function)
        {
            try
            {
                await Start();
                ClockStandsStill();
                var rows = new List<Transaction>();
                var height = Tip + 1;
                var before = new ProposalPrecheck(height);
                const int waiting = 12;
                for (var i = 0; i <= waiting; i++)
                {
                    var uid = TokenUid(300 + i);
                    var from = Holder(uid);
                    var other = AKey().Address;
                    var to = function is "TokenTransfer()" or "TokenContractOwnerChange()" or "Transfer()" ? other : "Token_Base";
                    var nft = function == "Transfer()";
                    string data;
                    if (nft)
                    {
                        var code = VbtcTestContracts.BuildContractData(uid, from.Address, null, name: "Plain");
                        SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                        {
                            SmartContractUID = uid, OwnerAddress = from.Address, MinterAddress = from.Address, ContractData = code
                        });
                        data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, ToAddress = to, Data = code, MD5List = "NA" } });
                    }
                    else
                    {
                        Token(uid);
                        var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                        var token = contract.TokenDetails!;
                        token.ContractOwner = from.Address;
                        token.TokenBurnable = token.TokenVoting = true;
                        if (function == "TokenVoteTopicCast()")
                            token.TokenTopicList = new() { new() { SmartContractUID = uid, TopicUID = uid, MinimumVoteRequirement = 5 } };
                        SmartContractStateTrei.UpdateSmartContract(contract);
                        data = JsonConvert.SerializeObject(new
                        {
                            Function = function, ContractUID = uid, FromAddress = from.Address, ToAddress = to, Amount = 1M, BanAddress = other, TopicUID = uid, VoteType = 1
                        });
                    }
                    var tx = Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = to, Amount = 0.0M,
                        TransactionType = nft ? TransactionType.NFT_TX : function == "TokenBurn()" ? TransactionType.FTKN_BURN : TransactionType.FTKN_TX,
                        Data = data
                    }, from, Now - waiting + i);
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                    Assert.Null(before.DeadReason(tx));
                    Pooled(tx);
                    rows.Add(tx);
                    if (i == waiting) break;

                    if (function is "TokenBurn()" or "TokenVoteTopicCast()")
                    {
                        var account = StateData.GetSpecificAccountStateTrei(from.Address)!;
                        account.TokenAccounts!.Single().Balance = 0.5M;
                        StateData.GetAccountStateTrei().UpdateSafe(account);
                    }
                    else
                    {
                        var contract = SmartContractStateTrei.GetSmartContractState(uid)!;
                        if (nft) contract.OwnerAddress = other;
                        else if (function == "TokenTransfer()") contract.TokenDetails!.AddressBlackList = new() { from.Address };
                        else contract.TokenDetails!.ContractOwner = other;
                        SmartContractStateTrei.UpdateSmartContract(contract);
                    }
                }
                await OnlyLiveCallChecked(rows);
            }
            finally { RestoreLanes(); }
        }

        [Theory]
        [InlineData(1, false, false)]
        [InlineData(1, true, false)]
        [InlineData(VBTCService.MaxMultiTransferInputs, false, false)]
        [InlineData(VBTCService.MaxMultiTransferInputs, true, false)]
        [InlineData(1, false, true)]
        [InlineData(1, true, true)]
        public async Task AHolderWhoseBalanceChanged_LeavesTheNextHoldersCallForTheFullCheck(int inputs, bool moved, bool bridge)
        {
            var prior = (Globals.V2TransferMultiHeight, Globals.VaultLedgerHeight);
            try
            {
                await Start();
                ClockStandsStill();
                Globals.V2TransferMultiHeight = 1;
                Globals.VaultLedgerHeight = moved ? 1 : long.MaxValue;
                var vaults = Enumerable.Range(0, inputs).Select(i => TokenUid(500 + i)).ToList();
                var holders = Enumerable.Range(0, 13).Select(_ => Funded()).ToList();
                var owner = AKey().Address;
                foreach (var uid in vaults)
                    SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                    {
                        SmartContractUID = uid, OwnerAddress = owner, ContractData = VbtcTestContracts.VbtcV2ContractData,
                        SCStateTreiTokenizationTXes = holders.Select(h => new SmartContractStateTreiTokenizationTX
                            { FromAddress = "+", ToAddress = h.Address, Amount = 0.001M }).ToList()
                    });

                var rows = new List<Transaction>();
                var live = new ProposalPrecheck(Tip + 1);
                foreach (var holder in holders)
                {
                    var to = bridge ? holder.Address : AKey().Address;
                    var data = bridge
                        ? JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = vaults[0], LockId = Guid.NewGuid().ToString("N"),
                            Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x" + new string('1', 40) })
                        : inputs == 1
                            ? JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vaults[0], FromAddress = holder.Address, ToAddress = to, Amount = 0.001M })
                            : VBTCService.BuildMultiTransferTxData(holder.Address, to, inputs * 0.001M,
                                vaults.Select(uid => new VBTCV2MultiTransferInput { SCUID = uid, Amount = 0.001M }).ToList());
                    var tx = Sign(new Transaction
                    {
                        FromAddress = holder.Address, ToAddress = to, Amount = 0.0M, Data = data,
                        TransactionType = bridge ? TransactionType.VBTC_V2_BRIDGE_LOCK : TransactionType.VBTC_V2_TRANSFER
                    }, holder, Now - holders.Count + rows.Count);
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                    Assert.Null(live.DeadReason(tx));
                    Pooled(tx);
                    CandidateFacts.Note(tx);
                    rows.Add(tx);
                }
                var last = SmartContractStateTrei.GetSmartContractState(vaults[^1])!;
                foreach (var holder in holders.Take(holders.Count - 1))
                    last.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = holder.Address, ToAddress = "-", Amount = -0.001M });
                SmartContractStateTrei.UpdateSmartContract(last);
                if (moved) Assert.Equal(inputs, VaultLedgerStore.MoveAll(Tip));

                var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI);
                DbContext.DB_SmartContractStateTrei = db;
                var quick = new ProposalPrecheck(Tip + 1, rows);
                foreach (var tx in rows) Assert.Equal(tx == rows[^1], quick.DeadReason(tx) == null);
                // Both collections live in the same database. Each vault needs one header and,
                // before the move, one ledger. Afterward each holder has its own indexed lookup.
                Assert.Equal(inputs * (moved ? 1 : 2), counted.Plans.Count(x => x.StartsWith(DbContext.RSRV_SCSTATE_TREI + ":", StringComparison.Ordinal)));
                Assert.Equal(moved ? inputs * holders.Count : 0, counted.Plans.Count(x => x.StartsWith(VaultLedgerStore.CollectionName + ":", StringComparison.Ordinal)));
                Assert.Equal(inputs * (moved ? 1 + holders.Count : 2), counted.Plans.Count);
                Assert.Equal(0, counted.WithCode(DbContext.RSRV_SCSTATE_TREI));
                await OnlyLiveCallChecked(rows);
            }
            finally
            {
                (Globals.V2TransferMultiHeight, Globals.VaultLedgerHeight) = prior;
                RestoreLanes();
            }
        }

        [Fact]
        public async Task AnEmbeddedLedgerAtARuleHeight_LeavesDeferredFactsUnread()
        {
            var prior = (Globals.ContractTextReadCountHeight, Globals.VaultLedgerHeight, CandidateFacts.ReadingForTests);
            try
            {
                await Start();
                Globals.VaultLedgerHeight = long.MaxValue;
                Globals.ContractTextReadCountHeight = Tip + 1;
                CandidateFacts.ReadRuleHeights();
                var uid = TokenUid(801);
                var holders = Enumerable.Range(0, 4).Select(_ => Funded()).ToList();
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, OwnerAddress = AKey().Address, ContractData = VbtcTestContracts.VbtcV2ContractData,
                    SCStateTreiTokenizationTXes = holders.Select(h => new SmartContractStateTreiTokenizationTX
                        { FromAddress = "+", ToAddress = h.Address, Amount = 0.002M }).ToList()
                });
                var rows = holders.Select(h => VbtcShield(h, uid, 0.002M, Tip + 1)).ToList();
                var tip = Globals.LastBlock;
                try
                {
                    Globals.LastBlock = new Block { Height = tip.Height - 1, Hash = "before the rule" };
                    foreach (var tx in rows) { Pooled(tx); CandidateFacts.Note(tx); }
                }
                finally { Globals.LastBlock = tip; }

                // One read uses all the preparation time. Only that holder can be checked.
                var reads = new List<string>();
                CandidateFacts.ReadingForTests = tx => reads.Add(tx.Hash);
                TransactionData.ProposalMilliseconds = () => (long)reads.Count * MempoolSizeUtility.FactsReadMsPerProposal;
                var chosen = await Proposed();
                var first = Assert.Single(reads);
                Assert.Equal(first, Assert.Single(chosen).Hash);
                Assert.All(rows.Where(tx => tx.Hash != first), tx => Assert.True(InPool(tx)));
            }
            finally
            {
                (Globals.ContractTextReadCountHeight, Globals.VaultLedgerHeight, CandidateFacts.ReadingForTests) = prior;
                CandidateFacts.ReadRuleHeights();
                RestoreLanes();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ShieldsFromDifferentHolders_UseTheBalanceOfEachHolder(bool moved)
        {
            var prior = Globals.VaultLedgerHeight;
            try
            {
                await Start();
                ClockStandsStill();
                Globals.VaultLedgerHeight = moved ? 1 : long.MaxValue;
                var uid = TokenUid(800);
                var holders = Enumerable.Range(0, 13).Select(_ => Funded()).ToList();
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, OwnerAddress = AKey().Address, ContractData = VbtcTestContracts.VbtcV2ContractData,
                    SCStateTreiTokenizationTXes = holders.Select(h => new SmartContractStateTreiTokenizationTX
                        { FromAddress = "+", ToAddress = h.Address, Amount = 0.002M }).ToList()
                });
                var rows = holders.Select(h => VbtcShield(h, uid, 0.002M, Tip + 1)).ToList();
                var before = new ProposalPrecheck(Tip + 1, rows);
                foreach (var tx in rows)
                {
                    CandidateFacts.Note(tx);
                    Pooled(tx);
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1);
                    Assert.True(ok, why);
                    Assert.Null(before.DeadReason(tx));
                }
                var vault = SmartContractStateTrei.GetSmartContractState(uid)!;
                foreach (var holder in holders.Take(holders.Count - 1))
                    vault.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = holder.Address, ToAddress = "-", Amount = -0.002M });
                SmartContractStateTrei.UpdateSmartContract(vault);
                if (moved) Assert.Equal(1, VaultLedgerStore.MoveAll(Tip));
                await OnlyLiveCallChecked(rows);
            }
            finally
            {
                Globals.VaultLedgerHeight = prior;
                RestoreLanes();
            }
        }

        private static Transaction VbtcShield(Key signer, string vault, decimal amount, long judgedAt)
        {
            var sats = (ulong)(amount * 100_000_000M);
            var blinding = VerifiedXCore.Privacy.PrivacyField.RandomCanonical();
            var commitment = new byte[VerifiedXCore.Privacy.PlonkNative.G1CompressedSize];
            VerifiedXCore.Privacy.PlonkNative.pedersen_commit(sats, blinding, commitment);
            var payload = new VerifiedXCore.Models.Privacy.PrivateTxPayload
            {
                Version = 1, Kind = "shield", Asset = "VBTC:" + vault, VbtcContractUid = vault, VbtcTransparentAmount = amount, TransparentInput = signer.Address,
                Outs = { new VerifiedXCore.Models.Privacy.PrivateShieldedOutput { Index = 0, CommitmentB64 = System.Convert.ToBase64String(commitment), NoteHashB64 = System.Convert.ToBase64String(VerifiedXCore.Privacy.PoseidonV1.NoteHash(sats, blinding)) } },
            };
            var tx = new Transaction
            {
                FromAddress = signer.Address, ToAddress = VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress, Amount = VerifiedXCore.Services.LedgerIntegrityRules.AsWrittenInABlock(0M), Fee = VerifiedXCore.Services.LedgerIntegrityRules.AsWrittenInABlock(0.00001M), Nonce = 0,
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_SHIELD, Data = VerifiedXCore.Privacy.PrivateTxPayloadCodec.SerializeToJson(payload),
            };
            tx.BuildPrivate(judgedAt);
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, signer.Priv, signer.Pub);
            return tx;
        }

        private static async Task OnlyLiveCallChecked(List<Transaction> rows, Transaction? live = null)
        {
            var check = new ProposalPrecheck(Tip + 1, rows);
            live ??= rows[^1];
            foreach (var tx in rows)
            {
                var (valid, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1);
                Assert.True(valid == (tx == live), $"{tx.Hash} valid {valid} {why}");
                Assert.Equal(valid, check.DeadReason(tx) == null);
            }
            var checkedRows = new List<string>();
            TransactionData.FullCheckingForTests = tx => checkedRows.Add(tx.Hash);
            var chosen = await Proposed();
            Assert.Equal(new[] { live.Hash }, checkedRows);
            Assert.Contains(chosen, t => t.Hash == live.Hash);
            Assert.All(rows.Where(tx => tx != live), tx => Assert.False(InPool(tx)));
        }
    }
}
