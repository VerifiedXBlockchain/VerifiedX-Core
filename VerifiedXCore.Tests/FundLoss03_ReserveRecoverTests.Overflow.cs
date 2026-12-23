using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A recovery address that holds so much of a token that the reserve's balance of it cannot be added without passing the
    /// largest amount (Globals.RecoveryOverflowStaysHeight): that token stays on the reserve and everything else moves.
    /// </summary>
    public partial class FundLoss03_ReserveRecoverTests
    {
        private const string Nft = "nft:1";
        private const string OwnedToken = "own:1";
        private const string Vault = "vault:1";

        /// <summary>
        /// The reserve holds 0.8 of "big:1", of which the recovery address holds the largest amount, and 5 of "a1:1" and "a2:1"; the
        /// recovery address holds 3 of "a2:1" too. The reserve owns an NFT and a token contract, and holds 0.01 vBTC of a vault someone else owns.
        /// </summary>
        private void HoldingTheLargestAmount()
        {
            var accounts = StateData.GetAccountStateTrei();
            var reserve = Row(_reserve);
            reserve.TokenAccounts = new List<TokenAccount> { Entry("big:1", 0.8M), Entry("a1:1", 5M), Entry("a2:1", 5M) };
            accounts.UpdateSafe(reserve);
            accounts.InsertSafe(new AccountStateTrei
            {
                Key = _recoveryAddress, Balance = 7M, Nonce = 0,
                TokenAccounts = new List<TokenAccount> { Entry("big:1", decimal.MaxValue), Entry("a2:1", 3M) },
            });
            var contracts = SmartContractStateTrei.GetSCST()!;
            contracts.InsertSafe(new SmartContractStateTrei { SmartContractUID = Nft, OwnerAddress = _reserve, ContractData = "x", Nonce = 0 });
            contracts.InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = OwnedToken, OwnerAddress = "someoneelse", ContractData = "x", Nonce = 0,
                TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = _reserve },
            });
            contracts.InsertSafe(new SmartContractStateTrei { SmartContractUID = Vault, OwnerAddress = "someoneelse", ContractData = "x", Nonce = 0 });
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            VaultLedgerStore.Append(vault, new[] { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = _reserve, Amount = 0.01M } });
            SmartContractStateTrei.UpdateSmartContract(vault);
        }

        private decimal[] VbtcOfBoth()
        {
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            return new[] { VaultLedgerStore.Balance(vault, _recoveryAddress), VaultLedgerStore.Balance(vault, _reserve) };
        }

        /// <summary>The recovery rules of a chain past its earlier ones, with the overflow rule in force from the height returned or, without it, the block after.</summary>
        private static async Task AtTheOverflowHeight(bool rule, Func<long, Task> run)
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight);
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.ValidatorBondHeight = long.MaxValue;                                // no bonds in this state: the block is applied in full
            Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = height;
            Globals.RecoveryOverflowStaysHeight = rule ? height : height + 1;
            Globals.LastBlock = new Block { Height = height - 1 };
            try { await run(height); }
            finally { (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryOverflowStaysHeight) = prior; }
        }

        /// <summary>
        /// From the height the token whose sum would pass the largest amount stays on the reserve with its balance, and the VFX,
        /// the other tokens (one merged with what the address holds), the NFT and the token contract move. Below the height the
        /// sum threw and the recovery moved nothing.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ATokenThatWouldPassTheLargestAmount_StaysOnTheReserve_AndTheRestMoves(bool rule) => await AtTheOverflowHeight(rule, async height =>
        {
            HoldingTheLargestAmount();
            var tx = RecoverNaming();
            await Apply(tx, height);

            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            var nftOwner = SmartContractStateTrei.GetSmartContractState(Nft)!.OwnerAddress;
            var tokenOwner = SmartContractStateTrei.GetSmartContractState(OwnedToken)!.TokenDetails!.ContractOwner;
            Assert.Equal((decimal.MaxValue, 0.8M), (Of(to, "big:1"), Of(from, "big:1")));
            if (rule)
            {
                Assert.Equal((1007M - tx.Fee, 0M), (to.Balance, from.Balance));
                Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
                Assert.Equal((8M, 0M), (Of(to, "a2:1"), Of(from, "a2:1")));
                Assert.Equal((_recoveryAddress, _recoveryAddress), (nftOwner, tokenOwner));
                Assert.Equal(new[] { 0.01M, 0M }, VbtcOfBoth());
            }
            else
            {
                Assert.Equal((7M, 1000M - tx.Fee), (to.Balance, from.Balance));
                Assert.Equal((0M, 5M), (Of(to, "a1:1"), Of(from, "a1:1")));
                Assert.Equal((_reserve, _reserve), (nftOwner, tokenOwner));
                Assert.Equal(new[] { 0M, 0.01M }, VbtcOfBoth());
            }
        });

        /// <summary>
        /// A sum that does not pass the largest amount but rounds (just below it, the reserve's 0.4 has no digits left) leaves the
        /// token on the reserve too: added, the 0.4 was gone. Below the height it was added and lost.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ATokenWhoseSumWouldRound_StaysOnTheReserve(bool rule) => await AtTheOverflowHeight(rule, async height =>
        {
            var nearTheTop = decimal.MaxValue - 1M;
            var accounts = StateData.GetAccountStateTrei();
            var reserve = Row(_reserve);
            reserve.TokenAccounts = new List<TokenAccount> { Entry("big:1", 0.4M), Entry("a1:1", 5M) };
            accounts.UpdateSafe(reserve);
            accounts.InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 7M, Nonce = 0, TokenAccounts = new List<TokenAccount> { Entry("big:1", nearTheTop) } });

            await Apply(RecoverNaming(), height);

            var (to, from) = (Row(_recoveryAddress), Row(_reserve));
            Assert.Equal((nearTheTop, rule ? 0.4M : 0M), (Of(to, "big:1"), Of(from, "big:1")));
            Assert.Equal((5M, 0M), (Of(to, "a1:1"), Of(from, "a1:1")));
        });

        /// <summary>Once the recovery address has sent some of the token on, a later Recover() brings what stayed; it pays its fee as any Recover() does.</summary>
        [Fact]
        public async Task WhatStayed_ComesWithALaterRecover_OnceTheSumFits() => await AtTheOverflowHeight(true, async height =>
        {
            HoldingTheLargestAmount();
            await Apply(RecoverNaming(), height);
            var to = Row(_recoveryAddress);
            Assert.Equal((5M, decimal.MaxValue, 0.8M), (Of(to, "a1:1"), Of(to, "big:1"), Of(Row(_reserve), "big:1")));   // the rest came the first time
            to.TokenAccounts!.Single(t => t.SmartContractUID == "big:1").Balance = 100M;
            StateData.GetAccountStateTrei().UpdateSafe(to);
            Fund(_reserve);
            await Apply(RecoverNaming(), height + 1);
            Assert.Equal((100.8M, 0M), (Of(Row(_recoveryAddress), "big:1"), Of(Row(_reserve), "big:1")));
        });
    }
}
