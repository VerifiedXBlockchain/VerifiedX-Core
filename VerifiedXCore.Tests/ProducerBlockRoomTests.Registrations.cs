using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        private static Transaction ShopClaim(string id, string url, string function, long at)
        {
            var from = Funded();
            return Sign(new Transaction
            {
                FromAddress = from.Address, ToAddress = "DecShop_Base", Amount = Globals.DecShopRequiredRBX, TransactionType = TransactionType.DSTR,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = function,
                    DecShop = new { UniqueId = id, DecShopURL = url, OwnerAddress = from.Address, Name = "Books", Description = "Books" }
                })
            }, from, at);
        }

        [Theory]
        [InlineData("recipient")]
        [InlineData("bitcoin")]
        [InlineData("transfer")]
        [InlineData("shop")]
        public async Task OneFullRefusalPerRegisteredTargetAndProposal(string kind)
        {
            try
            {
                ClockStandsStill();
                await Start();
                using var taken = new NBitcoin.Key();
                using var free = new NBitcoin.Key();
                string Address(NBitcoin.Key key) => key.PubKey.GetAddress(NBitcoin.ScriptPubKeyType.Segwit, Globals.BTCNetwork).ToString();
                var recipient = AKey().Address;
                const int live = 5;
                Transaction Claim(int i)
                {
                    var at = Now - 30 + i;
                    var name = $"claim{i}";
                    var target = i == live ? free : taken;
                    if (kind == "shop")
                        return ShopClaim(i == live ? "another" : "existing", $"vfx://books{i}", "DecShopCreate()", at);
                    if (kind == "bitcoin" || kind == "transfer" && i % 2 == 1)
                        return ABtcNameCreate(target, name, at);
                    var from = Funded();
                    if (kind == "transfer")
                    {
                        using var source = new NBitcoin.Key();
                        BitcoinAdnr.GetBitcoinAdnr()!.Insert(new BitcoinAdnr { Name = name, BTCAddress = Address(source), RBXAddress = from.Address });
                        return Sign(new Transaction
                        {
                            FromAddress = from.Address, ToAddress = AKey().Address, Amount = Globals.ADNRRequiredRBX, TransactionType = TransactionType.ADNR,
                            Data = JsonConvert.SerializeObject(new { Function = "BTCAdnrTransfer()", BTCFromAddress = Address(source), BTCToAddress = Address(target) })
                        }, from, at);
                    }
                    Adnr.GetAdnr()!.Insert(new Adnr { Address = from.Address, Name = name });
                    return Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = i == live ? AKey().Address : recipient, Amount = Globals.ADNRRequiredRBX,
                        TransactionType = TransactionType.ADNR, Data = JsonConvert.SerializeObject(new { Function = "AdnrTransfer()" })
                    }, from, at);
                }

                var rows = Enumerable.Range(0, 12).Select(Claim).ToList();
                await PoolWhileLive(rows);
                if (kind == "shop")
                    DecShop.DecShopTreiDb()!.Insert(new DecShop { UniqueId = "existing", OwnerAddress = recipient, DecShopURL = "vfx://original" });
                else if (kind == "recipient")
                    Adnr.GetAdnr()!.Insert(new Adnr { Address = recipient, Name = "original" });
                else
                    BitcoinAdnr.GetBitcoinAdnr()!.Insert(new BitcoinAdnr { Name = "original", BTCAddress = Address(taken), RBXAddress = recipient });

                var (valid, why) = await TransactionValidatorService.VerifyTX(rows[0], blockVerify: true, blockHeight: Tip + 1);
                Assert.False(valid);
                Assert.Contains(kind == "shop" ? "already been inserted" : "already associated", why);
                var proposal = new ProposalPrecheck(Tip + 1);
                var first = CandidateFacts.Of(rows[0]);
                var next = CandidateFacts.Of(rows[1]);
                proposal.CheckedRegistration(first, "other refusal");
                Assert.Null(proposal.RegistrationRefusal(next));
                proposal.CheckedRegistration(first, why);
                Assert.Equal(why, proposal.RegistrationRefusal(next));
                Assert.Null(proposal.RegistrationRefusal(CandidateFacts.Of(rows[live])));
                Assert.Null(new ProposalPrecheck(Tip + 1).RegistrationRefusal(next));
                if (kind == "shop")
                {
                    var update = ShopClaim("existing", "vfx://original", "DecShopUpdate()", Now);
                    Assert.Null(proposal.RegistrationRefusal(CandidateFacts.Of(update)));
                    var otherCase = ShopClaim("EXISTING", "vfx://books", "DecShopCreate()", Now);
                    var exists = DecShop.GetDecShopStateTreiLeaf("EXISTING") != null;
                    Assert.Equal(exists, proposal.RegistrationRefusal(CandidateFacts.Of(otherCase)) != null);
                }

                var checks = new List<string>();
                TransactionData.FullCheckingForTests = tx => checks.Add(tx.Hash);
                var block = await Proposed();
                Assert.Contains(block, tx => tx.Hash == rows[live].Hash);
                Assert.Contains(rows[live].Hash, checks);
                Assert.Equal(2, checks.Count);
                Assert.All(rows.Where(tx => tx != rows[live]), tx => Assert.False(InPool(tx)));
                await NextTip();
                Assert.Null(proposal.RegistrationRefusal(next));
                proposal.CheckedRegistration(first, why);
                Assert.Null(proposal.RegistrationRefusal(next));
            }
            finally { RestoreLanes(); }
        }

        [Fact]
        public async Task OnlyTheRefusedRegistrationFunctionCanSupplyATarget()
        {
            try
            {
                ClockStandsStill();
                await Start();
                var from = Funded();
                Adnr.GetAdnr()!.Insert(new Adnr { Address = from.Address, Name = "original" });
                var create = Sign(new Transaction
                {
                    FromAddress = from.Address, ToAddress = "Adnr_Base", Amount = Globals.ADNRRequiredRBX, TransactionType = TransactionType.ADNR,
                    Data = JsonConvert.SerializeObject(new { Function = "AdnrCreate()", Name = "another" })
                }, from);
                var (valid, why) = await TransactionValidatorService.VerifyTX(create, blockVerify: true, blockHeight: Tip + 1);
                Assert.False(valid);
                Assert.Equal(TransactionValidatorService.NameAddressTaken, why);
                var proposal = new ProposalPrecheck(Tip + 1);
                var facts = CandidateFacts.Of(create);
                proposal.CheckedRegistration(facts, why);
                Assert.Null(proposal.RegistrationRefusal(facts));
            }
            finally { RestoreLanes(); }
        }
    }
}
