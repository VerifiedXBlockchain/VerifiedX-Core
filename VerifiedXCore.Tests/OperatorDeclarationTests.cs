using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using SecurityFigures = VerifiedXCore.Bitcoin.Services.SecurityFigures;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-V2: a validator names its operator in its own heartbeat (ValidatorOperator=), signed with its key as part of the
    /// transaction, and the figures route shows each declared operator's seats and share of P, the rest undeclared. No new
    /// block rule: a heartbeat with the field verifies as one without it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class OperatorDeclarationTests : BtcAttestTestBase
    {
        private readonly (long, long, string) _prior = (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.ValidatorOperator);

        public OperatorDeclarationTests() : base(realMainnetRules: false) { }

        public override void Dispose()
        {
            (Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.ValidatorOperator) = _prior;
            base.Dispose();
        }

        /// <summary>A heartbeat as VBTCValidatorHeartbeatService builds it, carrying <paramref name="operatorField"/> (omitted when null, as an older build sends it).</summary>
        private static Transaction Heartbeat(V v, string? operatorField, TransactionType type = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)
        {
            var data = JObject.FromObject(new
            {
                ValidatorAddress = v.Address, IPAddress = "52.1.2.3", FrostPublicKey = v.Pub, ReactivationBlockHeight = Globals.LastBlock.Height,
                PreviousIPAddress = "", IsS3C = false, Signature = SignatureService.CreateSignature(v.Address, v.Key, v.Pub),
            });
            if (operatorField != null) data[SecurityFigures.OperatorField] = operatorField;
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = v.Address, ToAddress = v.Address, Amount = 0.0M, Fee = 0.0M,
                Nonce = StateData.GetSpecificAccountStateTrei(v.Address)!.Nonce, TransactionType = type,
                Data = data.ToString(Formatting.None),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, v.Key, v.Pub);
            return tx;
        }

        private static void Mined(long height, params Transaction[] txs) =>
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = height, Hash = $"op{height}", PrevHash = $"op{height - 1}", Transactions = txs.ToList() });

        [Fact]
        public void TheDeclaredName_IsTrimmed_AndAnythingButPlainCharactersDeclaresNothing()
        {
            Globals.ValidatorOperator = "  Acme Staking Ltd. ";
            Assert.Equal("Acme Staking Ltd.", SecurityFigures.DeclaredOperator());
            Globals.ValidatorOperator = "<script>";
            Assert.Equal("", SecurityFigures.DeclaredOperator());
            Globals.ValidatorOperator = new string('a', SecurityFigures.OperatorNameMaxLength + 1);
            Assert.Equal("", SecurityFigures.DeclaredOperator());
            Globals.ValidatorOperator = "";
            Assert.Equal("", SecurityFigures.DeclaredOperator());
            Globals.ValidatorOperator = "\u0410cme";                           // a Cyrillic A: it would pass for "Acme"
            Assert.Equal("", SecurityFigures.DeclaredOperator());
            Assert.Null(SecurityFigures.OperatorName("Acm\u00e9"));
        }

        [Fact]
        public async Task TheFiguresShowEachOperatorsShareOfTheSeats_AndTheRestUndeclared()
        {
            await Start();
            Globals.ValidatorOperator = "Acme";
            var acme0 = Heartbeat(Signers[0], SecurityFigures.DeclaredOperator());
            var acme1 = Heartbeat(Signers[1], "acme");                         // the same operator, another spelling of its case
            var solo = Heartbeat(Signers[2], "Solo");
            var other = Heartbeat(Signers[3], "Other");
            var outsider = Heartbeat(Unfunded, "Acme");                        // not a seat: not counted
            foreach (var tx in new[] { acme0, acme1, solo, other })
            {
                var (ok, why) = await Verify(tx, H1 + 1);                    // no new block rule: the field is accepted
                Assert.True(ok, why);
            }
            Mined(H1 + 1, acme0, acme1, solo, other, outsider);
            Mined(H1 + 2, Heartbeat(Signers[2], null));                      // an older build: Solo's declaration stands
            Mined(H1 + 3, Heartbeat(Signers[3], ""));                        // withdrawn
            Globals.LastBlock = new Block { Height = H1 + 3, Hash = $"op{H1 + 3}" };

            Globals.SeatPopulationHeight = H1 + 1;
            Globals.SeatChangePointBlocks = 100;
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = ValidatorSeats.ChangePointAtOrBelow(H1 + 3),
                Members = Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 4,
            });

            var f = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!["Operators"]!;
            Assert.Equal(SecurityFigures.BasisSeats, f["Basis"]!.Value<string>());
            Assert.Equal(SecurityFigures.NamesAreSelfDeclared, f["Names"]!.Value<string>());      // said with every figure
            Assert.Equal(4, f["N"]!.Value<int>());
            var declared = f["Declared"]!.ToList();
            Assert.Equal(2, declared.Count);
            Assert.Equal("Acme", declared[0]["Operator"]!.Value<string>());
            Assert.Equal(2, declared[0]["Seats"]!.Value<int>());
            Assert.Equal(50M, declared[0]["SharePercent"]!.Value<decimal>());
            Assert.True(declared[0]["AtLeastAThird"]!.Value<bool>());
            Assert.Equal("Solo", declared[1]["Operator"]!.Value<string>());
            Assert.Equal(25M, declared[1]["SharePercent"]!.Value<decimal>());
            Assert.False(declared[1]["AtLeastAThird"]!.Value<bool>());
            Assert.Equal(1, f["UndeclaredSeats"]!.Value<int>());
            Assert.Equal(25M, f["UndeclaredSharePercent"]!.Value<decimal>());

            // Each entry names the transaction it came in, signed by the validator's key: anyone can check it.
            var entry = f["Declarations"]!.Single(d => d["Address"]!.Value<string>() == Signers[0].Address);
            Assert.Equal(acme0.Hash, entry["TransactionHash"]!.Value<string>());
            Assert.True(SignatureService.VerifySignature(Signers[0].Address, acme0.Hash, acme0.Signature));
            Assert.DoesNotContain(f["Declarations"]!, d => d["Address"]!.Value<string>() == Unfunded.Address);
        }

        /// <summary>
        /// The operators are read before the state lock; a block applied in between has them read again at the new tip, so
        /// the figures never pair one block's operators with another's state.
        /// </summary>
        [Fact]
        public async Task ABlockAppliedDuringTheOperatorsRead_HasThemReadAgainAtTheNewTip()
        {
            await Start();
            Globals.SeatPopulationHeight = H1 + 1;
            Globals.SeatChangePointBlocks = 100;
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = ValidatorSeats.ChangePointAtOrBelow(H1 + 3),
                Members = Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), Reference = 4,
            });
            Mined(H1 + 1, Heartbeat(Signers[0], "Acme"));
            Globals.LastBlock = new Block { Height = H1 + 2, Hash = $"op{H1 + 2}" };
            var reads = 0;
            SecurityFigures.AfterOperatorsReadForTests = () =>
            {
                if (reads++ > 0) return;
                Mined(H1 + 3, Heartbeat(Signers[1], "Acme"));                   // a block lands while the first read waits
                Globals.LastBlock = new Block { Height = H1 + 3, Hash = $"op{H1 + 3}" };
            };
            try
            {
                var f = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!;
                Assert.Equal(2, reads);
                Assert.Equal(H1 + 3, f["AsOfHeight"]!.Value<long>());
                Assert.Equal(H1 + 3, f["Operators"]!["AsOfHeight"]!.Value<long>());
                Assert.Equal(2, f["Operators"]!["Declared"]![0]!["Seats"]!.Value<int>());   // the new block's declaration is in
            }
            finally { SecurityFigures.AfterOperatorsReadForTests = null; }
        }

        /// <summary>
        /// Before the seats are kept the shares are counted over the public validators (the doc lists them from step 0), and
        /// the figures say so.
        /// </summary>
        [Fact]
        public async Task BeforeTheSeatsAreKept_TheSharesAreOfThePublicValidators()
        {
            await Start();
            Globals.SeatPopulationHeight = long.MaxValue;
            var hash = $"op-public-{Guid.NewGuid():N}";                           // its own: the registry keeps block summaries by hash
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = H1 + 1, Hash = hash, PrevHash = $"op{H1}", Transactions = new List<Transaction> { Heartbeat(Signers[0], "Acme", TransactionType.VBTC_V2_VALIDATOR_REGISTER), Heartbeat(Signers[1], "Acme", TransactionType.VBTC_V2_VALIDATOR_REGISTER) } });
            Globals.LastBlock = new Block { Height = H1 + 1, Hash = hash };
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            var f = JObject.Parse(await new VBTCController().GetSecurityFigures())["Figures"]!["Operators"]!;
            Assert.Equal(SecurityFigures.BasisPublicValidators, f["Basis"]!.Value<string>());
            var n = f["N"]!.Value<int>();
            Assert.True(n >= 2, $"N = {n}");                                                  // the public validators seen, these two among them
            var acme = f["Declared"]!.Single(d => d["Operator"]!.Value<string>() == "Acme");
            Assert.Equal(2, acme["Seats"]!.Value<int>());
        }
    }
}
