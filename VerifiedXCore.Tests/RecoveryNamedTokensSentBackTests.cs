using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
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
    /// A Recover() that names tokens changes entries between two rows, one for one, so that neither grows (Globals.RecoveryTokensNamedHeight,
    /// Services.RecoveryTokens). The room a credit needs is judged on the row before the block, so a credit of an entry the recovery
    /// names does not share its block (SameBlockDebitGuard), and a producer keeps the recovery. Blocks go through
    /// BlockValidatorService.ValidateBlock, and what the producer puts in one comes from TransactionData.ProcessTxPool.
    /// </summary>
    [Collection("DbContextSequential")]
    public class RecoveryNamedTokensSentBackTests : MembershipChainTestBase
    {
        private const int Full = LedgerIntegrityRules.MaxTokenAccounts;

        // Set before the base makes its keys: with this network's addresses a sender comes before a reserve or after it.
        private readonly byte _priorPrefix = AddressesOfATestnet();
        private readonly (long, long, long, long, long) _prior =
            (Globals.ReserveRecoverRulesHeight, Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight);
        private readonly V _reserve, _before, _after;
        private V _recovery;

        public RecoveryNamedTokensSentBackTests()
        {
            Globals.ReserveRecoverRulesHeight = 1;
            Globals.ValidatorBondHeight = long.MaxValue;
            _reserve = NewReserve();
            _recovery = NewKey();
            // Block validation and the producer read a block by sender.
            _before = Key(k => k.Address, a => Comparer<string>.Default.Compare(a, _reserve.Address) < 0);
            _after = Key(k => k.Address, a => Comparer<string>.Default.Compare(a, _reserve.Address) > 0);
        }

        public override void Dispose()
        {
            (Globals.ReserveRecoverRulesHeight, Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight, Globals.RecoveryTokensNamedHeight) = _prior;
            Globals.AddressPrefix = _priorPrefix;
            base.Dispose();
        }

        private static byte AddressesOfATestnet()
        {
            var prior = Globals.AddressPrefix;
            Globals.AddressPrefix = 0x89;
            return prior;
        }

        private static V NewReserve() => Key(k => ReserveAccount.GetHumanAddress(k.Pub), a => a.StartsWith("xRBX", StringComparison.Ordinal));

        private static V Key(Func<V, string> address, Func<string, bool> wanted)
        {
            while (true)
            {
                var key = NewKey();
                if (wanted(address(key))) return key with { Address = address(key) };
            }
        }

        /// <summary>A key known beforehand, of this network.</summary>
        private static V Known(string secret)
        {
            var key = new PrivateKey("secp256k1", System.Numerics.BigInteger.Parse("0" + secret, System.Globalization.NumberStyles.HexNumber));
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new V(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string Dust(int i) => $"d{i:x4}:1";
        private static string Own(int i) => $"a{i:x4}:1";
        private static string[] Ids(Func<int, string> id, int from, int count) => Enumerable.Range(from, count).Select(id).ToArray();

        private static AccountStateTrei Row(V of) => StateData.GetAccountStateTrei().FindOne(x => x.Key == of.Address);
        private static int Entries(V of) => Row(of).TokenAccounts!.Count;
        private static decimal Of(V of, string uid) => Row(of).TokenAccounts!.Where(t => t.SmartContractUID == uid).Sum(t => t.Balance);

        private static void Holds(V holder, IEnumerable<string> uids, string? recovery = null) => StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
        {
            Key = holder.Address, Balance = 50M, Nonce = 0, RecoveryAccount = recovery,
            TokenAccounts = uids.Select(uid => TokenAccount.CreateTokenAccount(uid, "T", "T", 100M, 0, 0)).ToList(),
        });

        /// <summary>
        /// The next block is the first under the rules (or the one before it): a full recovery address, a full reserve, and two others who
        /// hold tokens that are on both, none of them paused.
        /// </summary>
        private async Task FullRows(bool rule = true)
        {
            await Start();
            Globals.CsReportV3RulesHeight = Globals.TokenEntryBoundHeight = Tip + 1;
            Globals.RecoveryTokensNamedHeight = rule ? Tip + 1 : Tip + 2;
            Holds(_recovery, Ids(Dust, 0, Full));
            Holds(_reserve, Ids(Own, 0, Full), _recovery.Address);
            var sent = Ids(Dust, 0, 40).Concat(Ids(Own, 0, 40)).Append(Dust(500)).Append(Own(500)).ToArray();
            Holds(_before, sent);
            Holds(_after, sent);
            foreach (var uid in sent)
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, OwnerAddress = _recovery.Address, MinterAddress = _recovery.Address, ContractData = "x", Nonce = 0,
                    TokenDetails = new TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = _recovery.Address, TokenMintable = true },
                });
        }

        private static VfxTx Signed(VfxTx tx, V by, long nonce)
        {
            tx.FromAddress = by.Address;
            tx.Timestamp = TimeUtil.GetTime();
            tx.Nonce = nonce;
            tx.Fee = 0.00000100M;
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private static VfxTx Send(V by, V to, string uid, int ahead = 0) => Send(by, to.Address, uid, ahead);

        private static VfxTx Send(V by, string to, string uid, int ahead = 0) => Signed(new VfxTx
        {
            ToAddress = to, TransactionType = TransactionType.FTKN_TX,
            Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = uid, FromAddress = by.Address, ToAddress = to, Amount = 1M }),
        }, by, Row(by).Nonce + ahead);

        private static VfxTx Mint(V by, string uid) => Signed(new VfxTx
        {
            ToAddress = "Token_Base", TransactionType = TransactionType.FTKN_MINT,
            Data = JsonConvert.SerializeObject(new { Function = "TokenMint()", ContractUID = uid, FromAddress = by.Address, Amount = 1M }),
        }, by, Row(by).Nonce);

        private VfxTx Recover(string[] take, string[] leave) => Recover(_reserve, take, leave);

        private VfxTx Recover(V reserve, string[] take, string[] leave)
        {
            var time = TimeUtil.GetTime();
            var named = RecoveryTokens.Active(Tip + 1) ? new RecoveryTokens(take, leave) : null;                   // below the height the lists are not in the message
            return Signed(new VfxTx
            {
                ToAddress = "Reserve_Base", TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new
                {
                    Function = "Recover()", RecoveryAddress = _recovery.Address, SignatureTime = time, Tokens = new { Take = take, Leave = leave },
                    RecoverySigScript = SignatureService.CreateSignature(RecoveryTokens.SignedMessage(time, _recovery.Address, reserve.Address, named), _recovery.Key, _recovery.Pub),
                }),
            }, reserve, Row(reserve).Nonce);
        }

        private Task<bool> Taken(params VfxTx[] txs) => BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, txs)), false);

        public enum Credit { ToTheRecoveryAddress, ToTheReserve, MintedByTheRecoveryAddress }

        /// <summary>
        /// A block with a recovery and a credit of an entry it names, on the row the entry leaves, is refused whichever is first and
        /// whoever sends it; each is taken in a block of its own. Transfers of other tokens to the two rows share the recovery's block.
        /// </summary>
        [Theory]
        [InlineData(Credit.ToTheRecoveryAddress, true)]
        [InlineData(Credit.ToTheRecoveryAddress, false)]
        [InlineData(Credit.ToTheReserve, true)]
        [InlineData(Credit.ToTheReserve, false)]
        [InlineData(Credit.MintedByTheRecoveryAddress, true)]
        public async Task ACreditOfAnEntryTheRecoveryNames_DoesNotShareItsBlock(Credit credit, bool before)
        {
            await FullRows();
            var sender = before ? _before : _after;
            VfxTx Back() => credit switch
            {
                Credit.ToTheRecoveryAddress => Send(sender, _recovery, Dust(3)),
                Credit.ToTheReserve => Send(sender, _reserve, Own(3)),
                _ => Mint(_recovery, Dust(3)),
            };
            Assert.True(await Taken(Back()));

            var (tip, since) = (Globals.LastBlock, DateTime.UtcNow);
            var recover = Recover(Ids(Own, 0, 5), Ids(Dust, 0, 5));
            Assert.False(await Taken(recover, Back()));
            Assert.False(await Taken(Back(), recover));
            Assert.Equal(new[] { TxStep, TxStep }, StepsSince(since));                                              // each refused for its transactions
            Assert.False(await BlockValidatorService.ValidateBlockForTask(NextBlock(null, null, recover, Back()), true));      // nor does a producer make it
            Assert.True(await BlockValidatorService.ValidateBlockForTask(NextBlock(null, null, recover), true));
            Assert.Same(tip, Globals.LastBlock);
            Assert.Equal((Full, Full), (Entries(_recovery), Entries(_reserve)));

            Assert.True(await Taken(recover, Send(_before, _recovery, Dust(500)), Send(_after, _reserve, Own(500))));
            Assert.Equal(tip.Height + 1, Tip);
            Assert.Equal((Full, Full), (Entries(_recovery), Entries(_reserve)));
            foreach (var i in Enumerable.Range(0, 5)) Assert.True(Of(_recovery, Own(i)) >= 100M && Of(_recovery, Dust(i)) == 0M && Of(_reserve, Dust(i)) >= 100M);
            Assert.Equal((101M, 101M), (Of(_recovery, Dust(500)), Of(_reserve, Own(500))));
        }

        /// <summary>
        /// Two valid addresses may differ in the case of their letters alone, and the store finds one row for both. A transfer to the
        /// second spelling credits the recovery address's row, so it does not share the recovery's block either.
        /// </summary>
        [Fact]
        public async Task ACreditToTheSameRowUnderAnotherSpellingOfItsAddress_DoesNotShareItsBlock()
        {
            const string twin = "xFH8jNMGnkEKaeMZ2A9yGdajcdzCLqP3zS";
            _recovery = Known("8bd2aafef06553e65ceee5f5a39a15eb38b70a809b0111f6b2be8aee07f159d0");
            Assert.True(AddressValidateUtility.ValidateAddress(twin));
            Assert.NotEqual(_recovery.Address, twin);
            Assert.Equal(_recovery.Address, twin, ignoreCase: true);
            await FullRows();
            Assert.Equal(_recovery.Address, StateData.GetSpecificAccountStateTrei(twin)!.Key);
            Assert.True(await Taken(Send(_before, twin, Dust(3))));
            Assert.Equal((101M, Full), (Of(_recovery, Dust(3)), Entries(_recovery)));

            var recover = Recover(Ids(Own, 0, 5), Ids(Dust, 0, 5));
            Assert.False(await Taken(recover, Send(_before, twin, Dust(3))));
            Assert.False(await Taken(Send(_after, twin, Dust(3)), recover));
            Assert.Equal(new[] { recover.Hash }, TransactionData.ClosingPasses(new List<VfxTx> { Send(_before, twin, Dust(3)), recover }).Select(t => t.Hash));
            Assert.True(await Taken(recover, Send(_before, twin, Dust(500))));
            Assert.Equal((Full, Full), (Entries(_recovery), Entries(_reserve)));
        }

        /// <summary>Two reserves with one recovery address in a block: every token changes places, and what either names is not credited there.</summary>
        [Fact]
        public async Task TwoRecoveriesToOneAddress_KeepEveryRowsSize_AndRefuseACreditOfWhatEitherNames()
        {
            await FullRows();
            var second = NewReserve();
            Holds(second, Ids(i => $"b{i:x4}:1", 0, Full), _recovery.Address);
            var (one, two) = (Recover(Ids(Own, 0, 5), Ids(Dust, 0, 5)), Recover(second, Ids(i => $"b{i:x4}:1", 0, 5), Ids(Dust, 5, 5)));
            Assert.False(await Taken(one, two, Send(_after, _recovery, Dust(3))));
            Assert.False(await Taken(one, two, Send(_after, _recovery, Dust(7))));
            Assert.True(await Taken(one, two, Send(_after, _recovery, Dust(500))));
            Assert.Equal((Full, Full, Full), (Entries(_recovery), Entries(_reserve), Entries(second)));
        }

        [Fact]
        public async Task BelowTheHeight_TheyShareABlockAsBefore()
        {
            await FullRows(rule: false);
            var tip = Tip;
            Assert.True(await Taken(Recover(Ids(Own, 0, 5), Ids(Dust, 0, 5)), Send(_before, _recovery, Dust(3)), Send(_after, _reserve, Own(3))));
            Assert.Equal((tip + 1, Full, Full), (Tip, Entries(_recovery), Entries(_reserve)));                      // the lists count for nothing: no entry leaves
        }

        /// <summary>
        /// While tokens the recovery names are sent to both rows for every block, by senders read before the reserve and after it, each
        /// block the producer makes carries the recovery and none of them, and no row grows.
        /// </summary>
        [Fact]
        public async Task TheProducerKeepsTheRecovery_AndNoRowGrows_HoweverManyAreSentBack()
        {
            await FullRows();
            async Task Offer(VfxTx tx)
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                Assert.True(ok, $"{tx.TransactionType}: {why}");
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out why), why);
            }
            for (var round = 0; round < 3; round++)
            {
                var (take, leave) = (Ids(Own, 10 * round, 10), Ids(Dust, 10 * round, 10));
                for (var i = 0; i < 5; i++)
                {
                    await Offer(Send(_before, _recovery, leave[i], 2 * i));
                    await Offer(Send(_before, _reserve, take[i], 2 * i + 1));
                    await Offer(Send(_after, _recovery, leave[5 + i], 2 * i));
                    await Offer(Send(_after, _reserve, take[5 + i], 2 * i + 1));
                }
                var recover = Recover(take, leave);
                await Offer(recover);

                var chosen = await TransactionData.ProcessTxPool();
                Assert.Equal(new[] { recover.Hash }, chosen.Select(t => t.Hash));
                var tip = Tip;
                Assert.True(await Taken(chosen.ToArray()));
                Assert.Equal((tip + 1, Full, Full), (Tip, Entries(_recovery), Entries(_reserve)));
                Assert.All(take, uid => Assert.Equal((100M, 0M), (Of(_recovery, uid), Of(_reserve, uid))));

                // A full row that no longer holds a token takes none of it: what was sent back does not follow in the next block either.
                Assert.Empty(await TransactionData.ProcessTxPool());
                var row = Row(_reserve);
                row.Balance = 50M;
                StateData.GetAccountStateTrei().UpdateSafe(row);
            }
        }
    }
}
