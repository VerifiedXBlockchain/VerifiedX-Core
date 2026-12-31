using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a payment paid back to its vault's own keys is worked out once and kept from one booking of the payment to the next, for as
    /// long as neither its outputs nor whose keys their scripts are change.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private sealed class BookingRules : IDisposable
        {
            private readonly (long, long, long) _prior = (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight);
            public BookingRules() => (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1);
            public void Dispose() => (Globals.OrphanedPaymentBookingHeight, Globals.SignedPaymentSettlesHeight, Globals.VaultShortfallSharedFromStartHeight) = _prior;
        }

        private static string DataOutput(int n) => new Script(OpcodeType.OP_RETURN, Op.GetPushOp(new[] { (byte)(n >> 8), (byte)n })).ToHex();

        private static VaultDepositScriptRow KeyBefore(string uid, string script, int generation) =>
            new() { SmartContractUID = uid, ScriptHex = script, Generation = generation, RetiredAtVfxHeight = 1 };

        /// <summary>
        /// A vault with <paramref name="keys"/> keys before its own, a withdrawal request that is on the chain and not paid, and a kept payment with
        /// <paramref name="outputs"/> outputs and a change to the vault, which pays <paramref name="pays"/> to the request's address. What books it for the request.
        /// </summary>
        private async Task<(string Uid, string Txid, Func<VfxTx> Booking)> BookingOfManyOutputs(int outputs, int keys, long pays = 0)
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var uid = vault.Uid;
            await OwnerBalanceHeld(uid, vault.Script);
            var request = Request(uid, 150_000, 800); // made before Bitcoin shows the payment, its fee as high as the payment's
            await MineAndReport(Pay(vault.Script, 2_000_000));
            var coin = Assert.Single(BtcAttestStore.FreeCoinsOf(uid));
            var payment = Spending(coin, Enumerable.Range(0, outputs).Select(i => (Script.FromHex(DataOutput(i)), 0L)).Append((vault.Script, 1_880_000L - pays))
                .Concat(pays > 0 ? new[] { (Destination, pays) } : Array.Empty<(Script, long)>()).ToArray());
            await MineAndReport(payment);
            var txid = payment.GetHash().ToString();
            Assert.NotNull(BtcAttestStore.Payment(txid, uid));
            await ValidThenApply(Next(retry: false), request);
            Assert.NotEqual(VaultWithdrawalState.Settled, Row(request, uid).State);
            foreach (var some in Enumerable.Range(0, keys).Chunk(1_000))
            {
                Assert.True(BtcAttestStore.Db.BeginTrans());
                foreach (var i in some) BtcAttestStore.SaveScript(KeyBefore(uid, BookingAddress(0x100000 + i), -1 - i));
                BtcAttestStore.Db.Commit();
            }
            await Apply(Tip + 1);
            var message = BtcPaymentBookingAttest.Message(uid, txid, request.Hash);
            var words = Signers.Take(3).OrderBy(v => v.Address, StringComparer.Ordinal).Select(v => new BtcPaymentBooking.Attestation
            {
                ValidatorAddress = v.Address, Signature = VerifiedXCore.Services.SignatureService.CreateSignature(message, v.Key, v.Pub),
            }).ToList();
            return (uid, txid, () => BtcPaymentBooking.Create(request, uid, txid, words, onChain: true));
        }

        private static string? Judged(VfxTx booking, bool admission, out BtcPaymentBooking.Plan? plan)
        {
            Assert.True(BtcPaymentBooking.TryParse(booking.Data, out var read, out var error), error);
            using var keys = VaultKeyCheckReads.Open();
            using var figures = VaultFigureReads.Open(admission: admission);
            return BtcPaymentBooking.Refusal(read!, Tip + 1, out plan, admission: admission);
        }

        /// <summary>Key rows asked for one by one, and keys read as whole lists of a vault.</summary>
        private static (long Rows, long Lists) KeyReads => (BtcAttestStore.ScriptRowCallsForTests, BtcAttestStore.ScriptRowsForVaultCallsForTests);

        [Theory]
        [InlineData(7_600, 8_000)] // more keys than outputs: each output is looked up
        [InlineData(7_600, 500)]   // fewer: the keys are listed
        public async Task PaidBack_ABookingAfterTheFirst_LooksUpNoOutput(int outputs, int keys)
        {
            using var rules = new BookingRules();
            var (uid, txid, booking) = await BookingOfManyOutputs(outputs, keys);
            const string why = "does not pay withdrawal request";
            async Task<(long Rows, long Lists)> Reads(Func<Task<string?>> judge)
            {
                var before = KeyReads;
                Assert.Contains(why, await judge());
                return (KeyReads.Rows - before.Rows, KeyReads.Lists - before.Lists);
            }
            Task<string?> Admitted() => Task.FromResult(Judged(booking(), admission: true, out _));
            async Task<string?> InABlock()
            {
                var (taken, reason) = await InPeerBlock(Minter, booking());
                Assert.False(taken);
                return reason;
            }
            var first = await Reads(Admitted);
            if (keys > outputs) Assert.InRange(first.Rows, outputs, outputs + 50); else Assert.InRange(first.Lists, 1, 3);
            // What is left are the keys of the coins it spent, the same few for any payment.
            foreach (var judge in new Func<Task<string?>>[] { Admitted, InABlock, Admitted, InABlock })
            {
                var again = await Reads(judge);
                Assert.InRange(again.Rows, 0, 10);
                Assert.Equal(0, again.Lists);
            }
            // The keys of other vaults, and a key of its own that the payment does not pay, are saved in between.
            for (var i = 0; i < 3; i++)
            {
                BtcAttestStore.SaveScript(KeyBefore(i == 1 ? uid : "another", BookingAddress(0x900000 + i), -9_000 - i));
                if (i > 0) BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db); // and the index of the keys is brought up to date with them
                Assert.InRange((await Reads(i == 2 ? InABlock : Admitted)).Rows, 0, 10);
            }
        }

        /// <summary>The same for the payments that held withdrawals wait for, which each booking on the vault asks for: worked out for the first, and not again at the next tip.</summary>
        [Fact]
        public async Task PaidBack_OfThePaymentsHeldWithdrawalsWaitFor_IsKeptFromTipToTip()
        {
            using var rules = new BookingRules();
            const int held = 4, outputs = 30;
            var (uid, _, booking) = await BookingOfManyOutputs(12, 40);
            var addresses = Enumerable.Range(0, held).Select(i => BookingAddress(0x700000 + i)).ToArray();
            using (StateWriteContext.WritingAt(Tip))
                for (var i = 0; i < held; i++)
                {
                    BtcAttestStore.SavePayment(BookingPayment(uid, 5_000 + i, 100, Tip,
                        Enumerable.Range(0, outputs).Select(o => (BookingAddress(0x800000 + 1_000 * i + o), 600L)).Append((addresses[i], 50_000L)).ToArray()));
                    BtcAttestStore.SaveWithdrawal(HeldForBooking(uid, $"held{i}", addresses[i], 51_000));
                }
            async Task<long> Reads()
            {
                var before = KeyReads.Rows;
                Assert.Contains("does not pay withdrawal request", Judged(booking(), admission: true, out _));
                var reads = KeyReads.Rows - before;
                await Apply(Tip + 1);
                return reads;
            }
            Assert.InRange(await Reads(), held * outputs, held * outputs + 60);
            for (var tip = 0; tip < 3; tip++) Assert.InRange(await Reads(), 0, 20);
            Assert.All(BtcWithdrawals.AwaitedPayments(uid, Tip + 1, null).Values, left => Assert.Equal(outputs * 600 + 51_000, left));
            // One of its outputs pays a key that is the vault's from now on.
            BtcAttestStore.SaveScript(KeyBefore(uid, BookingAddress(0x800000 + 1_000), -7_000));
            Assert.Equal(new[] { outputs * 600L + 50_400, outputs * 600L + 51_000 }, BtcWithdrawals.AwaitedPayments(uid, Tip + 1, null).Values.Distinct().OrderBy(l => l));
        }

        [Fact]
        public async Task PaidBack_AKeySavedAndAPaymentWrittenAnew_AreInTheNextBooking()
        {
            using var rules = new BookingRules();
            var (uid, txid, booking) = await BookingOfManyOutputs(40, 60, pays: 20_000);
            var spent = BtcAttestStore.Payment(txid, uid)!.InputSats;
            // More is owed than the vault holds, so a payment's share goes by what the kept one took out.
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            VaultLedgerStore.Append(state, new SmartContractStateTreiTokenizationTX { FromAddress = Minter.Address, ToAddress = "-", Amount = -3M });
            SmartContractStateTrei.UpdateSmartContract(state);
            var asked = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Waiting).Concat(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned)).Single(r => r.AmountSats == 150_000);
            asked.ShortfallShareSats = 0;
            var shares = new HashSet<long>();
            void Left(long sats)
            {
                var payment = BtcAttestStore.Payment(txid, uid)!;
                foreach (var admission in new[] { true, false, true })
                {
                    using var keys = VaultKeyCheckReads.Open();
                    using var figures = VaultFigureReads.Open(admission: admission);
                    Assert.Equal(sats, BtcWithdrawals.LeftTheVault(uid, payment.InputSats, payment.Outputs, null));
                }
                // And what a booking is judged by is what it is with nothing kept.
                var kept = (Judged(booking(), true, out _), BtcWithdrawals.ShareOfVouched(asked, payment, Tip + 1, null));
                VaultFigureReads.OffForTests = true;
                try { Assert.Equal((Judged(booking(), true, out _), BtcWithdrawals.ShareOfVouched(asked, payment, Tip + 1, null)), kept); }
                finally { VaultFigureReads.OffForTests = false; }
                shares.Add(kept.Item2);
            }
            Left(spent - 1_860_000);
            // An address the payment pays becomes the vault's own, then another vault's.
            var address = Destination.ToHex();
            BtcAttestStore.SaveScript(KeyBefore(uid, address, -5_000));
            Left(spent - 1_880_000);
            BtcAttestStore.SaveScript(KeyBefore("another", address, 1));
            Left(spent - 1_860_000);
            // Its row is deleted while a check is open that has looked it up already: what that check knew is not what is kept.
            BtcAttestStore.SaveScript(KeyBefore(uid, address, -5_000));
            using (VaultKeyCheckReads.Open())
            {
                var outputs = BtcAttestStore.Payment(txid, uid)!.Outputs;
                Assert.Equal(1_860_000, BtcWithdrawals.ChangeToItsVault(uid, outputs, outputs.Single(o => o.Sats == 20_000), null, out _));
                Assert.Equal(20_000, BtcWithdrawals.ChangeToItsVault(uid, outputs, outputs.Single(o => o.Sats == 1_860_000), null, out _));
                BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Delete(address);
                Assert.Equal(20_000, BtcWithdrawals.LeftTheVault(uid, 1_880_000, outputs, null));
            }
            Left(spent - 1_860_000);
            // The same again in a transaction: seen inside it at once, by nobody once it is taken back.
            Assert.True(BtcAttestStore.Db.BeginTrans());
            BtcAttestStore.SaveScript(KeyBefore(uid, address, -5_000));
            Left(spent - 1_880_000);
            DbContext.Rollback(nameof(PaidBack_AKeySavedAndAPaymentWrittenAnew_AreInTheNextBooking));
            Left(spent - 1_860_000);
            // The payment's row with other coins, other amounts and other scripts.
            var row = BtcAttestStore.Payment(txid, uid)!;
            row.InputSats += 700;
            BtcAttestStore.SavePayment(row);
            Left(row.InputSats - 1_860_000);
            var change = row.Outputs.Single(o => o.Sats == 1_860_000);
            change.Sats -= 300;
            BtcAttestStore.SavePayment(row);
            Left(row.InputSats - 1_859_700);
            change.ScriptHex = BookingAddress(77);
            BtcAttestStore.SavePayment(row);
            Left(row.InputSats);
            Assert.True(shares.Count > 2, string.Join(", ", shares)); // the shares differ with it
        }

        private const long PaidBackCoins = 1_000_000_000;

        private static long PaidBackOf(IReadOnlyList<BtcTxOutput> outputs) => PaidBackCoins - BtcWithdrawals.LeftTheVault("vault-a", PaidBackCoins, outputs, null);

        /// <summary>Ten outputs to addresses that are nobody's keys, and these after them.</summary>
        private static BtcTxOutput[] TenAnd(params (string Script, long Sats)[] last) =>
            Enumerable.Range(0, 10).Select(i => (BookingAddress(0x600000 + i), 600L)).Concat(last).Select(o => new BtcTxOutput { ScriptHex = o.Item1, Sats = o.Item2 }).ToArray();

        /// <summary>Outputs that do something once, when they are gone through for the first time after key rows were read.</summary>
        private sealed class OutputsWithAWrite : IReadOnlyList<BtcTxOutput>
        {
            private readonly BtcTxOutput[] _outputs;
            private readonly (long, long) _before = KeyReads;
            private Action? _write;
            public OutputsWithAWrite(BtcTxOutput[] outputs, Action write) => (_outputs, _write) = (outputs, write);
            public bool Written => _write == null;
            public int Count => _outputs.Length;
            public BtcTxOutput this[int index] => _outputs[index];
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            public IEnumerator<BtcTxOutput> GetEnumerator()
            {
                if (_write is { } write && KeyReads != _before)
                {
                    _write = null;
                    write();
                }
                return ((IEnumerable<BtcTxOutput>)_outputs).GetEnumerator();
            }
        }

        [Theory]
        [InlineData("saved")]
        [InlineData("another vault's")]
        [InlineData("deleted")]
        public async Task PaidBack_AKeyWrittenWhileItIsWorkedOut_IsInTheNextAnswer(string write)
        {
            await Start();
            string own = BookingAddress(1), written = BookingAddress(2);
            BtcAttestStore.SaveScript(KeyBefore("vault-a", own, 1));
            if (write != "saved") BtcAttestStore.SaveScript(KeyBefore("vault-a", written, 2));
            var outputs = TenAnd((own, 5_000), (written, 900));
            var during = new OutputsWithAWrite(outputs, () =>
            {
                if (write == "deleted") BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Delete(written);
                else BtcAttestStore.SaveScript(KeyBefore(write == "saved" ? "vault-a" : "vault-b", written, 3));
            });
            Assert.Contains(PaidBackOf(during), new[] { 5_000L, 5_900L }); // as before the write or after it
            Assert.True(during.Written);
            Assert.Equal(write == "saved" ? 5_900 : 5_000, PaidBackOf(outputs));
        }

        /// <summary>A key's row is written, then others are saved, and nobody asks in between: the first write is not to be taken for one of theirs.</summary>
        [Theory]
        [InlineData("deleted", 1)]
        [InlineData("saved in a transaction", 1)]
        [InlineData("saved", 10_001)] // more than are noted
        public async Task PaidBack_AKeyWrittenBeforeOthersAreSaved_IsInTheNextAnswer(string write, int others)
        {
            await Start();
            string own = BookingAddress(1), written = BookingAddress(2);
            BtcAttestStore.SaveScript(KeyBefore("vault-a", own, 1));
            if (write == "deleted") BtcAttestStore.SaveScript(KeyBefore("vault-a", written, 2));
            var outputs = TenAnd((own, 5_000), (written, 900));
            Assert.Equal(write == "deleted" ? 5_900 : 5_000, PaidBackOf(outputs));
            if (write == "deleted") BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Delete(written);
            else if (write == "saved") BtcAttestStore.SaveScript(KeyBefore("vault-a", written, 2));
            else
            {
                Assert.True(BtcAttestStore.Db.BeginTrans());
                BtcAttestStore.SaveScript(KeyBefore("vault-a", written, 2));
                Assert.True(BtcAttestStore.Db.Commit());
            }
            for (var i = 0; i < others; i++) BtcAttestStore.SaveScript(KeyBefore("another", BookingAddress(0x500000 + i), i));
            Assert.Equal(write == "deleted" ? 5_000 : 5_900, PaidBackOf(outputs));
        }

        [Fact]
        public async Task PaidBack_WhatAnOpenTransactionReads_IsKeptForNobody()
        {
            await Start();
            string own = BookingAddress(1), written = BookingAddress(2);
            BtcAttestStore.SaveScript(KeyBefore("vault-a", own, 1));
            var outputs = TenAnd((own, 5_000), (written, 900));
            static void OnAnother(Action work)
            {
                var thread = new Thread(() => work()) { IsBackground = true };
                thread.Start();
                Assert.True(thread.Join(30_000));
            }
            long elsewhere = 0;
            Assert.True(BtcAttestStore.Db.BeginTrans());
            try
            {
                Assert.Equal(5_000, PaidBackOf(outputs)); // from here on it has the keys as they are now
                OnAnother(() => BtcAttestStore.SaveScript(KeyBefore("vault-a", written, 2)));
                Assert.Equal(5_000, PaidBackOf(outputs));
                OnAnother(() => elsewhere = PaidBackOf(outputs));
            }
            finally { BtcAttestStore.Db.Rollback(); }
            Assert.Equal(5_900, elsewhere);
            Assert.Equal(5_900, PaidBackOf(outputs));
        }

        /// <summary>Payments alike but for one amount, one script, or where a script ends and the next output begins.</summary>
        [Fact]
        public async Task PaidBack_PaymentsThatAreNearlyTheSame_EachHaveTheirOwn()
        {
            await Start();
            string own = BookingAddress(1), other = BookingAddress(2);
            BtcAttestStore.SaveScript(KeyBefore("vault-a", own, 1));
            const string text = "0000";
            var asSats = BitConverter.ToInt64(System.Text.Encoding.Unicode.GetBytes(text)); // an amount whose bytes are this text's
            Assert.Equal(5_000, PaidBackOf(TenAnd((own, 5_000), (other, 700))));
            Assert.Equal(5_001, PaidBackOf(TenAnd((own, 5_001), (other, 700))));
            Assert.Equal(700, PaidBackOf(TenAnd((other, 5_000), (own, 700))));
            Assert.Equal(5_000, PaidBackOf(TenAnd((own, 5_000), (other, asSats))));
            Assert.Equal(0, PaidBackOf(TenAnd((own + text + other, 5_000))));
        }

        /// <summary>
        /// Against the sum over all the vault's keys, over keys saved, saved anew, given to another vault, deleted and wiped, payments written, claimed, dropped and
        /// changed, in transactions that are committed or taken back, while other threads ask. What they are told was so at some moment while they asked.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task PaidBack_IsWhatEveryKeyReadAnewGives(int seed)
        {
            await Start();
            const int steps = 260;
            var random = new Random(seed);
            var db = BtcAttestStore.Db;
            var vaults = new[] { "vault-a", "VAULT-A", "vault-b" };
            var scripts = Enumerable.Range(0, 24).Select(BookingAddress).ToArray();
            var payments = Enumerable.Range(0, 6).Select(n => BookingPayment(vaults[n % 3], n, 100, Tip,
                Enumerable.Range(0, 6 + 4 * n).Select(i => (random.Next(4) == 0 ? scripts[random.Next(24)].ToUpperInvariant() : scripts[random.Next(24)], (long)random.Next(1, 5_000))).ToArray())).ToArray();
            foreach (var payment in payments) BtcAttestStore.SavePayment(payment);
            // Kept large enough to be looked up one by one as well as listed.
            for (var i = 0; i < 40; i++) BtcAttestStore.SaveScript(KeyBefore("vault-b", BookingAddress(500 + i), i));
            var fixedOutputs = payments.Select(p => p.Outputs.ToList()).ToArray(); // of the threads, whatever becomes of the rows

            var owner = new Dictionary<string, string>(StringComparer.Ordinal);
            long[] Expected() => (from v in vaults from outputs in fixedOutputs
                select outputs.Where(o => owner.TryGetValue(o.ScriptHex.ToLowerInvariant(), out var of) && string.Equals(of, v, StringComparison.OrdinalIgnoreCase)).Sum(o => o.Sats)).ToArray();
            // What each question's answer is after each step. A step is begun once its answers are here, and done once every thread can read it.
            var answers = new long[steps + 2][];
            var several = new bool[steps + 2]; // more than one key written together: outputs looked up one by one can be of before and after
            answers[0] = Expected();
            var (begun, done, stop, asked) = (0, 0, false, 0L);
            const long coins = 1_000_000_000;
            long Kept(int question) => coins - BtcWithdrawals.LeftTheVault(vaults[question / payments.Length], coins, fixedOutputs[question % payments.Length], null);
            var questions = vaults.Length * payments.Length;
            var readers = Enumerable.Range(0, 3).Select(t => Task.Factory.StartNew(() =>
            {
                var of = new Random(seed * 100 + t);
                while (!Volatile.Read(ref stop))
                {
                    var question = of.Next(questions);
                    using var keys = of.Next(2) == 0 ? VaultKeyCheckReads.Open() : null;
                    using var figures = t == 0 ? null : VaultFigureReads.Open(admission: true);
                    var from = Volatile.Read(ref done);
                    var said = Kept(question);
                    var to = Volatile.Read(ref begun);
                    if (!Enumerable.Range(from, to - from + 1).Any(s => answers[s][question] == said || s > from && several[s]))
                        throw new Xunit.Sdk.XunitException($"question {question}: {said} was the answer at no step of {from} to {to}");
                    Interlocked.Increment(ref asked);
                }
            }, TaskCreationOptions.LongRunning)).ToArray();

            void InTheThread()
            {
                using var keys = random.Next(2) == 0 ? VaultKeyCheckReads.Open() : null;
                using var figures = random.Next(3) switch { 0 => VaultFigureReads.Open(), 1 => VaultFigureReads.Open(admission: true), _ => null };
                var now = Expected();
                for (var q = 0; q < questions; q++) Assert.Equal(now[q], Kept(q));
                foreach (var payment in payments)
                {
                    var row = BtcAttestStore.Payment(payment.Txid, payment.SmartContractUID)!;
                    var own = BtcAttestStore.ScriptRowsForVault(row.SmartContractUID).Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    Assert.Equal(Math.Max(0, row.InputSats - row.Outputs.Where(o => own.Contains(o.ScriptHex)).Sum(o => o.Sats)),
                        BtcWithdrawals.LeftTheVault(row.SmartContractUID, row.InputSats, row.Outputs, null));
                }
            }
            // One change of the rows, told to the model first.
            Action Change()
            {
                var script = scripts[random.Next(24)];
                var vault = vaults[random.Next(3)];
                switch (random.Next(10))
                {
                    case < 4:
                        owner[script] = vault;
                        var generation = random.Next(50);
                        return () => BtcAttestStore.SaveScript(KeyBefore(vault, random.Next(2) == 0 ? script : script.ToUpperInvariant(), generation));
                    case 4: // a key as it was but for its count of holders, or its holders
                        var (count, holders) = (random.Next(9), random.Next(2) == 0);
                        return () =>
                        {
                            if (BtcAttestStore.ScriptRow(script) is not { } key) return;
                            if (holders) key.Holders = new List<string> { $"holder{count}" };
                            key.StrandedSinceVfxHeight = count;
                            BtcAttestStore.SaveScript(key);
                        };
                    case 5: // written around the store's own methods
                        owner.Remove(script);
                        return () => db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Delete(script);
                    case 6:
                        return () => BtcAttestStore.SaveScript(KeyBefore("another", BookingAddress(900 + random.Next(9)), 1));
                    default:
                        var row = BtcAttestStore.Payment(payments[random.Next(6)].Txid, vaults[0]) ?? BtcAttestStore.Payment(payments[1].Txid, vaults[1])!;
                        switch (random.Next(4))
                        {
                            case 0: row.ClaimedByRef = row.ClaimedByRef == null ? "ref" : null; break;
                            case 1: row.Dropped = !row.Dropped; break;
                            case 2: row.InputSats += random.Next(500); break;
                            default: row.Outputs[random.Next(row.Outputs.Count)].ScriptHex = script; break;
                        }
                        return () => BtcAttestStore.SavePayment(row);
                }
            }
            try
            {
                for (var step = 1; step <= steps; step++)
                {
                    var before = new Dictionary<string, string>(owner);
                    var together = random.Next(4) == 0;
                    if (!together)
                    {
                        var write = Change();
                        answers[step] = Expected();
                        Volatile.Write(ref begun, step);
                        write();
                    }
                    else
                    {
                        var back = random.Next(2) == 0;
                        Assert.True(db.BeginTrans());
                        for (var n = random.Next(1, 4); n > 0; n--)
                        {
                            Change()();
                            InTheThread();
                        }
                        if (back) owner = before;
                        several[step] = !back;
                        answers[step] = Expected();
                        Volatile.Write(ref begun, step);
                        if (!back) { if (random.Next(2) == 0) db.Commit(); else DbContext.Commit(); }
                        else if (random.Next(2) == 0) db.Rollback(); else DbContext.Rollback(nameof(PaidBack_IsWhatEveryKeyReadAnewGives));
                    }
                    Volatile.Write(ref done, step);
                    InTheThread();
                    if (readers.Any(r => r.IsFaulted)) break;
                }
                owner.Clear();
                answers[steps + 1] = Expected();
                several[steps + 1] = true;
                Volatile.Write(ref begun, steps + 1);
                db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).DeleteAll();
                Volatile.Write(ref done, steps + 1);
                for (var q = 0; q < questions; q++) Assert.Equal(0, Kept(q));
            }
            finally { Volatile.Write(ref stop, true); }
            await Task.WhenAll(readers);
            Assert.True(asked > 100, $"{asked}");
        }
    }
}
