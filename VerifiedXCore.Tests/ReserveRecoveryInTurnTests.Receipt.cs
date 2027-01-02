using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the owner of a reserve is told of a recovery that takes several blocks: before it by the preview, and then by the receipt,
    /// block by block, through a restart, a rewind and a rebuild. By the two routes, on whole blocks applied as a node does it.
    /// </summary>
    public partial class ReserveRecoveryInTurnTests
    {
        private static async Task<JObject> Receipt(string of, int page = 1)
        {
            var answer = JObject.Parse(await new RSV1Controller().GetRecoveryReceipt(of, page));
            Assert.DoesNotContain("Unknown Error", (string?)answer["Message"]);
            return answer;
        }

        private static async Task<JObject> Preview(string reserve, string? from = null) => JObject.Parse(await new RSV1Controller().GetRecoveryPreview(reserve, from: from));

        /// <summary>The reserve is this wallet's.</summary>
        private static void InTheWallet(string reserve) => ReserveAccount.GetReserveAccountsDb()!.InsertSafe(new ReserveAccount { Address = reserve, RecoveryAddress = Recovery, PublicKey = "p", PrivateKey = "k", EncryptedDecryptKey = "e" });

        /// <summary>More contracts of the reserve's, with ids of their own.</summary>
        private static void MoreContracts(int count) => SmartContractStateTrei.GetSCST()!.InsertBulkSafe(Enumerable.Range(0, count)
            .Select(i => new SmartContractStateTrei { SmartContractUID = Uid(50_000 + i), OwnerAddress = Reserve, ContractData = "x", Nonce = 0 }).ToList());

        private static string Short(JToken i) => $"{i["Kind"]}|{i["Id"]}|{(decimal?)i["Amount"] ?? 0M:0.########}|{i["Outcome"]}|{i["Reason"]}";

        /// <summary>Everything a receipt lists, over its pages.</summary>
        private static async Task<List<string>> Listed(string of)
        {
            var first = await Receipt(of);
            var all = first["NotMoved"]!.Concat(first["Moved"]!).Select(Short).ToList();
            for (var page = 2; page <= (int)first["Pages"]!; page++)
            {
                var next = await Receipt(of, page);
                all.AddRange(next["NotMoved"]!.Concat(next["Moved"]!).Select(Short));
            }
            return all.OrderBy(i => i, StringComparer.Ordinal).ToList();
        }

        private static async Task<List<string>> Previewed(string reserve)
        {
            var (all, from, pages) = (new List<string>(), (string?)null, 0);
            do
            {
                var page = await Preview(reserve, from);
                Assert.True((bool)page["Success"]!, (string?)page["Message"]);
                all.AddRange(page["NotMoved"]!.Concat(page["Moved"]!).Select(Short));
                Assert.Contains("one part of the list", (string?)page["Message"]);
                from = (string?)page["More"];
                Assert.InRange(++pages, 1, 20);
            } while (from != null);
            Assert.InRange(pages, 2, 20);
            return all.OrderBy(i => i, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// The preview lists what the receipt then says the blocks did, and the receipt what is in the state: the payments taken back,
        /// every contract, token contract and vBTC position. A payment that was due before the Recover() is its payee's, in both.
        /// </summary>
        [Fact]
        public async Task ThePreview_SaysWhatTheReceiptThenSays_AndTheReceiptWhatIsInTheState()
        {
            _seed = () => Holding(Reserve, Recovery, 0, 500, 150, 100);
            _seed();
            InTheWallet(Reserve);
            await MineTo(Sends - 1);
            var later = Time + 1_000_000_000;                                                                       // long after this test is run
            await Mine(Enumerable.Range(0, 20).Select(i => Tx(TransactionType.TX, Reserve, Payee, 1M, null, later))
                .Append(Tx(TransactionType.NFT_TX, Reserve, Payee, 0M, new[] { new { Function = "Transfer()", ContractUID = Uid((int)Contracts), ToAddress = Payee } }, later))
                .Append(Tx(TransactionType.VBTC_V2_TRANSFER, Reserve, Payee, 0M, new { Function = "TransferVBTCV2()", ContractUID = Uid((int)Vaults), FromAddress = Reserve, ToAddress = Payee, Amount = 0.1M }, later)).ToArray());
            await MineTo(Recovers - 1);
            var due = ReserveTransactions.GetReserveTransactionsDb()!.FindAll().First(r => r.TransactionType == TransactionType.TX);
            due.ConfirmTimestamp = TimeOf(2);                                                                      // due, and not paid yet
            ReserveTransactions.GetReserveTransactionsDb()!.UpdateSafe(due);

            var previewed = await Previewed(Reserve);
            var recover = Recover(Reserve, Recovery);
            await Mine(recover);
            await MineToTheEnd();
            await MineTo(Recovers + 6);

            // The Recover()'s fee, and the vBTC that was on its way to the payee, which comes in two parts.
            var vfx = previewed.Single(i => i.StartsWith("Vfx|"));
            var listed = await Listed(recover.Hash);
            Assert.Equal("Vfx||979.9995|Moved|", vfx.Replace("979.99978", "979.9995").Replace("979.9998", "979.9995"));
            Assert.Equal(new[] { $"Vbtc|{Uid((int)Vaults)}|0.1|Moved|", $"Vbtc|{Uid((int)Vaults)}|0.4|Moved|" }, listed.Where(i => i.StartsWith($"Vbtc|{Uid((int)Vaults)}|")));
            static IEnumerable<string> Rest(IEnumerable<string> items) => items.Where(i => !i.StartsWith("Vfx|") && !i.StartsWith($"Vbtc|{Uid((int)Vaults)}|"));
            var toPayee = $"WaitingPayment|{due.Hash}|1|ToPayee|";
            Assert.Equal(2, (await Receipt(recover.Hash))["Moved"]!.Count(i => ((string?)i["Why"])?.StartsWith("The transfer was called back.") == true)); // the contract's and the vBTC's
            Assert.Contains(toPayee, previewed);
            Assert.DoesNotContain(listed, i => i.Contains(due.Hash));
            Same(Rest(previewed).Where(i => i != toPayee).ToList(), Rest(listed).ToList());                       // (paid by its own settlement, before the recovery came to it)

            var receipt = await Receipt(recover.Hash);
            Assert.Equal(("Complete", true, false), ((string?)receipt["Status"], (bool)receipt["IsListComplete"]!, (bool)receipt["IsReserveFrozen"]!));
            Assert.Empty((JArray)receipt["NextSteps"]!);
            Assert.Equal(1M, Row(Payee)!.Balance);
            Assert.Equal(Row(Recovery)!.Balance, (decimal)receipt["VfxMoved"]!);
            string[] Ids(string kind) => listed.Where(i => i.StartsWith(kind + "|") && i.Contains("|Moved|")).Select(i => i.Split('|')[1]).OrderBy(i => i, StringComparer.Ordinal).ToArray();
            var contracts = SmartContractStateTrei.GetSCST()!.FindAll().ToList();
            Assert.Equal(contracts.Where(c => c.OwnerAddress == Recovery).Select(c => c.SmartContractUID).OrderBy(i => i, StringComparer.Ordinal), Ids("Contract"));
            Assert.Equal(contracts.Where(c => c.TokenDetails?.ContractOwner == Recovery).Select(c => c.SmartContractUID).OrderBy(i => i, StringComparer.Ordinal), Ids("TokenOwnership"));
            Assert.Equal((500, 120, 100), (Ids("Contract").Length, Ids("TokenOwnership").Length, Ids("Vbtc").Distinct().Count()));
            Assert.Equal((string?)receipt["Hash"], (string?)(await Receipt(Reserve))["Hash"]);                     // the latest, by the address
        }

        /// <summary>
        /// Block by block: which part is still to come and that the reserve is frozen, through a stop of the node in between. What others
        /// send to the two addresses, and the blocks after the end, change nothing of it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheReceipt_GoesAlongWithTheBlocks_ThroughARestart(bool ofTheWallet)
        {
            _seed = () => { Holding(Reserve, Recovery, 0, 400, 400, 200); MoreContracts(600); };
            _seed();
            if (ofTheWallet) InTheWallet(Reserve);
            await MineTo(Recovers - 1);
            var recover = Recover(Reserve, Recovery);
            if (!ofTheWallet)                                                                                     // sent raw through this node
            {
                RecoveryReceipts.Sent(recover, 0);
                var sent = await Receipt(recover.Hash);
                Assert.Equal(("NotInBlock", 0), ((string?)sent["Status"], (int)sent["Height"]!));
                Assert.Contains("not in a block yet", (string?)sent["Message"]);
            }
            await Mine(recover);
            var seen = new List<string>();
            while (Open(Reserve) != null)
            {
                foreach (var of in new[] { recover.Hash, Reserve })
                {
                    var now = await Receipt(of);
                    Assert.Equal(("InProgress", true, true, (long)Recovers), ((string?)now["Status"], (bool)now["IsListComplete"]!, (bool)now["IsReserveFrozen"]!, (long)now["Height"]!));
                    Assert.Contains("frozen", (string?)now["Message"]);
                    Assert.Equal(1_000M, Math.Round((decimal)now["VfxMoved"]!, 2));
                    if (of == Reserve) seen.Add((string)now["StillToMove"]!);
                }
                Assert.Contains("goes on", (string?)(await Preview(Reserve))["Message"]);
                DbContext.CloseDB();
                DbContext.Initialize();
                await Mine(Tx(TransactionType.TX, Else, Reserve, 1M), Tx(TransactionType.TX, Else, Recovery, 1M));
            }
            Assert.InRange(seen.Distinct().Count(), 2, 4);
            var ended = (await Receipt(recover.Hash)).ToString();
            Assert.Equal("Complete", (string?)JObject.Parse(ended)["Status"]);
            Assert.Equal(1_000 + 320 + 200 + 2, (await Listed(recover.Hash)).Count);
            await Mine(Tx(TransactionType.TX, Else, Reserve, 1M));
            Assert.Equal(ended, (await Receipt(recover.Hash)).ToString());
            Assert.InRange(Row(Reserve)!.Balance, 1M, 20M);
        }

        /// <summary>
        /// A rewind takes back what the blocks above it did, and the receipt with it; the same blocks applied again, others in their place,
        /// and a rebuild of everything from the first block each give the receipt of the blocks the node then has.
        /// </summary>
        [Fact]
        public async Task ARestore_ARewind_AndARebuild_GiveTheReceiptOfTheBlocksTheNodeHas()
        {
            InTheWallet(Reserve);
            await UpToTheRecover(contracts: 450, positions: 400);
            var hash = _blocks[(int)Recovers].Transactions.Single().Hash;
            await Mine();
            var half = Globals.LastBlock;
            var (statusHalfWay, listedHalfWay) = ((await Receipt(hash)).ToString(), await Listed(hash));
            Assert.Contains("InProgress", statusHalfWay);
            StateTreiStatusService.SetSynced(half.Height);
            await StateSnapshotService.UpdateCycleAsync(half.Height, half.Hash);
            await MineToTheEnd();
            await MineTo(Recovers + 12);
            var tip = Globals.LastBlock;
            var (live, listed) = ((await Receipt(hash)).ToString(), await Listed(hash));
            Assert.Equal(("Complete", true), ((string?)JObject.Parse(live)["Status"], listed.Count > listedHalfWay.Count));
            long LastPart() => RecoveryReceiptPart.Of(hash).Max(p => p.Height);
            Assert.InRange(LastPart(), half.Height + 1, tip.Height);

            async Task TheSame()
            {
                Assert.Equal(live, (await Receipt(hash)).ToString());
                Assert.Equal(listed, await Listed(hash));
            }
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(tip.Height), await Log());                     // the blocks after the snapshot again
            await TheSame();

            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(half.Height), await Log());                    // back to half way
            Assert.Equal(half.Height, LastPart());
            Assert.Equal(statusHalfWay, (await Receipt(hash)).ToString());
            Assert.Equal(listedHalfWay, await Listed(hash));
            _blocks.RemoveRange((int)half.Height + 1, _blocks.Count - (int)half.Height - 1);
            Globals.LastBlock = half;
            await MineTo(tip.Height);
            await TheSame();

            BlockRollbackUtility.StateWipedForTests = () => _seed();
            Assert.True(await BlockRollbackUtility.ResetTreis());
            await TheSame();

            // Back to before the Recover(): it was seen in a block only, and is in none now. One that was sent from here is known, and not in a block.
            RecoveryReceipts.ForgetAbove(Recovers - 1);
            Assert.False((bool)(await Receipt(hash))["Success"]!);
            Assert.Empty(RecoveryReceiptPart.Of(hash));
            var sent = Recover(Reserve, Recovery);
            sent.Timestamp = TimeUtil.GetTime();
            RecoveryReceipts.Sent(sent, RecoveryReceipts.NonceBefore(sent));
            RecoveryReceipt.InBlock(sent.Hash, Reserve, Recovery, tip.Height, tip.Hash, sent.Timestamp, ownReserve: true, nonceAfter: 1, blockTime: sent.Timestamp);
            RecoveryReceipts.ForgetAbove(tip.Height - 1);
            Assert.Equal("NotInBlock", (string?)(await Receipt(sent.Hash))["Status"]);
        }

        /// <summary>What this node did not note it does not claim: a block's part that is missing, a block that is another by now, or a recovery that it did not follow.</summary>
        [Fact]
        public async Task WhatWasNotNoted_IsUnknown_AndARecoveryStillGoingOnIsSaidToGoOn()
        {
            await UpToTheRecover(contracts: 450, positions: 400);
            var recover = _blocks[(int)Recovers].Transactions.Single().Hash;
            Assert.False((bool)(await Receipt(recover))["Success"]!);                                              // not of this wallet, nor sent from here
            Assert.Empty(RecoveryReceiptPart.Rows().FindAll());
            var open = await Receipt(Reserve);
            Assert.Equal(("InProgress", false, true), ((string?)open["Status"], (bool)open["IsListComplete"]!, (bool)open["IsReserveFrozen"]!));
            await MineToTheEnd();
            var ended = await Receipt(Reserve);
            Assert.Equal(("Unknown", false), ((string?)ended["Status"], (bool)ended["IsListComplete"]!));
            Assert.Equal(Newtonsoft.Json.Linq.JTokenType.Null, ended["VfxMoved"]!.Type);

            InTheWallet(Reserve);
            MoreContracts(700);
            await Mine(Recover(Reserve, Recovery));
            var second = Globals.LastBlock;
            await MineToTheEnd();
            var hash = second.Transactions.Single().Hash;
            Assert.Equal("Complete", (string?)(await Receipt(hash))["Status"]);
            var part = RecoveryReceiptPart.Of(hash).ElementAt(1);
            Assert.True(RecoveryReceiptPart.Rows().Delete(part.Id));
            Assert.Equal("Unknown", (string?)(await Receipt(hash))["Status"]);
            RecoveryReceiptPart.Rows().Insert(part);
            Assert.Equal("Complete", (string?)(await Receipt(hash))["Status"]);
            part.BlockHash = "another";
            RecoveryReceiptPart.Rows().Update(part);
            Assert.Equal("Unknown", (string?)(await Receipt(hash))["Status"]);
        }

        /// <summary>
        /// What was due before the Recover() is settled to its payees while the recovery waits: the receipt says what it waits for, and at the
        /// end that such things went to whom they were sent, a contract and a vault's vBTC among them.
        /// </summary>
        [Fact]
        public async Task WhatWasDueFirst_IsSaidToBeWaitedFor_AndToHaveGoneToItsPayees()
        {
            Globals.ReserveSettlementHeight = Rule;
            _seed = () => Holding(Reserve, Recovery, 0, 2, 0, 1);
            _seed();
            InTheWallet(Reserve);
            await MineTo(Sends - 1);
            var due = TimeOf(Recovers) - 2;
            var (nft, kept, vault) = (Uid((int)Contracts), Uid((int)Contracts + 2), Uid((int)Vaults));
            await Mine(Enumerable.Range(0, 3 * ReserveSettlement.Units).Select(_ => Tx(TransactionType.TX, Reserve, Else, 0.01M, unlock: due - 1))
                .Append(Tx(TransactionType.VBTC_V2_TRANSFER, Reserve, Payee, 0M, new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Reserve, ToAddress = Payee, Amount = 0.1M }, due))
                .Append(Tx(TransactionType.NFT_TX, Reserve, Payee, 0M, new[] { new { Function = "Transfer()", ContractUID = nft, ToAddress = Payee } }, due)).ToArray());
            await MineTo(Recovers);
            await Mine(Recover(Reserve, Recovery));
            await Mine();
            Assert.Contains("waiting for payments that were due", (string?)(await Receipt(Reserve))["Message"]);
            await MineToTheEnd();
            var receipt = await Receipt(Reserve);
            Assert.Equal(("Complete", Payee, Recovery), ((string?)receipt["Status"], SmartContractStateTrei.GetSmartContractState(nft)!.OwnerAddress, SmartContractStateTrei.GetSmartContractState(kept)!.OwnerAddress));
            Assert.Contains("settled before the recovery came to it is its payee's", (string?)receipt["Message"]);
            Assert.Equal(new[] { $"Contract|{kept}|0|Moved|", $"Vbtc|{vault}|0.4|Moved|" }, receipt["Moved"]!.Select(Short).Where(i => !i.StartsWith("Vfx|") && !i.StartsWith("Token|")).OrderBy(i => i, StringComparer.Ordinal));
        }

        /// <summary>
        /// However many payments are due first, and however long their Data, a preview looks through so much of them and no more, and not before it comes to the
        /// contracts; where there are more, it says that one of those it lists as moving may go to a payee.
        /// </summary>
        [Theory]
        [InlineData(false, -1, false)]
        [InlineData(false, 0, true)]
        [InlineData(true, 0, false)]
        [InlineData(true, 1, true)]
        public async Task ThePreview_LooksThroughSoManyDueTransfers_AndSaysWhenThereAreMore(bool byTheirData, int more, bool cut)
        {
            Globals.ReserveSettlementHeight = Rule;
            _seed = () => Holding(Reserve, Recovery, 0, 2, 0, 1);
            _seed();
            await MineTo(Recovers - 1);
            var nft = Uid((int)Contracts);
            ReserveTransactions Waits(long due, string hash, TransactionType type, string? data) => new()
            {
                Id = Guid.NewGuid(), Hash = hash, FromAddress = Reserve, ToAddress = Payee, Amount = 0M, Height = 1, Nonce = 0, Data = data, Signature = "s",
                ConfirmTimestamp = due, UnlockTime = due, TransactionType = type, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            };
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            var transfer = $"[{{\"Function\":\"Transfer()\",\"ContractUID\":\"{nft}\",\"ToAddress\":\"{Payee}\"}}]";
            rows.InsertBulkSafe(byTheirData // four, whose Data and the transfer's come to the limit
                ? Enumerable.Range(0, 4).Select(i => Waits(TimeOf(2), $"{i:x64}", TransactionType.TX, new string('x', StateData.MostDueDataRead / 4 - (i == 0 ? transfer.Length - more : 0)))).ToList()
                : Enumerable.Range(0, StateData.MostDueRead + more).Select(i => Waits(TimeOf(2), $"{i:x64}", TransactionType.TX, null)).ToList());
            rows.InsertSafe(Waits(TimeOf(2) + 1, new string('f', 64), TransactionType.NFT_TX, transfer));

            var (listed, warnings, from) = (new List<string>(), new List<(bool Contracts, string? Text)>(), (string?)null);
            do
            {
                var page = await Preview(Reserve, from);
                listed.AddRange(page["NotMoved"]!.Concat(page["Moved"]!).Select(Short));
                warnings.Add((page["NotMoved"]!.Concat(page["Moved"]!).Any(i => (string?)i["Kind"] is "Contract" or "Vault"), (string?)page["Warning"]));
                from = (string?)page["More"];
            } while (from != null);
            Assert.InRange(warnings.Count, byTheirData ? 1 : 2, 20);
            if (!byTheirData) Assert.Null(warnings[0].Text);                                                        // all of it payments: nothing there depends on it
            Assert.Equal(cut, Assert.Single(warnings, w => w.Contracts).Text?.Contains("may go to the payee") == true);
            Assert.Contains($"Contract|{nft}|0|{(cut ? "Moved" : "ToPayee")}|", listed);
        }

        /// <summary>Two reserves recovered in one block, over several blocks and at once: each receipt has its own things, and looking changes nothing.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TwoRecoveriesInOneBlock_EachHaveTheirOwn_AndAskingChangesNothing(bool severalBlocks)
        {
            if (!severalBlocks) Globals.BlockWriteLimitHeight = long.MaxValue;
            _seed = () => { Holding(Reserve, Recovery, 0, 20, 10, 10); Holding(Second, SecondRecovery, 10_000, 30, 10, 20); };
            _seed();
            InTheWallet(Reserve);
            InTheWallet(Second);
            await MineTo(Recovers - 1);
            var before = Rows();
            var previewed = new[] { Reserve, Second }.Select(r => Preview(r).Result).ToList();
            Same(before, Rows());
            Assert.Equal(new[] { 20 + 8 + 10 + 2, 30 + 8 + 20 + 2 }, previewed.Select(p => p["Moved"]!.Count()));

            var (first, second) = (Recover(Reserve, Recovery), Recover(Second, SecondRecovery));
            await Mine(first, second);
            await MineToTheEnd();
            var after = Rows();
            foreach (var (tx, preview) in new[] { (first, previewed[0]), (second, previewed[1]) })
            {
                static List<string> Of(JObject answer) => answer["Moved"]!.Select(Short).Where(i => !i.StartsWith("Vfx|")).OrderBy(i => i, StringComparer.Ordinal).ToList();
                Assert.Equal("Complete", (string?)(await Receipt(tx.Hash))["Status"]);
                Same(Of(preview), Of(await Receipt(tx.Hash)));
            }
            Same(after, Rows());
        }

        /// <summary>
        /// A position whose sum is too large cannot be moved, on any node, in turn or at once: the preview says so before, the rest goes on, and
        /// the receipt shows the one that stayed. So it does with one whose contract is not there, of which the preview knows nothing.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APartThatFailsToMove_IsShown_AndWhatToDoAboutIt(bool inTurn)
        {
            if (!inTurn) Globals.BlockWriteLimitHeight = long.MaxValue;
            _seed = () =>
            {
                Holding(Reserve, Recovery, 0, 3, 5, 3);
                var vault = SmartContractStateTrei.GetSmartContractState(Uid((int)Vaults + 1))!;
                VaultLedgerStore.Append(vault, new[] { new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = Recovery, Amount = decimal.MaxValue } });
                SmartContractStateTrei.UpdateSmartContract(vault);
            };
            _seed();
            InTheWallet(Reserve);
            await MineTo(Recovers - 1);
            var tooLarge = $"Vbtc|{Uid((int)Vaults + 1)}|0.5|Stayed|SumTooLarge";
            var preview = await Preview(Reserve);
            Assert.Null((string?)preview["More"]);
            Assert.Equal(tooLarge, Short(Assert.Single(preview["NotMoved"]!)));
            var gone = Uid((int)Vaults + 2);
            if (inTurn) Assert.Equal(1, SmartContractStateTrei.GetSCST()!.DeleteManySafe(c => c.SmartContractUID == gone));
            var recover = Recover(Reserve, Recovery);
            await Mine(recover);
            await MineToTheEnd();
            var receipt = await Receipt(recover.Hash);
            Assert.Equal("CompleteSomeStayed", (string?)receipt["Status"]);
            Assert.Equal(inTurn ? new[] { tooLarge, $"Vbtc|{Uid((int)Vaults + 2)}|0.5|Stayed|Failed" } : new[] { tooLarge.Replace("|0.5|", "|0|") },
                receipt["NotMoved"]!.Select(Short).OrderBy(i => i, StringComparer.Ordinal));
            Assert.Equal(inTurn ? 1 : 2, receipt["Moved"]!.Count(i => (string?)i["Kind"] == "Vbtc"));
            var steps = receipt["NextSteps"]!.Select(s => (string)s!).ToList();
            Assert.Contains("while that address holds so much of it", steps[0]);
            Assert.Equal(inTurn, steps.Any(s => s.Contains("tries it again")));
            Assert.Contains("send 0.01 VFX to the reserve", steps[^1]);
        }

        /// <summary>A recovery of one block, below the height: its receipt has everything in one part, in as many documents as it takes, and is complete at once.</summary>
        [Theory]
        [InlineData(long.MaxValue)]
        [InlineData(2)]
        public async Task ARecoveryOfOneBlock_HasItsReceiptAtOnce_AndThePreviewSaidTheSame(long tokenRules)
        {
            Globals.BlockWriteLimitHeight = long.MaxValue;
            Globals.CsReportV3RulesHeight = tokenRules;
            _seed = () => { Holding(Reserve, Recovery, 0, 400, 150, 100); MoreContracts(1_100); };
            _seed();
            InTheWallet(Reserve);
            await MineTo(Sends - 1);
            _late = 40_000; // one of the payments falls due before the Recover()'s block, which comes late: the preview cannot know that
            var due = Tx(TransactionType.TX, Reserve, Payee, 1M, null, TimeOf(Recovers) - _late / 2);
            await Mine(Enumerable.Range(0, 8).Select(i => Tx(TransactionType.TX, Reserve, Payee, 1M, null, Time + 1_000_000_000)).Append(due).ToArray());
            await MineTo(Recovers - 1);
            var previewed = await Previewed(Reserve);
            var recover = Recover(Reserve, Recovery);
            await Mine(recover);
            var receipt = await Receipt(recover.Hash);
            Assert.Equal(("Complete", 4), ((string?)receipt["Status"], (int)receipt["Pages"]!));
            Assert.Equal(2, RecoveryReceiptPart.Of(recover.Hash).Count());
            IEnumerable<string> Rest(IEnumerable<string> items) => items.Where(i => !i.StartsWith("Vfx|") && !i.Contains(due.Hash));
            Same(Rest(previewed).ToList(), Rest(await Listed(recover.Hash)).ToList());
            Assert.Equal(1_500 + 120 + 100 + 8 + 2 + 1, previewed.Count);
            var left = Assert.Single(receipt["NotMoved"]!);
            Assert.Equal((due.Hash, "ToPayee"), ((string?)left["Id"], (string?)left["Outcome"]));

            // Without either of the two documents the receipt does not pass for a whole one.
            foreach (var document in RecoveryReceiptPart.Of(recover.Hash).ToList())
            {
                Assert.True(RecoveryReceiptPart.Rows().Delete(document.Id));
                var holed = await Receipt(recover.Hash);
                Assert.Equal(("Unknown", false, JTokenType.Null), ((string?)holed["Status"], (bool)holed["IsListComplete"]!, holed["VfxMoved"]!.Type));
                RecoveryReceiptPart.Rows().Insert(document);
                Assert.Equal("Complete", (string?)(await Receipt(recover.Hash))["Status"]);
            }
        }

        /// <summary>An address that differs from the reserve's in letter case alone is another one: it is not this wallet's, and has no receipt of the reserve's.</summary>
        [Fact]
        public async Task ATwinByLetterCase_IsNotTheReserve()
        {
            var twin = "xRBX" + Reserve[4..].ToUpperInvariant();
            InTheWallet(twin);
            await UpToTheRecover(contracts: 5, tokens: 0, positions: 0);
            await MineToTheEnd();
            Assert.Empty(RecoveryReceiptPart.Rows().FindAll());
            Assert.False((bool)(await Receipt(twin))["Success"]!);
            Assert.False((bool)(await Preview(twin))["Success"]!);
        }

        /// <summary>A fault of this node's own record costs the receipt, and never the block.</summary>
        [Fact]
        public async Task WithoutItsRecord_ABlockIsAppliedAllTheSame()
        {
            InTheWallet(Reserve);
            await UpToTheRecover(contracts: 450, positions: 400);
            var hash = _blocks[(int)Recovers].Transactions.Single().Hash;
            var rows = DbContext.DB_Reserve.GetCollection(RecoveryReceipt.CollectionName);
            var row = rows.FindById(hash);
            row["Height"] = "no number";
            rows.Update(row);
            await MineToTheEnd();                                                                                  // each block is asserted to be applied in full
            Assert.Equal(440, SmartContractStateTrei.GetSCST()!.Count(DbQuery.EQ("OwnerAddress", Recovery)));         // (ten had been paid out before)
        }
    }
}
