using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.BrowserWalletServices;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whoever goes through a vault's open withdrawals, or every vault's fixed ones, to see whose they are and where they stand reads
    /// them without their transactions (<see cref="WithdrawalsInShort"/>), and says what the whole rows say.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// A vault with 120 withdrawals and exit parts fixed on coins, of several transactions each: the give-backs, the holder count, the
        /// signer's order, the network's count and the wallet's list read none of them; the signer reads each row when it is that
        /// row's turn, and the vault's own list the first hundred, whose transactions it shows. Nothing they say is different for it.
        /// </summary>
        [Fact]
        public async Task ListsOfTheFixedWithdrawals_ReadNoTransactions_AndSayWhatTheRowsSay()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 50_000_000);
            await Mine(Transfer(vault.Uid, 0.01M));
            const int requests = 110, parts = 10, all = requests + parts;
            StoppedWithdrawals(vault.Uid, requests, coins: 2);
            StoppedWithdrawals(vault.Uid, parts, coins: 2, tag: "part");
            for (var i = 0; i < all; i++)
            {
                var row = BtcAttestStore.Withdrawal(i < requests ? $"held-{i}|{vault.Uid}" : $"part-{i - requests}|{vault.Uid}")!;
                row.RequestVfxHeight = 1 + i / 7;
                if (i >= requests) (row.IsBridgeExit, row.ExitBurnHash, row.Requester) = (true, $"0x{i:x64}", "");
                else if (i % 10 == 0) row.Requester = _holder.Address;
                row.Pins[0].ChangeSats = i;
                for (var more = 0; more < i % 4; more++)                                                    // raised, given up, or its first one dead
                {
                    row.Pins.Add(PinnedAgain(row.Pins[0], release: more == 2, dead: i % 3 == 0 && more == 1));
                    (row.Pins[^1].Txid, row.Pins[^1].FeeRate, row.Pins[^1].FeeSats) = ($"{more:x4}{i:x60}", i % 5 == 0 ? 0 : 3 + more, 300 + more);
                }
                if (i % 8 == 7) row.Pins[0].Dead = true;
                BtcAttestStore.SaveWithdrawal(row);
            }
            var rows = BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Pinned).OrderBy(r => r.RequestVfxHeight).ThenBy(r => r.Ref, StringComparer.Ordinal).ToList();
            Assert.Equal(all, rows.Count);
            JArray CardsOf(V of) => (JArray)JArray.FromObject(WalletVbtcService.GetVBTCContracts(of.Address, out _)).Single(c => (string)c["scUID"]! == vault.Uid)["openWithdrawals"]!;

            var counts = CountedAttestStore.Install();
            T Reading<T>(long withTransactions, Func<T> what)
            {
                counts.Reset();
                var said = what();
                Assert.Equal(withTransactions, counts.WithTransactions);
                return said;
            }
            Assert.Equal(rows.Select(r => r.Ref), Reading(0, WithdrawalsInShort.FixedOldestFirst));
            Assert.Equal(new[] { Minter.Address, _holder.Address }.OrderBy(a => a), Reading(0, () => BtcVaultLedger.OpenClaimants(vault.Uid)).OrderBy(a => a));
            Assert.Empty(Reading(0, () => new GiveBackLocks.OfVault(vault.Uid, Tip + 1, Meta.TipHeight, StringComparer.OrdinalIgnoreCase, new())).Free);
            Assert.Equal(all, (int)JObject.FromObject(Reading(0, BtcVaultView.Network))["OpenWithdrawals"]!);

            // The wallet's page: an address's own, with what each row says in full.
            foreach (var of in new[] { Minter, _holder })
            {
                var cards = Reading(0, () => CardsOf(of));
                var own = rows.Where(r => !r.IsBridgeExit && r.Requester == of.Address).ToList();
                Assert.Equal(own.Select(r => r.RequestHash), cards.Select(c => (string)c["requestHash"]!));
                foreach (var (row, card) in own.Zip(cards))
                {
                    var (newest, givenUp) = (row.Pins.LastOrDefault(p => !p.Dead), row.Pins.Any(p => !p.Dead && p.IsRelease));
                    Assert.Equal((newest?.Txid, newest?.FeeRate > 0 ? newest.FeeRate : row.FeeRate), ((string?)card["bitcoinTxid"], (long)card["feeRate"]!));
                    Assert.Equal(newest?.IsRelease == true ? "being given up, awaiting Bitcoin" : "awaiting Bitcoin", (string)card["state"]!);
                    Assert.Equal((BtcWithdrawals.HasRoomForPayment(row) && !givenUp, BtcWithdrawals.HasRoomForRelease(row), givenUp), ((bool)card["canRaiseFee"]!, (bool)card["canRelease"]!, (bool)card["releasing"]!));
                }
            }

            // The vault's list: as each is described by itself, but for the transactions after the first hundred.
            var listed = (JArray)JObject.FromObject(Reading(BtcVaultView.ListedWithTransactions, () => BtcVaultView.Vault(vault.Uid)!))["OpenWithdrawals"]!;
            Assert.Equal(all, listed.Count);
            for (var i = 0; i < all; i++)
            {
                var alone = JObject.FromObject(BtcVaultView.Withdrawal(vault.Uid, rows[i].RequestHash)!);
                Assert.Equal((rows[i].Pins.Count, rows[i].Pins.Count), (((JArray)alone["Transactions"]!).Count, (int)alone["TransactionCount"]!));
                if (i >= BtcVaultView.ListedWithTransactions) alone["Transactions"] = new JArray();
                Assert.Equal(alone.ToString(), listed[i].ToString());
            }

            // The signer: each row once, when it comes to it.
            counts.Reset();
            Assert.Empty(await BtcWithdrawalSigner.TickAsync("xNoHolder", Tip));
            Assert.Equal(all, counts.WithTransactions);

            // Without anything kept in short, the lists say the same from the whole rows, and show no more transactions.
            JArray Listed() => (JArray)JObject.FromObject(BtcVaultView.Vault(vault.Uid)!)["OpenWithdrawals"]!;
            KeptInShort.DeleteAll();
            Assert.Equal(listed.Select(w => w.ToString()), Listed().Select(w => w.ToString()));
            Assert.All(WithdrawalsInShort.ForAList(vault.Uid, _ => true), w => Assert.Null(w.Row.Pins));
            FixedFigures.WorkOutAll(BtcAttestStore.Db);

            // Nor does one that waits again after its transactions died: the last is past the first hundred, the first is not.
            foreach (var row in new[] { rows[0], rows[^1] })
            {
                row.Pins.ForEach(p => p.Dead = true);
                (row.State, row.WaitingReason) = (VaultWithdrawalState.Waiting, "coins");
                BtcAttestStore.SaveWithdrawal(row);
            }
            listed = Listed();
            foreach (var (row, entry, shown) in new[] { (rows[0], listed[0], rows[0].Pins.Count), (rows[^1], listed[all - 1], 0) })
            {
                Assert.Equal(("Waiting", row.RequestHash, row.Pins.Count, shown), ((string)entry["State"]!, (string)entry["RequestHash"]!, (int)entry["TransactionCount"]!, ((JArray)entry["Transactions"]!).Count));
                Assert.Equal("coins", (string)entry["WaitingFor"]!);
            }
        }

        /// <summary>
        /// Rows of every kind and state, with a share owed back or not, of vaults whose UIDs the database takes for one another and
        /// one too long for the indexes: those read in short are the ones the whole rows give, and say the same.
        /// </summary>
        [Fact]
        public async Task TheOpenWithdrawalsOfAVault_AreTheSameReadInShort_AsReadWhole()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var uids = new[] { vault.Uid, vault.Uid.ToUpperInvariant(), vault.Uid + "|Waiting", new string('v', 201), new string('V', 201) };
            var made = 0;
            foreach (var uid in uids)
                foreach (var state in Enum.GetValues<VaultWithdrawalState>())
                    foreach (var kind in new[] { "request", "exit", "sweep" })
                        foreach (var (owed, due, back) in new[] { (0L, 0L, 0L), (700L, 900L, 0L), (700L, 900L, 5L), (700L, 0L, 0L), (0L, 900L, 0L) })
                            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                            {
                                Ref = $"r{++made}|{uid}", RequestHash = kind == "sweep" ? "" : $"r{made}", SmartContractUID = uid, AmountSats = 1_000 + made, FeeRate = 1 + made % 9, RequestVfxHeight = 1 + made % 13,
                                State = state, IsBridgeExit = kind == "exit", IsSweep = kind == "sweep", ExitBurnHash = kind == "exit" ? $"0x{made:x64}" : null, Requester = kind == "request" ? $"x{made % 17}" : "",
                                DestinationScriptHex = "00", ShareReturnSats = owed, ShareReturnDueBitcoinHeight = due, ShareReturnedAtVfxHeight = back,
                                Pins = new List<VaultPin> { new() { Txid = $"{made:x64}", Inputs = new List<string> { $"{made:x64}:0" }, PinnedAtVfxHeight = 1 } },
                            });

            static string Says(VaultWithdrawalRow r) => Json(new { r.Ref, r.RequestHash, r.SmartContractUID, r.AmountSats, r.FeeRate, r.RequestVfxHeight, r.State, r.IsBridgeExit, r.IsSweep, r.ExitBurnHash, Requester = r.Requester ?? "", r.ShareReturnSats, r.ShareReturnDueBitcoinHeight, r.ShareReturnedAtVfxHeight });
            static IEnumerable<string> All(IEnumerable<VaultWithdrawalRow> of) => of.OrderBy(r => r.Ref, StringComparer.Ordinal).Select(Says);
            foreach (var asked in uids.Append("nobody"))
            {
                var whole = BtcAttestStore.WithdrawalsOf(asked, VaultWithdrawalState.Waiting).Concat(BtcAttestStore.WithdrawalsOf(asked, VaultWithdrawalState.Pinned)).Concat(BtcAttestStore.WithdrawalsOf(asked, VaultWithdrawalState.Held)).Concat(BtcAttestStore.SharesStillOwed(asked)).ToList();
                Assert.Equal(asked != "nobody", whole.Count > 0);
                Assert.Equal(string.Join("\n", All(whole.Where(r => r.IsBridgeExit))), string.Join("\n", All(WithdrawalsInShort.OpenExitPartsOf(asked))));
                Assert.Equal(string.Join("\n", All(whole.Where(r => !r.IsBridgeExit && !r.IsSweep))), string.Join("\n", All(WithdrawalsInShort.OpenRequestsOf(asked))));
            }

            // Each field asked for is in the row and stands before its transactions, however often the row was saved: only then are those not read.
            foreach (var (kind, own) in new[] { ("request", WithdrawalsInShort.ReadOfARequest), ("exit", WithdrawalsInShort.ReadOfAnExitPart), ("sweep", Array.Empty<string>()) })
                for (var saved = 1; saved <= 4; saved++)
                {
                    var stored = StoredWithdrawals.FindOne(LiteDB.Query.And(LiteDB.Query.EQ("IsBridgeExit", kind == "exit"), LiteDB.Query.EQ("IsSweep", kind == "sweep")));
                    foreach (var asked in WithdrawalsInShort.ReadOfARow.Concat(own))
                        Assert.InRange(stored.Keys.ToList().IndexOf(asked), 0, stored.Keys.ToList().IndexOf(nameof(VaultWithdrawalRow.Pins)) - 1);
                    BtcAttestStore.SaveWithdrawal(BtcAttestStore.Withdrawal(stored["_id"].AsString)!);
                }

            // One read in short can't be saved over the row.
            var inShort = WithdrawalsInShort.OpenRequestsOf(vault.Uid)[0];
            Assert.Throws<ArgumentException>(() => BtcAttestStore.SaveWithdrawal(inShort));
            Assert.Single(BtcAttestStore.Withdrawal(inShort.Ref)!.Pins);
        }
    }
}
