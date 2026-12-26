using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Random pools mixed from every shape that has kept rows out of a proposal so far, with honest rows of each lane, proposed
    /// several times on a clock as fast as this one and four times slower (each proposal's taken rows then leave the pool, as a
    /// block takes them). What must hold in every pool:
    /// <list type="bullet">
    /// <item>an honest row of each lane (a payment, a token transfer, an owner's Recover()) is proposed within N proposals,
    /// where N is 1 and one more for each block's worth (by its lane's own part of the room and of the full checks at this
    /// clock) of valid rows of its lane the pool held ahead of it: hostile rows that fail, wait or are dead count for
    /// nothing;</item>
    /// <item>a sender whose payments its balance covers each alone but not together has one of them proposed within the
    /// payments lane's N (the block's debit is then applied, so the others are found dead);</item>
    /// <item>while dead rows wait, fewer wait after each proposal;</item>
    /// <item>no proposal is empty while a valid row waits.</item>
    /// </list>
    /// Finality votes are not in these pools (they need seats in force): FinalityTests.FinalityVotes_AreTakenOnlyAsTheirWriterGivesThem
    /// puts 32 of them beside payments. A few pools run in the suite; <c>VFX_PROPOSAL_POOLS</c> sets how many for a long run by hand.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ProposalGeneratorTests : IDisposable
    {
        private const long Gate = 1000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly (long Recover, long TypeDefined) _priorHeights;
        private readonly Func<long> _priorClock = TransactionData.ProposalMilliseconds;
        private readonly (Action<Transaction>? Precheck, Func<Transaction, string?>? Refusal, Action? Removed, Action<Transaction>? Checking) _priorSeams =
            (TransactionData.PrecheckingForTests, TransactionData.FullCheckRefusalForTests, MempoolEvictionUtility.NoteRemovedForTests, TransactionData.FullCheckingForTests);

        public ProposalGeneratorTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"proposal_generator_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorHeights = (Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight);
            Globals.ReserveRecoverRulesHeight = Gate;
            Globals.TypeDefinedFieldsHeight = long.MaxValue; // a payment's Data may read as a creation
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.LastBlock = _priorLastBlock;
            (Globals.ReserveRecoverRulesHeight, Globals.TypeDefinedFieldsHeight) = _priorHeights;
            TransactionData.ProposalMilliseconds = _priorClock;
            (TransactionData.PrecheckingForTests, TransactionData.FullCheckRefusalForTests, MempoolEvictionUtility.NoteRemovedForTests, TransactionData.FullCheckingForTests) = _priorSeams;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private sealed record Key(PrivateKey Priv, string Pub, string Address);

        private static Key NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Key(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static Key Funded(decimal balance = 1000M)
        {
            var k = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = balance, Nonce = 0 });
            return k;
        }

        private static Transaction Signed(Transaction tx, Key by)
        {
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Priv, by.Pub);
            tx.TransactionRating = TransactionRating.A;
            return tx;
        }

        private static Transaction Payment(Key from, long at, int pad = 0, decimal amount = 1M) => Signed(new Transaction
        {
            FromAddress = from.Address, ToAddress = NewKey().Address, Amount = amount.ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX, Timestamp = at,
            Data = pad == 0 ? null : JsonConvert.SerializeObject(new { Pad = Enumerable.Repeat(0, pad / 2) }),
        }, from);

        private static void Token(string uid) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = uid, MinterAddress = "xMinter", OwnerAddress = "xMinter", ContractData = "x",
            TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { ContractOwner = "xMinter", TokenName = "T", TokenTicker = "T", TokenMintable = true, DecimalPlaces = 2 },
        });

        private static Key Holder(string token)
        {
            var k = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei
            {
                Key = k.Address, Balance = 10M, Nonce = 0,
                TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount(token, "T", "T", 10M, 2, 0) },
            });
            return k;
        }

        private static Transaction TokenTransfer(Key from, string token, long at)
        {
            var to = NewKey().Address;
            return Signed(new Transaction
            {
                FromAddress = from.Address, ToAddress = to, Amount = 0M, Nonce = 0, TransactionType = TransactionType.FTKN_TX, Timestamp = at,
                Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = token, FromAddress = from.Address, ToAddress = to, Amount = 1M }),
            }, from);
        }

        private static (Key Vault, string Address, Key Recovery) NewReserve()
        {
            Key vault;
            string address;
            do { vault = NewKey(); address = ReserveAccount.GetHumanAddress(vault.Pub); } while (!address.StartsWith("xRBX", StringComparison.Ordinal));
            var recovery = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = address, Balance = 1000M, Nonce = 0, RecoveryAccount = recovery.Address });
            return (vault, address, recovery);
        }

        private static Transaction Recover((Key Vault, string Address, Key Recovery) r, long signedAt, long at)
        {
            var sig = SignatureService.CreateSignature($"{signedAt}{r.Recovery.Address}", r.Recovery.Priv, r.Recovery.Pub);
            return Signed(new Transaction
            {
                FromAddress = r.Address, ToAddress = "Reserve_Base", Amount = 0M, Nonce = 0, TransactionType = TransactionType.RESERVE, Timestamp = at,
                Data = JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = r.Recovery.Address, RecoverySigScript = sig, SignatureTime = signedAt }),
            }, r.Vault);
        }

        /// <summary>Put in the pool and counted as the mempool counts what it takes (its size, so that its removal costs time; its facts).</summary>
        private static void Pooled(Transaction tx)
        {
            Assert.NotNull(TransactionData.GetPool().InsertSafe(tx));
            MempoolEvictionUtility.NoteInserted(tx);
        }

        private static bool InPool(Transaction tx) => TransactionData.GetPool().Exists(x => x.Hash == tx.Hash);

        /// <summary>The shapes; each adds rows of one kind to the pool.</summary>
        private enum Shape { PastTheirHour, BrokeWithDenseData, ReadAsAMintOfAWaitingCall, RefusedByARuleNoPrecheckKnows, ExpiredRecovers, OtherReservesRecovers, LargePayments, ManySenders, PaymentsTooMuchTogether, ReserveSendsUnderTheirFloor }

        [Theory]
        [InlineData(1.0)]
        [InlineData(4.0)]
        public async Task RandomPools_KeepEveryLanesHonestRowsAndShrinkTheDead(double slower)
        {
            var pools = int.TryParse(Environment.GetEnvironmentVariable("VFX_PROPOSAL_POOLS"), out var n) ? n : 1;
            var first = int.TryParse(Environment.GetEnvironmentVariable("VFX_PROPOSAL_FIRST_POOL"), out var f) ? f : 0;
            for (var p = first; p < first + pools; p++)
                await OnePool(new Random(1022 * 7 + p * 31 + (int)slower), slower, p);
        }

        private async Task OnePool(Random random, double slower, int pool)
        {
            // Each pool in stores of its own, the last pool's removed: a long run keeps one pool's stores at a time.
            try { DbContext.CloseDB(); } catch { }
            if (Globals.CustomPath is { } last && last != _tempRoot && last.StartsWith(_tempRoot, StringComparison.Ordinal))
                try { Directory.Delete(last, recursive: true); } catch (IOException) { } // left to the run's end
            Globals.CustomPath = Path.Combine(_tempRoot, $"pool{pool}x{slower}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(Globals.CustomPath);
            DbContext.Initialize();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            CandidateFacts.ForgetAllForTests();
            Globals.LastBlock = new Block { Height = Gate + 1, Hash = $"pool{pool}" };
            long clock = 0;
            long Cost(double ms) => (long)Math.Max(1, ms * slower);
            TransactionData.ProposalMilliseconds = () => Interlocked.Read(ref clock);
            TransactionData.PrecheckingForTests = _ => Interlocked.Add(ref clock, Cost(0.25));
            MempoolEvictionUtility.NoteRemovedForTests = () => Interlocked.Add(ref clock, Cost(0.5));
            // Rows the full check refuses for a reason no precheck knows (a rule of the test); they stay in the pool.
            var refused = new HashSet<string>();
            TransactionData.FullCheckingForTests = _ => Interlocked.Add(ref clock, Cost(6)); // every full check, whatever it finds
            TransactionData.FullCheckRefusalForTests = tx => refused.Contains(tx.Hash) ? "refused by a rule of the test" : null;
            var refusedToken = "0123456789abcdef0123456789ab" + pool.ToString("x4") + ":1";
            var waitingCall = "0123456789abcdef0123456789ac" + pool.ToString("x4") + ":1";
            var honestToken = "0123456789abcdef0123456789ad" + pool.ToString("x4") + ":1";
            foreach (var t in new[] { refusedToken, waitingCall, honestToken }) Token(t);

            var now = TimeUtil.GetTime();
            var dead = new List<Transaction>();
            var together = new List<(string Sender, List<Transaction> Payments)>();
            var validAhead = new Dictionary<MempoolSizeUtility.Lane, List<Transaction>> { [MempoolSizeUtility.Lane.Priority] = new(), [MempoolSizeUtility.Lane.Payments] = new(), [MempoolSizeUtility.Lane.Rest] = new() };
            foreach (var shape in Enum.GetValues<Shape>().Where(shape => random.Next(3) > 0 || shape == Shape.PaymentsTooMuchTogether))
            {
                var count = random.Next(5, 30);
                for (var i = 0; i < count; i++)
                    switch (shape)
                    {
                        case Shape.PastTheirHour:
                            { var tx = Payment(Funded(), now - Globals.MaxTxAgeSeconds - 500 + i, pad: random.Next(0, 2) * 20_000); Pooled(tx); dead.Add(tx); }
                            break;
                        case Shape.BrokeWithDenseData:
                            {
                                var k = Funded(10M);
                                var tx = Payment(k, now - 400 + i, pad: 20_000);
                                Pooled(tx);
                                var row = StateData.GetSpecificAccountStateTrei(k.Address)!;
                                row.Balance = 0.0001M;
                                StateData.GetAccountStateTrei().UpdateSafe(row);
                                dead.Add(tx);
                            }
                            break;
                        case Shape.ReadAsAMintOfAWaitingCall:
                            {
                                var k = Funded();
                                var tx = Signed(new Transaction
                                {
                                    FromAddress = k.Address, ToAddress = NewKey().Address, Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX, Timestamp = now - 300 + i,
                                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = waitingCall, Pad = new string('p', 2_000) } }),
                                }, k);
                                Pooled(tx);
                            }
                            break;
                        case Shape.RefusedByARuleNoPrecheckKnows:
                            { var tx = TokenTransfer(Holder(refusedToken), refusedToken, now - 350 + i); refused.Add(tx.Hash); Pooled(tx); }
                            break;
                        case Shape.ExpiredRecovers:
                            { var tx = Recover(NewReserve(), now - 700, now - 500 + i); Pooled(tx); dead.Add(tx); }
                            break;
                        case Shape.OtherReservesRecovers:
                            { var tx = Recover(NewReserve(), now - 10, now - 450 + i); Pooled(tx); validAhead[MempoolSizeUtility.Lane.Priority].Add(tx); }
                            break;
                        case Shape.LargePayments:
                            { var tx = Payment(Funded(), now - 250 + i, pad: 26_000); Pooled(tx); validAhead[MempoolSizeUtility.Lane.Payments].Add(tx); }
                            break;
                        case Shape.ManySenders:
                            { var tx = Payment(Funded(), now - 200 + i); Pooled(tx); validAhead[MempoolSizeUtility.Lane.Payments].Add(tx); }
                            break;
                        case Shape.ReserveSendsUnderTheirFloor:
                            {
                                // A reserve's send, its balance then lowered by another of its transactions: less than 0.5 VFX would be left.
                                var r = NewReserve();
                                var tx = Signed(new Transaction
                                {
                                    FromAddress = r.Address, ToAddress = NewKey().Address, Amount = (1M).ToNormalizeDecimal(), Nonce = 0, TransactionType = TransactionType.TX,
                                    Timestamp = now - 420 + i, UnlockTime = TimeUtil.GetReserveTime(), Data = random.Next(2) == 0 ? null : JsonConvert.SerializeObject(new { Pad = Enumerable.Repeat(0, 10_000) }),
                                }, r.Vault);
                                Pooled(tx);
                                var row = StateData.GetSpecificAccountStateTrei(r.Address)!;
                                row.Balance = 1.2M;
                                StateData.GetAccountStateTrei().UpdateSafe(row);
                                dead.Add(tx);
                            }
                            break;
                        case Shape.PaymentsTooMuchTogether:
                            if (i % 3 == 0)
                            {
                                // Two or three payments of 3 from a balance of 5: each is covered alone, not together.
                                var k = Funded(10M);
                                var group = Enumerable.Range(0, 2 + random.Next(2)).Select(j => Payment(k, now - 150 + i + j, amount: 3M)).ToList();
                                foreach (var tx in group) Pooled(tx);
                                var row = StateData.GetSpecificAccountStateTrei(k.Address)!;
                                row.Balance = 5M;
                                StateData.GetAccountStateTrei().UpdateSafe(row);
                                together.Add((k.Address, group));
                                validAhead[MempoolSizeUtility.Lane.Payments].Add(group[0]);
                            }
                            break;
                    }
            }
            // A call that names the contract the payments above read as minting, and stays waiting (refused for now).
            { var call = TokenTransfer(Holder(waitingCall), waitingCall, now - 600); refused.Add(call.Hash); Pooled(call); }

            // Honest rows of each lane.
            var honestPayment = Payment(Funded(), now - 30);
            var honestTransfer = TokenTransfer(Holder(honestToken), honestToken, now - 30);
            var owners = Recover(NewReserve(), now - 5, now - 20);
            foreach (var tx in new[] { honestPayment, honestTransfer, owners }) Pooled(tx);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            // N: one proposal, and one more for each block's worth of valid rows of its lane ahead of it (its lane's own part of
            // the room, and of the full checks this clock lets the part's time make).
            int Within(MempoolSizeUtility.Lane lane, Transaction honest)
            {
                var ahead = validAhead[lane];
                var byRoom = ahead.Sum(MempoolSizeUtility.CandidateBytes) / (double)MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, lane);
                var byTime = ahead.Count / Math.Max(1.0, MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / (double)Cost(6.5));
                return 1 + (int)Math.Ceiling(Math.Max(byRoom, byTime));
            }
            var due = new Dictionary<Transaction, int>
            {
                [honestPayment] = Within(MempoolSizeUtility.Lane.Payments, honestPayment),
                [honestTransfer] = Within(MempoolSizeUtility.Lane.Rest, honestTransfer),
                [owners] = Within(MempoolSizeUtility.Lane.Priority, owners),
            };
            var takenAt = new Dictionary<Transaction, int>();
            var senderServedAt = new Dictionary<string, int>(StringComparer.Ordinal);
            var togetherDue = Within(MempoolSizeUtility.Lane.Payments, honestPayment);

            var deadBefore = dead.Count(InPool);
            for (var proposal = 1; proposal <= Math.Max(due.Values.Max(), togetherDue); proposal++)
            {
                Globals.LastBlock = new Block { Height = Gate + 1, Hash = $"pool{pool}-{proposal}" };
                var chosen = await TransactionData.ProcessTxPool();
                var hashes = chosen.Select(t => t.Hash).ToHashSet();
                foreach (var (tx, _) in due.Where(d => hashes.Contains(d.Key.Hash) && !takenAt.ContainsKey(d.Key)).ToList()) takenAt[tx] = proposal;
                // A valid row waited (an honest one, until taken): the proposal is not empty.
                if (due.Keys.Any(h => !takenAt.ContainsKey(h) || takenAt[h] == proposal))
                    Assert.True(chosen.Count > 0, $"pool {pool}, x{slower}, proposal {proposal}: empty");
                // What a block takes leaves the pool, and what it debits of those senders is applied.
                foreach (var (sender, payments) in together)
                    foreach (var p in payments.Where(p => hashes.Contains(p.Hash)))
                    {
                        senderServedAt.TryAdd(sender, proposal);
                        var row = StateData.GetSpecificAccountStateTrei(sender)!;
                        row.Balance -= p.Amount + p.Fee;
                        StateData.GetAccountStateTrei().UpdateSafe(row);
                    }
                foreach (var t in chosen) TransactionData.GetPool().DeleteManySafe(x => x.Hash == t.Hash);
                var deadNow = dead.Count(InPool);
                if (deadBefore > 0)
                    Assert.True(deadNow < deadBefore, $"pool {pool}, x{slower}, proposal {proposal}: {deadNow} dead of {deadBefore} still waiting");
                deadBefore = deadNow;
            }
            foreach (var (sender, _) in together)
                Assert.True(senderServedAt.TryGetValue(sender, out var at) && at <= togetherDue, $"pool {pool}, x{slower}: a sender of payments covered alone, not together, served in proposal {(senderServedAt.TryGetValue(sender, out var a) ? a : 0)}, due within {togetherDue}");
            foreach (var (tx, within) in due)
                Assert.True(takenAt.TryGetValue(tx, out var at) && at <= within, $"pool {pool}, x{slower}: {tx.TransactionType} taken in proposal {(takenAt.TryGetValue(tx, out var a) ? a : 0)}, due within {within}");
        }
    }
}
