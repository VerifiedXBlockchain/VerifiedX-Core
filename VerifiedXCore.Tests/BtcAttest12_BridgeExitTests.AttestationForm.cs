using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// A burn attestation carrying a field its canonical text (BurnAttestations.ToData) does not have is valid in a block,
        /// but a mempool and a proposal take only the canonical form. Two such copies of half a megabyte and one small, waiting
        /// in a pool, take no room: the ten payments beside them are proposed.
        /// </summary>
        [Fact]
        public async Task ABurnAttestationNotInItsCanonicalForm_IsNotTaken_AndThePaymentsBesideItAre()
        {
            await Start();
            SeatTheCommittee();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
            var padded = new List<VfxTx>();
            for (var i = 0; i < 3; i++)
            {
                var claim = new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 400_000 + i, Destination = BtcDest, Burner = SeatBurner };
                var canonical = Attested(claim, Signers.Take(3));
                Assert.Null(BtcAttestTxValidator.FormRefusal(canonical, Tip + 1));
                var copy = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, canonical.Data.TrimEnd('}') + ",\"Pad\":\"" + new string('p', i < 2 ? 522_000 : 4_900) + "\"}");
                Assert.NotNull(BtcAttestTxValidator.FormRefusal(copy, Tip + 1));
                var (admitted, _) = await TransactionValidatorService.VerifyTX(copy);
                Assert.False(admitted);
                copy.TransactionRating = TransactionRating.A;
                Assert.NotNull(TransactionData.GetPool().InsertSafe(copy)); // as an older node's pool holds it
                padded.Add(copy);
            }
            var payments = new List<VfxTx>();
            for (var i = 0; i < 10; i++)
            {
                var k = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 100M, Nonce = 0 });
                var tx = new VfxTx { Timestamp = TimeUtil.GetTime() - 120, FromAddress = k.Address, ToAddress = NewKey().Address, Amount = 1.0M, Nonce = 0, TransactionType = TransactionType.TX };
                tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, k.Key, k.Pub);
                Assert.True(await TransactionData.AddToPool(tx));
                payments.Add(tx);
            }

            var chosen = await TransactionData.ProcessTxPool();

            Assert.All(payments, p => Assert.Contains(chosen, t => t.Hash == p.Hash));
            Assert.DoesNotContain(chosen, t => padded.Any(p => p.Hash == t.Hash));
        }

        /// <summary>
        /// Finality votes are taken by a mempool and a proposal only as Finality.ToData writes them: the same votes with spaces
        /// between the tokens, which the votes' reader accepts, are refused there. Each kind other than a report or a rewind has
        /// a most size, and only reports and rewinds take their room from the whole block.
        /// </summary>
        [Fact]
        public void FinalityVotes_AreTakenInTheirCanonicalForm_AndEachKindHasItsMostSize()
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            var text = FinalityVote.Build("vfx", 1, new string('a', 64), 2, new string('b', 64), new string('c', 64), "xVoter1");
            var voter = NewKey();
            var signature = VerifiedXCore.Services.SignatureService.CreateSignature(text, voter.Key, voter.Pub); // as a voter writes it
            var canonical = JsonConvert.SerializeObject(new { Votes = new[] { new { Text = text, Signature = signature } } });
            var spaced = canonical.Replace(":", " : ").Replace(",", " , ");
            Assert.NotNull(Finality.Parse(spaced, height)); // the reader takes it
            Assert.Null(BtcAttestTxValidator.FormRefusal(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, canonical), height));
            Assert.NotNull(BtcAttestTxValidator.FormRefusal(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, spaced), height));

            foreach (var type in new[] { TransactionType.VBTC_V2_BTC_REPORT, TransactionType.VBTC_V2_BTC_REORG, TransactionType.VBTC_V2_BTC_STALLED_REPORT })
            {
                Assert.Null(BtcAttestTxValidator.MostDataChars(type));
                Assert.True(MempoolSizeUtility.TakenBeforeTheParts(new VfxTx { TransactionType = type }));
            }
            foreach (var type in new[] { TransactionType.VBTC_V2_VAULT_REKEY, TransactionType.VBTC_V2_PAYMENT_BOOKED, TransactionType.VBTC_V2_BURN_ATTESTATION,
                TransactionType.FINALITY_VOTES, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL })
            {
                Assert.True(BtcAttestTx.IsAttestationType(type));
                Assert.InRange(BtcAttestTxValidator.MostDataChars(type)!.Value, 1, MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Priority));
                Assert.False(MempoolSizeUtility.TakenBeforeTheParts(new VfxTx { TransactionType = type }));
            }
        }

        /// <summary>
        /// Below Globals.CanonicalSignatureHeight a block takes a burn attestation whose text is just what BurnAttestations.ToData
        /// writes but whose seat signature has spaces in its Base64; a mempool and a proposal take it only with each signature in
        /// its one spelling. The attestation as the seats send it is taken. An exit control is taken only as
        /// BtcWithdrawals.ExitControlData writes it.
        /// </summary>
        [Fact]
        public async Task ABurnAttestationsSignatures_AreTakenInTheirOneSpelling_AndAnExitControlAsItsWriterGivesIt()
        {
            var prior = Globals.CanonicalSignatureHeight;
            try
            {
                Globals.CanonicalSignatureHeight = long.MaxValue;
                await Start();
                SeatTheCommittee();
                using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
                var claim = new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
                var written = Attested(claim, Signers.Take(3));
                Assert.True((await TransactionValidatorService.VerifyTX(written)).Item1);
                var parsed = BurnAttestations.Parse(written.Data, Tip + 1)!;
                var spaced = parsed.Signatures.Select((x, i) => i == 0 ? new BurnAttestations.SeatSignature { Signer = x.Signer, Signature = x.Signature.Insert(x.Signature.IndexOf('.'), new string(' ', 2_000)) } : x).ToList();
                var copy = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, BurnAttestations.ToData(parsed.Claim, parsed.Epoch, spaced));
                Assert.NotNull(BtcAttestTxValidator.FormRefusal(copy, Tip + 1));
                Assert.False((await TransactionValidatorService.VerifyTX(copy)).Item1);

                var control = new ExitControl(NewBurn(), "Cancel", 0, "0x" + new string('a', 130));
                var controlData = BtcWithdrawals.ExitControlData(control);
                Assert.Null(BtcAttestTxValidator.FormRefusal(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, controlData), Tip + 1));
                Assert.NotNull(BtcAttestTxValidator.FormRefusal(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, controlData.Insert(1, "   ")), Tip + 1));
            }
            finally { Globals.CanonicalSignatureHeight = prior; }
        }

        /// <summary>
        /// A real bridge exit to Bitcoin waits beside 29 other reserves' Recover()s (five of them near the 30 KB cap) while the
        /// other two lanes are full to the corners. In the priority lane the casters' bridge transactions and the Recover()s take
        /// turns by kind: the exit is proposed.
        /// </summary>
        [Fact]
        public async Task ABridgeExit_IsProposed_BesideManyRecoversAndFullLanes()
        {
            var priorRules = (Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight);
            var priorBurns = BaseBridgeService.BurnEventsForTests;
            var priorClock = TransactionData.ProposalMilliseconds;
            try
            {
                Globals.ReserveRecoverRulesHeight = 1;
                await Start();
                SeatTheCommittee();
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                var burn = NewBurn();
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                    ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner }, "") : (false, null, "no such burn");
                TransactionData.ProposalMilliseconds = () => 0; // on a loaded machine the time would end a lane before its room
                MempoolEvictionUtility.InvalidateAdmissionStats();
                var now = TimeUtil.GetTime();
                async Task Admit(VfxTx tx)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    Assert.True(ok, why);
                    tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                    Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out var reason), reason);
                }
                VfxTx Made(V from, string address, string to, decimal amount, TransactionType type, Func<int, object?> data, int size, long at)
                {
                    VfxTx Build(int pad)
                    {
                        var d = data(pad);
                        var tx = new VfxTx { Timestamp = at, FromAddress = address, ToAddress = to, Amount = amount, Nonce = 0, TransactionType = type, Data = d == null ? null : JsonConvert.SerializeObject(d) };
                        tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
                        tx.Build();
                        tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
                        return tx;
                    }
                    return size == 0 ? Build(0) : Build(Math.Max(1, size - JsonConvert.SerializeObject(Build(1)).Length - 60));
                }
                const string token = "0123456789abcdef0123456789ab0001:1790600001";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = token, OwnerAddress = Minter.Address, MinterAddress = Minter.Address, ContractData = "x", Nonce = 0,
                    TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = Minter.Address, TokenMintable = true, DecimalPlaces = 2 },
                });
                foreach (var (size, i) in new[] { 29_700, 29_700, 29_700, 29_700, 9_000 }.Concat(Enumerable.Repeat(0, 24)).Select((s, i) => (s, i)))
                {
                    V key; string reserve;
                    do { key = NewKey(); reserve = ReserveAccount.GetHumanAddress(key.Pub); } while (!reserve.StartsWith("xRBX", StringComparison.Ordinal));
                    var recovery = NewKey();
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 1000M, Nonce = 0, RecoveryAccount = recovery.Address });
                    var sig = VerifiedXCore.Services.SignatureService.CreateSignature($"{now}{recovery.Address}", recovery.Key, recovery.Pub);
                    await Admit(Made(key, reserve, "Reserve_Base", 0M, TransactionType.RESERVE, pad => pad == 0
                        ? new { Function = "Recover()", RecoveryAddress = recovery.Address, RecoverySigScript = sig, SignatureTime = now }
                        : new { Function = "Recover()", RecoveryAddress = recovery.Address, RecoverySigScript = sig, SignatureTime = now, Pad = new string('p', pad) }, size, now - 3000 + i));
                }
                foreach (var size in Enumerable.Repeat(29_000, 13).Concat(Enumerable.Repeat(0, 40)))
                {
                    var k = NewKey(); var to = NewKey().Address;
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 1M, Nonce = 0, TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(token, "T", "T", 10M, 2, 0) } });
                    await Admit(Made(k, k.Address, to, 0M, TransactionType.FTKN_TX, pad => new { Function = "TokenTransfer()", ContractUID = token, FromAddress = k.Address, ToAddress = to, Amount = 1M, Pad = new string('p', pad) }, size, now - 2000));
                }
                foreach (var size in Enumerable.Repeat(29_000, 18).Concat(Enumerable.Repeat(0, 60)))
                {
                    var k = NewKey();
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 1000M, Nonce = 0 });
                    await Admit(Made(k, k.Address, NewKey().Address, 1.0M, TransactionType.TX, pad => pad == 0 ? null : new { Pad = new string('p', pad) }, size, now - 1000));
                }
                var exit = Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M));
                await Admit(exit);

                var chosen = await TransactionData.ProcessTxPool();

                Assert.Contains(chosen, t => t.Hash == exit.Hash);
            }
            finally
            {
                TransactionData.ProposalMilliseconds = priorClock;
                BaseBridgeService.BurnEventsForTests = priorBurns;
                (Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight) = priorRules;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }
    }
}
