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
                Assert.InRange(BtcAttestTxValidator.MostDataChars(type)!.Value, 1, VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.MaxReportTxBytes);
                // A re-key takes its room from the whole block, as a report does; the others from the priority lane's part.
                Assert.Equal(type == TransactionType.VBTC_V2_VAULT_REKEY, MempoolSizeUtility.TakenBeforeTheParts(new VfxTx { TransactionType = type }));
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
        /// A real bridge exit to Bitcoin waits beside 84 other reserves' Recover()s (60 of them at the most a Recover() naming no
        /// tokens carries, more than the priority lane's part holds) while the other two lanes are full to the corners. The
        /// casters' bridge transactions come before the Recover()s: the exit is proposed.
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
                foreach (var (size, i) in Enumerable.Repeat(4_400, 60).Concat(Enumerable.Repeat(0, 24)).Select((s, i) => (s, i)))
                {
                    V key; string reserve;
                    do { key = NewKey(); reserve = ReserveAccount.GetHumanAddress(key.Pub); } while (!reserve.StartsWith("xRBX", StringComparison.Ordinal));
                    var recovery = NewKey();
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 1000M, Nonce = 0, RecoveryAccount = recovery.Address });
                    var sig = VerifiedXCore.Services.SignatureService.CreateSignature($"{now}{recovery.Address}", recovery.Key, recovery.Pub);
                    await Admit(Made(key, reserve, "Reserve_Base", 0M, TransactionType.RESERVE, pad => pad == 0
                        ? new { Function = "Recover()", RecoveryAddress = recovery.Address, RecoverySigScript = sig, SignatureTime = now }
                        : new { Function = "Recover()", RecoveryAddress = recovery.Address, RecoverySigScript = sig, SignatureTime = now, Tokens = new { Take = new[] { new string('p', pad) } } }, size, now - 3000 + i));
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

        // ── The largest text an honest node writes, of each kind ────────────────────────────────────────────────────────

        private static readonly Lazy<List<V>> FiveHundredTwelve = new(() => Enumerable.Range(0, 512).Select(_ => NewKey()).ToList());
        private static string Signed(V k, string over = "x") => VerifiedXCore.Services.SignatureService.CreateSignature(over, k.Key, k.Pub);

        [Fact]
        public void EarlierVotesAndALargeRekeyLeaveRoomForARecoveryBesideFullLanes()
        {
            VfxTx Row(string hash, TransactionType type, long when, int kib)
            {
                var tx = new VfxTx
                {
                    Hash = hash, FromAddress = type == TransactionType.RESERVE ? "xRBXowner" : BtcAttestRules.SystemAddress,
                    ToAddress = "R", TransactionType = type, TransactionRating = TransactionRating.A, Timestamp = when,
                    Data = type == TransactionType.RESERVE ? JsonConvert.SerializeObject(new { Function = "Recover()" }) : "",
                    Signature = "",
                };
                tx.Signature = new string('s', kib * 1024 - (int)MempoolSizeUtility.CandidateBytes(tx));
                Assert.Equal(kib * 1024L, MempoolSizeUtility.CandidateBytes(tx));
                return tx;
            }

            var votes = Enumerable.Range(0, 6).Select(i => Row("votes" + i, TransactionType.FINALITY_VOTES, i, 30));
            var rekey = Row("rekey", TransactionType.VBTC_V2_VAULT_REKEY, 10, 380);
            var recover = Row("recover", TransactionType.RESERVE, 20, 1);
            var first = WithFullLanes(votes.Append(rekey).Append(recover).ToArray());
            Assert.Contains(rekey, first);
            Assert.Contains(recover, first);
            Assert.Contains(first, tx => tx.TransactionType == TransactionType.FINALITY_VOTES);
            Assert.Contains(first, tx => tx.TransactionType == TransactionType.TX);
            Assert.Contains(first, tx => tx.TransactionType == TransactionType.NFT_TX);
        }

        [Theory]
        [InlineData(true, 380, 64)]
        [InlineData(false, 290, 270)]
        public void ANewSplitStillCoversThePriorityWorkAlreadyTaken(bool own, int tooLarge, int fits)
        {
            const MempoolSizeUtility.Lane lane = MempoolSizeUtility.Lane.Priority;
            var budget = new MempoolSizeUtility.LaneBudget();
            budget.Add(lane, 180 * 1024, aheadOfRecovers: true);
            if (!own) budget.Add(MempoolSizeUtility.Lane.Payments, 512 * 1024);
            Assert.False(budget.HasRoom(lane, tooLarge * 1024, own, beforeTheParts: true, aheadOfRecovers: true));
            Assert.True(budget.HasRoom(lane, fits * 1024, own, beforeTheParts: true, aheadOfRecovers: true));
            budget.Add(lane, fits * 1024, beforeTheParts: true, aheadOfRecovers: true);
            Assert.True(budget.HasRoom(lane, 60 * 1024, own));
        }

        /// <summary>Other lanes full to the corners, beside <paramref name="rows"/>: what the producer takes if every row is valid.</summary>
        private static List<VfxTx> WithFullLanes(params VfxTx[] rows)
        {
            VfxTx Row(string from, TransactionType type, string? data, int size)
            {
                var tx = new VfxTx { FromAddress = from, ToAddress = "R", TransactionType = type, TransactionRating = TransactionRating.A, Timestamp = 2, Hash = Guid.NewGuid().ToString("N"), Signature = "", Data = data };
                tx.Signature = new string('s', Math.Max(0, size - (int)MempoolSizeUtility.CandidateBytes(tx)));
                return tx;
            }
            var pool = rows.Select(r => { r.TransactionRating = TransactionRating.A; return r; }).ToList();
            for (var i = 0; i < 1200; i++) pool.Add(Row("P" + i, TransactionType.TX, null, 1_000));
            for (var i = 0; i < 600; i++) pool.Add(Row("C" + i, TransactionType.NFT_TX, "[{\"Function\":\"Update()\",\"ContractUID\":\"" + i + ":1\"}]", 1_000));
            return new MempoolSizeUtility.BlockCut(pool, "h").First();
        }

        /// <summary>
        /// The largest text of each attestation kind an honest node writes, made by the product's own writer at 512 participants
        /// with the longest addresses and signatures: within its kind's most size and form (BtcAttestTxValidator.FormRefusal, what
        /// a mempool and a proposal hold it to), and taken into a block beside full lanes. A re-key of 512 participants with
        /// possession terms is also taken beside a report of nearly 512 KB. (Their signatures are made over another text, so
        /// the kinds' own rules, unchanged here, are not run.)
        /// </summary>
        [Fact]
        public void TheLargestHonestTextOfEachKind_IsWithinItsMostSize_AndFitsABlock()
        {
            var keys = FiveHundredTwelve.Value;
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            VfxTx Of(TransactionType type, string data) => BtcAttestTxValidator.Create(type, data);
            void Holds(VfxTx tx, int atLeast)
            {
                Assert.True(tx.Data.Length >= atLeast, $"{tx.TransactionType}: {tx.Data.Length}");
                Assert.Null(BtcAttestTxValidator.FormRefusal(tx, height));
            }

            // A burn attestation signed by 512 seats, every field at its longest.
            var burn = Of(TransactionType.VBTC_V2_BURN_ATTESTATION, BurnAttestations.ToData(new BurnAttestations.Claim
            {
                BurnHash = "0x" + new string('a', 64), BurnType = BurnAttestations.BtcExit, AmountSats = 2_100_000_000_000_000, Destination = "bc1p" + new string('q', 86),
                Burner = "0x" + new string('c', 40), MinPayoutSats = 2_100_000_000_000_000, BaseBlockNumber = 99_999_999,
            }, 9_999_999, keys.Select(k => new BurnAttestations.SeatSignature { Signer = k.Address, Signature = Signed(k) })));
            Holds(burn, 120_000);
            // Its claim alone, every field at its longest, is within the claim's part.
            var claimAlone = BurnAttestations.ToData(new BurnAttestations.Claim
            {
                BurnHash = "0x" + new string('a', 64), BurnType = BurnAttestations.BtcExit, AmountSats = 2_100_000_000_000_000, Destination = "bc1p" + new string('q', 86),
                Burner = "0x" + new string('c', 40), MinPayoutSats = 2_100_000_000_000_000, BaseBlockNumber = 99_999_999,
            }, 9_999_999, Array.Empty<BurnAttestations.SeatSignature>());
            Assert.InRange(claimAlone.Length, 1, BtcAttestTxValidator.MostCharsOfABurnClaim);

            // A re-key of 512 participants with possession terms (an S3C vault's move).
            var proof = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.BuildProof(Guid.NewGuid().ToString("N") + ":1790600001", new string('a', 64), "bc1p" + new string('q', 58), keys[0].Address,
                512 * 67 / 100 + 1, keys.Select(k => k.Address), keys.Select(k => new VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Attestation { ValidatorAddress = k.Address, Signature = Signed(k) }),
                new string('d', 64), keys.ToDictionary(k => k.Address, k => new VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Round1Proof { ConstantTerm = new string('a', 66), PossessionSignature = new string('b', 128) }));
            var rekey = Of(TransactionType.VBTC_V2_VAULT_REKEY, new BtcRekey { ContractUID = Guid.NewGuid().ToString("N") + ":1790600001", DKGProof = proof }.ToCanonicalJson());
            Holds(rekey, 380_000);

            // A booking signed by all 512 holders, of a request near a transaction's 30 KB, drawing on 215 vaults.
            var requester = keys[0];
            var request = new VfxTx { FromAddress = requester.Address, ToAddress = requester.Address, Amount = 0M, Nonce = 0, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, Timestamp = TimeUtil.GetTime(),
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", BTCAddress = "bc1p" + new string('q', 58), Inputs = Enumerable.Range(0, 215).Select(_ => new { SCUID = Guid.NewGuid().ToString("N") + ":1790600001", Amount = 0.01234567M, Signature = "" }), FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }) };
            request.Build();
            request.Signature = Signed(requester, request.Hash);
            var booking = BtcPaymentBooking.Create(request, Guid.NewGuid().ToString("N") + ":1790600001", new string('e', 64),
                keys.Select(k => new BtcPaymentBooking.Attestation { ValidatorAddress = k.Address, Signature = Signed(k) }));
            Holds(booking, 150_000);

            // Finality votes: as many as the votes' reader takes in one transaction.
            var received = new List<FinalityVotePool.Received>();
            foreach (var (k, i) in keys.Select((k, i) => (k, i)))
            {
                var vote = new FinalityVote { ChainId = "mainnet:" + new string('9', 40), SourceEpoch = 999_999_998, SourceHash = new string('a', 64), TargetEpoch = 999_999_999, TargetHash = new string('b', 64), TargetCommitment = new string('c', 64), Voter = k.Address };
                var next = received.Append(new FinalityVotePool.Received(vote, Signed(k, vote.Text))).ToList();
                if (next.Count > Globals.FinalityVotesPerTx || Finality.ToData(next).Length > Globals.FinalityTxMaxChars) break;
                received = next;
            }
            var votes = Of(TransactionType.FINALITY_VOTES, Finality.ToData(received));
            Assert.NotNull(Finality.Parse(votes.Data, height));
            Holds(votes, Globals.FinalityTxMaxChars / 2);

            // An exit control at its longest.
            var control = Of(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, BtcWithdrawals.ExitControlData(new ExitControl("0x" + new string('a', 64), "FeeRate", long.MaxValue, "0x" + new string('f', 130))));
            Holds(control, 200);

            foreach (var tx in new[] { burn, rekey, booking, votes, control })
                Assert.Contains(WithFullLanes(tx), t => t.Hash == tx.Hash);
            // A re-key beside a report of nearly 512 KB: both are taken before the lanes' parts.
            var report = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BTC_REPORT, "{\"Pad\":\"" + new string('r', 520_000) + "\"}");
            var beside = WithFullLanes(report, rekey);
            Assert.Contains(beside, t => t.Hash == report.Hash);
            Assert.Contains(beside, t => t.Hash == rekey.Hash);
        }

        /// <summary>
        /// A burn attestation may carry an entry of a slashed seat, whose signature a block never reads (BurnAttestations.Refusal):
        /// a mempool and a proposal hold that signature to its one spelling too, so it cannot carry any text.
        /// </summary>
        [Fact]
        public async Task ASlashedSeatsSignature_IsHeldToItsOneSpellingToo()
        {
            await Start();
            SeatTheCommittee();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
            var claim = new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 400_000, Destination = BtcDest, Burner = SeatBurner };
            var priorBurn = Globals.SlashBurnHeight;
            try
            {
                Globals.SlashBurnHeight = 1;
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection)
                    .Upsert(new ValidatorBondRow { Address = Signers[3].Address, BondedAtHeight = 1, SlashedAtHeight = Tip });
                Assert.Contains(Signers[3].Address, ValidatorBond.SlashedAmong(new[] { Signers[3].Address }, Tip + 1)); // the fourth seat is slashed
                var written = BurnAttestations.Parse(Attested(claim, Signers.Take(3)).Data, Tip + 1)!;
                var withSlashed = written.Signatures.Append(new BurnAttestations.SeatSignature { Signer = Signers[3].Address, Signature = "not.spelled" }).ToList();
                var tx = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, BurnAttestations.ToData(written.Claim, written.Epoch, withSlashed));
                Assert.True(tx.Data!.Length <= BtcAttestTxValidator.MostDataChars(tx), "within its size"); // refused for its spelling alone
                Assert.Equal($"A {TransactionType.VBTC_V2_BURN_ATTESTATION} transaction is taken only with each signature in its one spelling.", BtcAttestTxValidator.FormRefusal(tx, Tip + 1));
            }
            finally { Globals.SlashBurnHeight = priorBurn; }
        }
    }
}
