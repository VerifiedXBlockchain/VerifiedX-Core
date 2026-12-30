using System.Linq;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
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
    /// Fund-loss audit item 3 (Globals.ReserveRecoverRulesHeight): a reserve Recover() must carry RecoveryAddress,
    /// RecoverySigScript and SignatureTime, the carried address must be the one recorded in state, and the signature
    /// must verify. Below the height a Recover() with an empty signature, or with no SignatureTime, passes with every
    /// recovery check skipped (the hole, kept for replay); at the height a real recovery still passes.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FundLoss03_ReserveRecoverTests : IDisposable
    {
        private const long Gate = 1000;
        private const string Required = "Recover() requires RecoveryAddress, RecoverySigScript and SignatureTime.";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
        private readonly long _priorGate;
        private readonly (PrivateKey Key, string Pub) _vault;
        private readonly string _reserve;
        private readonly (PrivateKey Key, string Pub) _recovery;
        private readonly string _recoveryAddress;

        public FundLoss03_ReserveRecoverTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fl03_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            _priorGate = Globals.ReserveRecoverRulesHeight;
            Globals.ReserveRecoverRulesHeight = Gate;
            DbContext.Initialize();

            // Not every key yields the xRBX prefix (the audit's own tests hit this); keep drawing until one does.
            do
            {
                _vault = NewKey();
                _reserve = ReserveAccount.GetHumanAddress(_vault.Pub);
            } while (!_reserve.StartsWith("xRBX", StringComparison.Ordinal));
            _recovery = NewKey();
            _recoveryAddress = AccountData.GetHumanAddress(_recovery.Pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _reserve, Balance = 1000M, Nonce = 0, RecoveryAccount = _recoveryAddress });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.ReserveRecoverRulesHeight = _priorGate;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>
        /// The wallet's Recover endpoint built and pooled its Recover(); with no peer connected in these tests it says it went to
        /// nobody (ReserveRecoverWalletAnswerTests covers what it reports).
        /// </summary>
        private static void BuiltWithNoPeer(JObject answer)
        {
            var message = (string?)answer["Message"] ?? "";
            Assert.True(!(bool)answer["Success"]! && message.Contains("no peer is connected"), message);
        }

        private static (PrivateKey Key, string Pub) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            return (key, "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant());
        }

        /// <summary>A Recover() signed by the vault key; the recovery leg is whatever the caller supplies.</summary>
        private Transaction Recover(object data, decimal fee = 0.00000100M)
        {
            var tx = new Transaction
            {
                FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = 0M, Fee = fee, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(data),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _vault.Key, _vault.Pub);
            return tx;
        }

        private string RecoverySig(long sigTime, string recoveryAddress) =>
            SignatureService.CreateSignature($"{sigTime}{recoveryAddress}", _recovery.Key, _recovery.Pub);

        private static void TipBelowGate() => Globals.LastBlock = new Block { Height = Gate - 2 };
        private static void TipAtGate() => Globals.LastBlock = new Block { Height = Gate - 1 };

        /// <summary>
        /// A reserve's pending payment to its own recovery address: Recover() credited the recovery account, then wrote a
        /// copy of it read before that credit, and the payment left the supply (fifth review, round 28).
        /// </summary>
        [Fact]
        public async Task Recover_OfAPaymentToTheRecoveryAddressItself_KeepsTheAmount()
        {
            var accounts = StateData.GetAccountStateTrei();
            var reserve = accounts.FindOne(x => x.Key == _reserve);
            reserve.Balance = 900M; reserve.LockedBalance = 100M;
            accounts.UpdateSafe(reserve);
            accounts.InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 0M, LockedBalance = 100M, Nonce = 0 });
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = new string('a', 64), FromAddress = _reserve, ToAddress = _recoveryAddress, Amount = 100M,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                ConfirmTimestamp = TimeUtil.GetTime() + 86_400, UnlockTime = TimeUtil.GetTime() + 86_400, Signature = "s", Height = 1,
            });
            var sigTime = TimeUtil.GetTime();
            var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate);
            recover.Height = height;
            var applied = await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } });

            var after = accounts.FindOne(x => x.Key == _recoveryAddress);
            var left = accounts.FindOne(x => x.Key == _reserve);
            Assert.True(1000M - recover.Fee == after.Balance + left.Balance + left.LockedBalance, $"applied {applied}; recovery {after.Balance}/{after.LockedBalance}; reserve {left.Balance}/{left.LockedBalance}"); // nothing left the supply but the fee
            Assert.Equal(0M, after.LockedBalance);
        }

        /// <summary>
        /// C-199: a call-back whose pending row cannot be read on this node (its storage fails) was read as "no such row":
        /// the call-back was skipped, the block counted as applied, and the row later settled to its payee here while every
        /// other node had refunded the sender. The apply's read (GetTransactionsForApply, which the call-back uses) takes
        /// nothing but the hash, so any failure of it - LiteDB's own exceptions (a corrupt page) included - is passed on as a
        /// storage fault, and the call-back's apply reports it (StateData.CallBackReserveAccountTx: NoteApplyStepFailed).
        /// Validation's read is unchanged.
        /// </summary>
        [Fact]
        public async Task APendingRowThatCannotBeReadOnThisNode_IsAFault_NotANoSuchRow()
        {
            var priorFailedAt = StateData.BlockStartFailedAtHeight;
            var hash = new string('c', 64);
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = hash, FromAddress = _reserve, ToAddress = _recoveryAddress, Amount = 100M,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                ConfirmTimestamp = TimeUtil.GetTime() + 86_400, UnlockTime = TimeUtil.GetTime() + 86_400, Signature = "s", Height = 1,
            });
            try
            {
                ReserveTransactions.TestReadFault = () => throw new IOException("reserve store unreadable");
                Assert.Throws<IOException>(() => ReserveTransactions.GetTransactionsForApply(hash));
                ReserveTransactions.TestReadFault = () => throw new LiteDB.LiteException(0, "ENSURE: page corrupt");
                Assert.Throws<IOException>(() => ReserveTransactions.GetTransactionsForApply(hash));

                // The call-back's apply itself (the production call site): the fault is reported for the block.
                StateData.BlockStartFailedAtHeight = -1;
                var callBack = typeof(StateData).GetMethod("CallBackReserveAccountTx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)callBack.Invoke(null, new object[] { hash, false, 777L })!;
                Assert.Equal(777L, StateData.BlockStartFailedAtHeight);
            }
            finally
            {
                ReserveTransactions.TestReadFault = null;
                StateData.BlockStartFailedAtHeight = priorFailedAt;
            }
            Assert.NotNull(ReserveTransactions.GetTransactionsForApply(hash));   // read as before when nothing fails
            Assert.NotNull(ReserveTransactions.GetTransactions(hash));
        }

        /// <summary>
        /// C-199: the same for Recover() and for a row's settlement as it falls due. Recover() read a reserve's rows with
        /// every fault taken as "no rows", and settlement re-read each row with LiteDB's own exceptions (a corrupt page) not
        /// taken as this node's: Recover() swept nothing here, or the settlement counted as applied with the row left
        /// Pending, while peers moved the funds. Both reads now pass any failure on as a storage fault, which Recover()'s
        /// apply reports for the block and settlement reports as not applied cleanly (the state marked failed).
        /// </summary>
        [Fact]
        public async Task ARecoverOrSettlementWhoseRowsCannotBeRead_IsAFault_NotNothingToDo()
        {
            var priorFailedAt = StateData.BlockStartFailedAtHeight;
            var row = new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = new string('d', 64), FromAddress = _reserve, ToAddress = _recoveryAddress, Amount = 100M,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                ConfirmTimestamp = TimeUtil.GetTime() - 10, UnlockTime = TimeUtil.GetTime() - 10, Signature = "s", Height = 1,
            };
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(row);
            try
            {
                ReserveTransactions.TestReadFault = () => throw new LiteDB.LiteException(0, "ENSURE: page corrupt");
                Assert.Throws<IOException>(() => ReserveTransactions.GetTransactionList(_reserve));
                Assert.Throws<IOException>(() => ReserveTransactions.GetRowForApply(ReserveTransactions.GetReserveTransactionsDb(), row.Id));

                // Recover()'s apply (the production call site): the fault is reported for the block.
                StateData.BlockStartFailedAtHeight = -1;
                var recover = typeof(StateData).GetMethod("RecoverReserveAccountTx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                await (Task)recover.Invoke(null, new object?[] { _recoveryAddress, _reserve, "root", false, 778L, TimeUtil.GetTime(), null })!;
                Assert.Equal(778L, StateData.BlockStartFailedAtHeight);

                // The settlement as rows fall due (the production call site): not applied cleanly, the row still Pending.
                Assert.False(await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }));
            }
            finally
            {
                ReserveTransactions.TestReadFault = null;
                StateData.BlockStartFailedAtHeight = priorFailedAt;
            }
            Assert.Equal(ReserveTransactionStatus.Pending, ReserveTransactions.GetTransactions(row.Hash)!.ReserveTransactionStatus);
            Assert.Single(ReserveTransactions.GetTransactionList(_reserve), r => r.Hash == row.Hash);   // read as before when nothing fails
        }

        /// <summary>
        /// C-183: a reserve registers its recovery account once, but the check reads committed state, so two Register() of
        /// one reserve in a block both passed and the last applied replaced the first's recovery account. From the
        /// path-audit rules the block's guard (both block validators, the producer, admission) takes the first; the
        /// producer keeps the first for the block. Below the rules, history replays unchanged.
        /// </summary>
        [Fact]
        public void TwoRegistersOfOneReserveInABlock_OnlyTheFirstIsTaken()
        {
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate);
            var first = Recover(new { Function = "Register()", RecoveryAddress = _recoveryAddress });
            var second = Recover(new { Function = "Register()", RecoveryAddress = AccountData.GetHumanAddress(NewKey().Pub) });
            Assert.NotEqual(first.Hash, second.Hash);

            var state = new SameBlockDebitGuard.State { BlockHeight = height };
            Assert.True(SameBlockDebitGuard.TryRegister(first, state).Ok);
            var (ok, why) = SameBlockDebitGuard.TryRegister(second, state);
            Assert.False(ok);
            Assert.Contains("registers its recovery account more than once", why);
            Assert.False(BlockValidatorService.IsStateCorruptionSignal(why));   // a producer's fault: no restore or rebuild

            var below = new SameBlockDebitGuard.State { BlockHeight = height - 1 };
            Assert.True(SameBlockDebitGuard.TryRegister(first, below).Ok);
            Assert.True(SameBlockDebitGuard.TryRegister(second, below).Ok);
        }

        /// <summary>
        /// From the path-audit rules a reserve moves no token, and Recover() did not move them either: a reserve's token
        /// balances, and its token contracts' owner powers, were frozen for good (round 28). They go to the recovery address.
        /// </summary>
        [Fact]
        public async Task Recover_MovesTheReservesTokensAndTokenContracts()
        {
            var accounts = StateData.GetAccountStateTrei();
            var reserve = accounts.FindOne(x => x.Key == _reserve);
            reserve.TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount("tok:1", "T", "T", 50M, 2, 0) };
            accounts.UpdateSafe(reserve);
            accounts.InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 0M, Nonce = 0 });
            SmartContractStateTrei.GetSCST()!.InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = "tok:1", OwnerAddress = "someoneelse", ContractData = "x", Nonce = 0,
                TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { TokenName = "T", TokenTicker = "T", ContractOwner = _reserve, IsPaused = true },
            });
            var sigTime = TimeUtil.GetTime();
            var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate);
            recover.Height = height;
            await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } });

            Assert.Equal(50M, accounts.FindOne(x => x.Key == _recoveryAddress).TokenAccounts!.Single(t => t.SmartContractUID == "tok:1").Balance);
            Assert.Equal(0M, accounts.FindOne(x => x.Key == _reserve).TokenAccounts!.Single().Balance);
            Assert.Equal(_recoveryAddress, SmartContractStateTrei.GetSmartContractState("tok:1")!.TokenDetails!.ContractOwner);
        }

        /// <summary>
        /// A recovery takes a vault the reserve owns, or was sending, to the recovery address: this wallet's record of the vault names that
        /// address too, and keeps everything else it holds.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Recover_MakesTheRecoveryAddressTheOwnerInTheWalletsRecord(bool beingSent, bool inTurn)
        {
            var uid = Guid.NewGuid().ToString("N") + ":1";
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 0M, Nonce = 0 });
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.PlainNftContractData, MinterAddress = _reserve, OwnerAddress = _reserve,
                NextOwner = beingSent ? "xRecipient" : null, IsLocked = beingSent, Nonce = 0,
            });
            if (beingSent)
                ReserveTransactions.GetReserveTransactionsDb()!.Insert(new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = new string('b', 64), FromAddress = _reserve, ToAddress = "xRecipient", Amount = 0M,
                    TransactionType = TransactionType.NFT_TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid } }),
                    ConfirmTimestamp = TimeUtil.GetTime() + 86_400, UnlockTime = TimeUtil.GetTime() + 86_400, Signature = "s", Height = 1,
                });
            VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetDb().InsertSafe(new VerifiedXCore.Bitcoin.Models.VBTCContractV2
            {
                SmartContractUID = uid, OwnerAddress = _reserve, DepositAddress = "deposit", Balance = 2M,
            });
            var sigTime = TimeUtil.GetTime();
            var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate);
            recover.Height = height;
            var prior = (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight);
            try
            {
                if (inTurn) (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight) = (height, Math.Min(Globals.ReserveRecoverReadsEveryRowHeight, height));
                await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } });
                // Moved at the start of the blocks after it.
                if (inTurn) await StateData.UpdateTreis(new Block { Height = height + 1, StateRoot = "root", PrevHash = "recover", Transactions = new List<Transaction>() });
            }
            finally { (Globals.BlockWriteLimitHeight, Globals.ReserveRecoverReadsEveryRowHeight) = prior; }

            Assert.Equal(_recoveryAddress, SmartContractStateTrei.GetSmartContractState(uid)!.OwnerAddress);
            var record = VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(uid)!;
            Assert.Equal(_recoveryAddress, record.OwnerAddress);
            Assert.Equal((2M, "deposit"), (record.Balance, record.DepositAddress));
        }

        /// <summary>
        /// From CsReportV3RulesHeight a recovery merges the reserve's tokens only while the recovery address has room (tokens
        /// it holds first, then new ones in UID order, up to the per-address count): the rest stay on the reserve with their
        /// balances for a later Recover(), and the VFX moves whatever the tokens do. Below the height every token merged.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_Recover_MergesTheTokensThatFit_AndLeavesTheRestOnTheReserve(bool rule)
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight);
            Globals.ValidatorBondHeight = long.MaxValue;                                // no bonds in this state: the block is applied in full
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.CsReportV3RulesHeight = rule ? height : height + 1;
            try
            {
                var accounts = StateData.GetAccountStateTrei();
                var reserve = accounts.FindOne(x => x.Key == _reserve);
                reserve.TokenAccounts = new[] { "tok:e", "tok:shared", "tok:c", "tok:a", "tok:d", "tok:b" }
                    .Select(uid => TokenAccount.CreateTokenAccount(uid, "T", "T", uid == "tok:shared" ? 10M : 5M, 2, 0)).ToList();
                accounts.UpdateSafe(reserve);
                var held = Enumerable.Range(0, LedgerIntegrityRules.MaxTokenAccounts - 2).Select(i => TokenAccount.CreateTokenAccount($"fill:{i:D4}", "F", "F", 1M, 0, 0))
                    .Append(TokenAccount.CreateTokenAccount("tok:shared", "T", "T", 1M, 2, 0)).ToList();
                accounts.InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 7M, Nonce = 0, TokenAccounts = held });
                Assert.Equal(LedgerIntegrityRules.MaxTokenAccounts - 1, held.Count);

                async Task<decimal> RecoverAt(long h)
                {
                    var sigTime = TimeUtil.GetTime();
                    var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
                    recover.Height = h;
                    Assert.True(await StateData.UpdateTreis(new Block { Height = h, StateRoot = "root", Transactions = new List<Transaction> { recover } }));
                    return recover.Fee;
                }
                var fee = await RecoverAt(height);

                var to = accounts.FindOne(x => x.Key == _recoveryAddress);
                var from = accounts.FindOne(x => x.Key == _reserve);
                Assert.Equal(1007M - fee, to.Balance);                                 // the VFX once (the reserve paid the fee)
                Assert.Equal(0M, from.Balance);
                Assert.Equal(11M, to.TokenAccounts!.Single(t => t.SmartContractUID == "tok:shared").Balance);
                Assert.Equal(5M, to.TokenAccounts!.Single(t => t.SmartContractUID == "tok:a").Balance);
                var left = new[] { "tok:b", "tok:c", "tok:d", "tok:e" };
                if (rule)
                {
                    Assert.Equal(LedgerIntegrityRules.MaxTokenAccounts, to.TokenAccounts!.Count);
                    Assert.All(left, uid => Assert.Equal(5M, from.TokenAccounts!.Single(t => t.SmartContractUID == uid).Balance));
                    Assert.All(left, uid => Assert.DoesNotContain(to.TokenAccounts!, t => t.SmartContractUID == uid));

                    // Once the recovery address has sent tokens on (a transfer leaves its entry at nothing), a later
                    // Recover() makes room from those entries and moves the rest.
                    foreach (var sent in to.TokenAccounts!.Where(t => t.SmartContractUID.StartsWith("fill:", StringComparison.Ordinal)).Take(4)) sent.Balance = 0M;
                    accounts.UpdateSafe(to);
                    fee += await RecoverAt(height + 1);                                   // (a test shortcut: its fee too comes off the reserve)
                    to = accounts.FindOne(x => x.Key == _recoveryAddress);
                    from = accounts.FindOne(x => x.Key == _reserve);
                    Assert.All(left, uid => Assert.Equal(5M, to.TokenAccounts!.Single(t => t.SmartContractUID == uid).Balance));
                    Assert.All(from.TokenAccounts!, t => Assert.Equal(0M, t.Balance));
                    Assert.Equal(1007M - fee, to.Balance);
                    Assert.True(to.TokenAccounts!.Count <= LedgerIntegrityRules.MaxTokenAccounts);
                    Assert.DoesNotContain(to.TokenAccounts!, t => t.Balance == 0M);              // the emptied entries made the room
                }
                else
                {
                    Assert.Equal(LedgerIntegrityRules.MaxTokenAccounts + 4, to.TokenAccounts!.Count);   // below: every token merged
                    Assert.All(from.TokenAccounts!, t => Assert.Equal(0M, t.Balance));
                }
            }
            finally { (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight) = prior; }
        }

        /// <summary>
        /// Tokens deployed before the name limits have names of any length, and a holder's entry copies the name. A recovery
        /// address holding fifty such entries, recovering a reserve holding fifty-five more: below TokenEntryBoundHeight the
        /// merged row is too large to write, on every node, and the block's apply is incomplete (the stop). From it the address,
        /// whose entries already carry LedgerIntegrityRules.MaxTokenAccountTextChars characters, takes no new token: they stay
        /// on the reserve with their balances, the VFX moves, and every row is written.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_ARecoveryRowFullOfLongTokenNames_TakesNoMore_AndTheBlockApplies(bool rule)
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight);
            var priorFailedAt = StateData.BlockStartFailedAtHeight;
            Globals.ValidatorBondHeight = long.MaxValue;                                // no bonds in this state: the block is applied in full
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.CsReportV3RulesHeight = height;
            Globals.TokenEntryBoundHeight = rule ? height : long.MaxValue;
            try
            {
                var longName = new string('n', 160_000);                                 // a name from before the deploy limits
                var accounts = StateData.GetAccountStateTrei();
                var reserve = accounts.FindOne(x => x.Key == _reserve);
                reserve.TokenAccounts = Enumerable.Range(0, 55).Select(i => TokenAccount.CreateTokenAccount($"old:r{i:D2}", longName, "T", 5M, 0, 0)).ToList();
                accounts.UpdateSafe(reserve);
                accounts.InsertSafe(new AccountStateTrei
                {
                    Key = _recoveryAddress, Balance = 7M, Nonce = 0,
                    TokenAccounts = Enumerable.Range(0, 50).Select(i => TokenAccount.CreateTokenAccount($"old:h{i:D2}", longName, "T", 1M, 0, 0)).ToList(),
                });
                var sigTime = TimeUtil.GetTime();
                var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
                recover.Height = height;
                var applied = await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } });
                if (!rule)
                {
                    Assert.False(applied);                                                   // the merged row could not be written
                    return;
                }
                Assert.True(applied);
                var to = accounts.FindOne(x => x.Key == _recoveryAddress);
                var from = accounts.FindOne(x => x.Key == _reserve);
                Assert.Equal(1007M - recover.Fee, to.Balance);                            // the VFX moved once
                Assert.Equal(0M, from.Balance);
                Assert.Equal(50, to.TokenAccounts!.Count);
                Assert.Equal(55, from.TokenAccounts!.Count(t => t.Balance == 5M));        // the tokens stayed on the reserve
            }
            finally
            {
                StateData.BlockStartFailedAtHeight = priorFailedAt;
                (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight) = prior;
            }
        }

        /// <summary>
        /// From TokenEntryBoundHeight a recovery writes each new token entry with the token's name and ticker cut to the lengths a
        /// deploy may declare, however long the token's own name: fifty-five tokens with names of 160,000 characters move to a
        /// recovery address holding none, as entries of at most 64 and 16 characters.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ARecoveryWritesNewTokenEntries_WithTheirNamesCutToTheDeployLimits()
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight);
            Globals.ValidatorBondHeight = long.MaxValue;
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.CsReportV3RulesHeight = height;
            Globals.TokenEntryBoundHeight = height;
            try
            {
                var accounts = StateData.GetAccountStateTrei();
                var reserve = accounts.FindOne(x => x.Key == _reserve);
                reserve.TokenAccounts = Enumerable.Range(0, 55).Select(i => TokenAccount.CreateTokenAccount($"old:r{i:D2}", new string('n', 160_000), new string('t', 1_000), 5M, 0, 0)).ToList();
                accounts.UpdateSafe(reserve);
                accounts.InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 7M, Nonce = 0 });
                var sigTime = TimeUtil.GetTime();
                var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
                recover.Height = height;
                Assert.True(await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } }));
                var to = accounts.FindOne(x => x.Key == _recoveryAddress);
                Assert.Equal(55, to.TokenAccounts!.Count(t => t.Balance == 5M));
                Assert.All(to.TokenAccounts!, t => Assert.True(t.TokenName.Length == LedgerIntegrityRules.MaxTokenNameLength && t.TokenTicker.Length == LedgerIntegrityRules.MaxTokenTickerLength));
            }
            finally { (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight, Globals.TokenEntryBoundHeight) = prior; }
        }

        /// <summary>
        /// A recovery that moves a token contract writes its state row: from ContractTextBoundHeight with the name and ticker
        /// cut to the lengths a deploy may declare, one block below it as they are.
        /// </summary>
        [Theory]
        [InlineData(0, LedgerIntegrityRules.MaxTokenNameLength + 6, LedgerIntegrityRules.MaxTokenTickerLength + 4)]
        [InlineData(1, LedgerIntegrityRules.MaxTokenNameLength, LedgerIntegrityRules.MaxTokenTickerLength)]
        public async Task ARecoveryOfATokenContract_HoldsTheNameAndTickerInItsRow_FromTheHeight(int blocksInForce, int name, int ticker)
        {
            var prior = (Globals.ValidatorBondHeight, Globals.ContractTextBoundHeight);
            Globals.ValidatorBondHeight = long.MaxValue;                                // no bonds in this state: the block is applied in full
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.ContractTextBoundHeight = height + 1 - blocksInForce;
            try
            {
                const string uid = "7c1d0c2a9b8e4c7d8e1f2a3b4c5d6e7f:1790200003";
                Globals.LastBlock = new Block { Height = height - 5 };
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, ContractData = VbtcTestContracts.PlainNftContractData, MinterAddress = _reserve, OwnerAddress = _reserve, IsToken = true,
                    TokenDetails = new VerifiedXCore.Models.SmartContracts.TokenDetails { TokenName = new string('n', LedgerIntegrityRules.MaxTokenNameLength + 6), TokenTicker = new string('t', LedgerIntegrityRules.MaxTokenTickerLength + 4), ContractOwner = _reserve },
                });
                var sigTime = TimeUtil.GetTime();
                var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
                recover.Height = height;
                Assert.True(await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } }));
                var row = SmartContractStateTrei.GetSmartContractState(uid)!;
                Assert.Equal((_recoveryAddress, _recoveryAddress), (row.OwnerAddress, row.TokenDetails!.ContractOwner));
                Assert.Equal((name, ticker), (row.TokenDetails.TokenName.Length, row.TokenDetails.TokenTicker.Length));
            }
            finally { (Globals.ValidatorBondHeight, Globals.ContractTextBoundHeight) = prior; }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task RecoveryToTheSameAccount_KeepsItsBalancesFromTheHeight(bool inTurns, bool active)
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.BlockWriteLimitHeight, Globals.RecoverySameAccountHeight, Globals.ValidatorBondHeight);
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            try
            {
                Globals.CsReportV3RulesHeight = height - 1;
                Globals.RecoverySameAccountHeight = active ? height : height + 1;
                Globals.BlockWriteLimitHeight = inTurns ? height - 1 : long.MaxValue;
                Globals.ValidatorBondHeight = long.MaxValue;
                var accounts = StateData.GetAccountStateTrei();
                var reserve = accounts.FindOne(x => x.Key == _reserve);
                var address = _reserve.ToUpperInvariant();
                reserve.RecoveryAccount = address;
                reserve.TokenAccounts = new List<TokenAccount> { TokenAccount.CreateTokenAccount("tok:1", "T", "T", 50M, 2, 0) };
                accounts.UpdateSafe(reserve);
                Assert.Equal(reserve.Id, StateData.GetSpecificAccountStateTrei(address)!.Id);
                var time = TimeUtil.GetTime();
                var recover = Recover(new { Function = "Recover()", RecoveryAddress = address, RecoverySigScript = RecoverySig(time, address), SignatureTime = time }, fee: 0M);
                recover.Height = height;
                Assert.True(await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } }));
                var saved = StateData.GetSpecificAccountStateTrei(_reserve)!;
                Assert.Equal(active ? 1000M : 2000M, saved.Balance);
                Assert.Equal(active ? 50M : 100M, Assert.Single(saved.TokenAccounts!).Balance);
            }
            finally { (Globals.CsReportV3RulesHeight, Globals.BlockWriteLimitHeight, Globals.RecoverySameAccountHeight, Globals.ValidatorBondHeight) = prior; }
        }

        /// <summary>
        /// From CsReportV3RulesHeight the reserve is debited before the recovery address is credited: a write that fails in
        /// between leaves the balance taken off the reserve and credited nowhere, a fault of this node's store that it flags,
        /// never the same VFX on both rows.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ARecoveryWhoseCreditFails_NeverLeavesTheBalanceOnBothRows()
        {
            var prior = (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight);
            var priorFailedAt = StateData.BlockStartFailedAtHeight;
            Globals.ValidatorBondHeight = long.MaxValue;                                // no bonds in this state: the block is applied in full
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate) + 10;
            Globals.CsReportV3RulesHeight = height;
            StateData.BeforeRecoveryCreditForTests = () => throw new IOException("disk full");
            try
            {
                var accounts = StateData.GetAccountStateTrei();
                accounts.InsertSafe(new AccountStateTrei { Key = _recoveryAddress, Balance = 7M, Nonce = 0 });
                var sigTime = TimeUtil.GetTime();
                var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
                recover.Height = height;
                var applied = await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Transactions = new List<Transaction> { recover } });
                Assert.False(applied);                                                  // a fault of this node: flagged, not applied
                Assert.Equal(7M, accounts.FindOne(x => x.Key == _recoveryAddress).Balance);
                Assert.Equal(0M, accounts.FindOne(x => x.Key == _reserve).Balance);
            }
            finally
            {
                StateData.BeforeRecoveryCreditForTests = null;
                StateData.BlockStartFailedAtHeight = priorFailedAt;
                (Globals.CsReportV3RulesHeight, Globals.ValidatorBondHeight) = prior;
            }
        }

        /// <summary>
        /// Recover() redirected every pending payment, also one whose unlock time had passed by the block's time (a
        /// block late, or across a halt), which a call-back may no longer take back (round 29). It is left to settle.
        /// </summary>
        [Fact]
        public async Task Recover_LeavesAPaymentWhoseTimeHasPassed_ToSettle()
        {
            var payee = AccountData.GetHumanAddress(NewKey().Pub);
            var now = TimeUtil.GetTime();
            var row = new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = new string('c', 64), FromAddress = _reserve, ToAddress = payee, Amount = 100M,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                ConfirmTimestamp = now - 3_600, UnlockTime = now - 3_600, Signature = "s", Height = 1,
            };
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(row);
            // The activation block, before the row fell due: its settlement is judged by the same rules.
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = Globals.PathAuditRulesHeight, Hash = "gate", StateRoot = "g", Timestamp = now - 7_200, Transactions = new List<Transaction>() });
            // A row that fell due before the activation block settles under the older rules: it is taken back (round 30).
            var older = new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = new string('f', 64), FromAddress = _reserve, ToAddress = payee, Amount = 1M,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                ConfirmTimestamp = now - 9_000, UnlockTime = now - 9_000, Signature = "s", Height = 1,
            };
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(older);
            var sigTime = now;
            var recover = Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime });
            var height = Math.Max(Globals.PathAuditRulesHeight, Gate);
            recover.Height = height;
            await StateData.UpdateTreis(new Block { Height = height, StateRoot = "root", Timestamp = now, Transactions = new List<Transaction> { recover } });
            Assert.Equal(ReserveTransactionStatus.Pending, ReserveTransactions.GetTransactions(row.Hash)!.ReserveTransactionStatus);
            Assert.Equal(ReserveTransactionStatus.Recovered, ReserveTransactions.GetTransactions(older.Hash)!.ReserveTransactionStatus);
        }

        /// <summary>A reserve registered as its own recovery address lost its balance at Recover() (round 30): refused.</summary>
        [Fact]
        public async Task ARegisterNamingTheReserveItselfForRecovery_IsRefused()
        {
            var tx = new Transaction
            {
                FromAddress = _reserve, ToAddress = "Reserve_Base", Amount = Globals.RSRVAccountRegisterRBX, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.RESERVE,
                Data = JsonConvert.SerializeObject(new { Function = "Register()", RecoveryAddress = _reserve }),
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _vault.Key, _vault.Pub);
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Math.Max(Globals.PathAuditRulesHeight, Gate));
            Assert.False(ok);
            Assert.Contains("recovery address is another address", why);
        }

        [Fact]
        public async Task EmptyRecoverySigScript_PassesBelowGate_RefusedAtGate()
        {
            var thief = AccountData.GetHumanAddress(NewKey().Pub);
            var data = new { Function = "Recover()", RecoveryAddress = thief, RecoverySigScript = "", SignatureTime = TimeUtil.GetTime() };

            TipBelowGate();
            var (okBelow, msgBelow) = await TransactionValidatorService.VerifyTX(Recover(data));
            Assert.True(okBelow, msgBelow); // the hole: the vault key alone, to any address, at once

            TipAtGate();
            var (okAt, msgAt) = await TransactionValidatorService.VerifyTX(Recover(data));
            Assert.False(okAt);
            Assert.Equal(Required, msgAt);
        }

        [Fact]
        public async Task MissingSignatureTime_PassesBelowGate_RefusedAtGate()
        {
            var thief = AccountData.GetHumanAddress(NewKey().Pub);
            var data = new { Function = "Recover()", RecoveryAddress = thief, RecoverySigScript = "not-a-signature" };

            TipBelowGate();
            var (okBelow, msgBelow) = await TransactionValidatorService.VerifyTX(Recover(data));
            Assert.True(okBelow, msgBelow); // the throw was swallowed by the empty catch

            TipAtGate();
            var (okAt, msgAt) = await TransactionValidatorService.VerifyTX(Recover(data));
            Assert.False(okAt);
            Assert.Equal(Required, msgAt);
        }

        [Fact]
        public async Task CarriedAddressDiffersFromState_RefusedAtGate()
        {
            TipAtGate();
            var thief = AccountData.GetHumanAddress(NewKey().Pub);
            var sigTime = TimeUtil.GetTime();
            var (ok, msg) = await TransactionValidatorService.VerifyTX(Recover(new { Function = "Recover()", RecoveryAddress = thief, RecoverySigScript = RecoverySig(sigTime, thief), SignatureTime = sigTime }));
            Assert.False(ok);
            Assert.Contains("does not match", msg);
        }

        [Fact]
        public async Task WrongRecoveryKey_RefusedAtGate()
        {
            TipAtGate();
            var sigTime = TimeUtil.GetTime();
            var other = NewKey();
            var badSig = SignatureService.CreateSignature($"{sigTime}{_recoveryAddress}", other.Key, other.Pub);
            var (ok, msg) = await TransactionValidatorService.VerifyTX(Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = badSig, SignatureTime = sigTime }));
            Assert.False(ok);
            Assert.Contains("signature did not verify", msg);
        }

        [Fact]
        public async Task RealRecovery_PassesAtGate()
        {
            TipAtGate();
            var sigTime = TimeUtil.GetTime();
            var (ok, msg) = await TransactionValidatorService.VerifyTX(Recover(new { Function = "Recover()", RecoveryAddress = _recoveryAddress, RecoverySigScript = RecoverySig(sigTime, _recoveryAddress), SignatureTime = sigTime }));
            Assert.True(ok, msg);
        }

        [Fact]
        public async Task BlockPath_JudgesAtTheBlocksHeight()
        {
            var thief = AccountData.GetHumanAddress(NewKey().Pub);
            var data = new { Function = "Recover()", RecoveryAddress = thief, RecoverySigScript = "", SignatureTime = TimeUtil.GetTime() };
            Globals.LastBlock = new Block { Height = Gate + 5000 };
            var (okHistorical, msg) = await TransactionValidatorService.VerifyTX(Recover(data), blockDownloads: true, blockVerify: true, blockHeight: Gate - 1);
            Assert.True(okHistorical, msg);

            Globals.LastBlock = new Block { Height = 10 };
            var (okAtGate, msgAtGate) = await TransactionValidatorService.VerifyTX(Recover(data), blockVerify: true, blockHeight: Gate);
            Assert.False(okAtGate);
            Assert.Equal(Required, msgAtGate);
        }
    }
}
