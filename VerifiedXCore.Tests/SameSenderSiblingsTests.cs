using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Block validation judges a contract Transfer() or Burn(), and a vBTC transfer, against the same sender's other
    /// transactions in the block. What it reads from them is worked out once per sender (SameSenderSiblings), and the
    /// answers are those of the walk over every other transaction, which is kept here to compare with: for every
    /// order, repeated hash, unreadable Data and amount, however large or finely written.
    /// </summary>
    public class SameSenderSiblingsTests
    {
        // ── The walks, as block validation made them for each transaction ──────────────────────────────────────────

        /// <summary>The walk for a Transfer() or Burn() on <paramref name="scUID"/>: whether it refused the block.</summary>
        private static bool WalkRefuses(List<Transaction> block, Transaction tx, string? scUID)
        {
            var rejectBlock = false;
            try
            {
                var otherTxs = block.Where(x => x.FromAddress == tx.FromAddress && x.Hash != tx.Hash).ToList();
                foreach (var otx in otherTxs)
                {
                    if (otx.TransactionType == TransactionType.NFT_TX ||
                        otx.TransactionType == TransactionType.NFT_BURN ||
                        otx.TransactionType == TransactionType.NFT_MINT ||
                        otx.TransactionType == TransactionType.TKNZ_TX ||
                        otx.TransactionType == TransactionType.TKNZ_BURN ||
                        otx.TransactionType == TransactionType.TKNZ_MINT ||
                        otx.TransactionType == TransactionType.SC_TX ||
                        otx.TransactionType == TransactionType.SC_BURN ||
                        otx.TransactionType == TransactionType.SC_MINT)
                    {
                        if (otx.Data != null)
                        {
                            var memscInfo = TransactionUtility.GetSCTXFunctionAndUID(otx);
                            if (memscInfo.Item2)
                            {
                                var ottxDataArray = memscInfo.Item5;
                                if (ottxDataArray != null)
                                {
                                    var ottxData = ottxDataArray[0];
                                    var ottxFunction = (string?)ottxData["Function"];
                                    var ottxscUID = (string?)ottxData["ContractUID"];
                                    if (!string.IsNullOrWhiteSpace(ottxFunction))
                                    {
                                        if (ottxscUID == scUID)
                                            rejectBlock = true;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                rejectBlock = true;
            }
            return rejectBlock;
        }

        /// <summary>The walk for one outflow of a vBTC transfer: the total it compared with the balance, and whether a sibling drew on the vault.</summary>
        private static (decimal BlockTotal, bool SameContractSibling) WalkTotal(List<Transaction> block,
            Func<Transaction, List<(string ScUid, decimal Amount)>> outflowsOf, Transaction tx, string vbtcScUID, decimal vbtcAmount)
        {
            var otherVbtcTxs = block
                .Where(x => x.TransactionType == TransactionType.VBTC_V2_TRANSFER
                          && x.FromAddress == tx.FromAddress
                          && x.Hash != tx.Hash)
                .ToList();

            decimal blockTotal = vbtcAmount;
            bool sameContractSibling = false;
            foreach (var otx in otherVbtcTxs)
            {
                foreach (var (otxScUID, otxAmount) in outflowsOf(otx))
                {
                    if (otxScUID == vbtcScUID)
                    {
                        blockTotal += otxAmount;
                        sameContractSibling = true;
                    }
                }
            }
            return (blockTotal, sameContractSibling);
        }

        // ── Contract Transfer() / Burn() ───────────────────────────────────────────────────────────────────────────

        private static readonly string?[] CallData =
        {
            "[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:2\"}]",
            "[{\"Function\":\"Burn()\",\"ContractUID\":\"abc:1\",\"Extra\":[1,2,3]}]",
            "[{\"Function\":\"Anything\",\"ContractUID\":\"ABC:1\"}]",
            "[{\"Function\":\"" + new string(' ', 300) + "\",\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":\" \\t\\n\",\"ContractUID\":\"abc:2\"}]",
            "[{\"Function\":\"\",\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":\"Transfer()\"}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":null}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":\"\"}]",
            "[{\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":7,\"ContractUID\":8}]",
            "[{\"Function\":true,\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":{\"a\":1},\"ContractUID\":\"abc:1\"}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":{\"a\":1}}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\",\"ContractUID\":\"abc:2\"}]",
            "[{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:2\"},{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\"}]",
            "[null]",
            "[[1]]",
            "[\"text\"]",
            "[7]",
            "[]",
            "{\"Function\":\"TokenTransfer()\",\"ContractUID\":\"abc:1\",\"TokenTicker\":\"T\",\"Amount\":5.5}",
            "{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\"}",
            "{}",
            "\"text\"",
            "not json",
            "",
            null,
        };

        private static readonly string?[] Uids = { "abc:1", "abc:2", "ABC:1", "8", "", null, "absent:9" };
        private static readonly string?[] Senders = { "xSenderA", "xSenderB", "xsendera", null };
        private static readonly TransactionType[] Types =
        {
            TransactionType.NFT_TX, TransactionType.NFT_BURN, TransactionType.NFT_MINT, TransactionType.TKNZ_TX, TransactionType.TKNZ_BURN,
            TransactionType.TKNZ_MINT, TransactionType.SC_TX, TransactionType.SC_BURN, TransactionType.SC_MINT,
            TransactionType.TX, TransactionType.FTKN_TX, TransactionType.VBTC_V2_TRANSFER,
        };

        private static SameSenderSiblings Siblings(List<Transaction> block, Func<Transaction, List<(string ScUid, decimal Amount)>>? outflowsOf = null, bool exactTotals = false) =>
            new(block, outflowsOf ?? (t => VBTCService.GetVbtcV2TransferOutflows(t, 1)), new TransactionUtility.ScDataOnce(), exactTotals);

        [Fact]
        public void ContractCalls_AreJudgedAsTheWalkOverEverySiblingJudgedThem()
        {
            var rng = new Random(827);
            var refused = 0;
            var accepted = 0;
            for (var round = 0; round < 3000; round++)
            {
                // Few hashes, so some transactions share one (they are not each other's siblings); a few have none.
                var hashes = Enumerable.Range(0, rng.Next(1, 8)).Select(i => (string?)$"h{i}").Append(null).ToArray();
                var block = Enumerable.Range(0, rng.Next(1, 9)).Select(_ => new Transaction
                {
                    FromAddress = Senders[rng.Next(rng.Next(4) == 0 ? Senders.Length : 2)],
                    Hash = hashes[rng.Next(hashes.Length - (rng.Next(6) == 0 ? 0 : 1))],
                    TransactionType = Types[rng.Next(rng.Next(3) == 0 ? Types.Length : 9)],
                    Data = CallData[rng.Next(rng.Next(2) == 0 ? CallData.Length : 6)],
                }).ToList();

                var siblings = Siblings(block);
                foreach (var tx in block.Concat(new[] { new Transaction { FromAddress = "xSenderA", Hash = "outside" } }))
                {
                    foreach (var uid in Uids)
                    {
                        var walk = WalkRefuses(block, tx, uid);
                        Assert.True(walk == siblings.OtherCallOnContract(tx, uid),
                            $"round {round}: {JsonConvert.SerializeObject(block.Select(b => new { b.FromAddress, b.Hash, b.TransactionType, b.Data }))} tx {block.IndexOf(tx)} uid {uid ?? "(null)"}: the walk says {walk}");
                        if (walk) refused++; else accepted++;
                    }
                }
            }
            Assert.True(refused > 1000 && accepted > 1000, $"refused {refused}, accepted {accepted}");
        }

        [Fact]
        public void ContractCalls_TwoOnOneContractRefuse_OnDifferentContractsOrWithOneHashDoNot()
        {
            Transaction Call(string hash, string function, string uid, string from = "xSenderA", TransactionType type = TransactionType.NFT_TX) =>
                new() { FromAddress = from, Hash = hash, TransactionType = type, Data = JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid } }) };

            var transfer = Call("h1", "Transfer()", "abc:1");
            var burnSame = Call("h2", "Burn()", "abc:1");
            var transferOther = Call("h3", "Transfer()", "abc:2");
            var othersSame = Call("h4", "Transfer()", "abc:1", from: "xSenderB");
            var blank = Call("h5", new string(' ', 5000), "abc:1");
            var notAContractType = Call("h6", "Transfer()", "abc:1", type: TransactionType.TX);
            var repeat = Call("h1", "Transfer()", "abc:1");

            Assert.True(Siblings(new() { transfer, burnSame }).OtherCallOnContract(transfer, "abc:1"));
            Assert.True(Siblings(new() { burnSame, transfer }).OtherCallOnContract(burnSame, "abc:1"));
            Assert.False(Siblings(new() { transfer, transferOther, othersSame, blank, notAContractType }).OtherCallOnContract(transfer, "abc:1"));
            // The same transaction twice is not its own sibling here (the repeat is refused by another rule).
            Assert.False(Siblings(new() { transfer, repeat }).OtherCallOnContract(transfer, "abc:1"));
            Assert.True(Siblings(new() { transfer, repeat, burnSame }).OtherCallOnContract(repeat, "abc:1"));
        }

        [Fact]
        public void ContractCalls_OfOneSender_AreWalkedOnce_HoweverManyAreChecked()
        {
            // One sender's Transfer() calls beside its transactions whose Function is thousands of spaces.
            var block = Enumerable.Range(0, 3000).Select(i => new Transaction
            {
                FromAddress = "xSenderA",
                Hash = $"h{i}",
                TransactionType = TransactionType.NFT_TX,
                Data = i % 2 == 0
                    ? $"[{{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:{i}\"}}]"
                    : $"[{{\"Function\":\"{new string(' ', 8000)}\",\"ContractUID\":\"abc:{i - 1}\"}}]",
            }).ToList();
            var calls = new TransactionUtility.ScDataOnce();
            var siblings = new SameSenderSiblings(block, t => VBTCService.GetVbtcV2TransferOutflows(t, 1), calls, exactTotals: false);

            for (var i = 0; i < block.Count; i += 2)
                Assert.False(siblings.OtherCallOnContract(block[i], $"abc:{i}"));

            Assert.Equal(block.Count, siblings.Walked); // not 1,500 checks x 3,000 siblings
            Assert.Equal(block.Count, calls.Reads);
        }

        // ── vBTC transfers ─────────────────────────────────────────────────────────────────────────────────────────

        private static decimal Ordinary(Random rng) => new decimal(rng.Next(), rng.Next(1 << 18), 0, false, 8) + 0.00000001M; // up to about 11 million, 8 places

        private static decimal Any(Random rng) => rng.Next(9) switch
        {
            0 => new decimal(rng.Next(), rng.Next(), rng.Next(), false, 28),                    // up to 3.9, 28 places
            1 => new decimal(rng.Next(), rng.Next(), rng.Next(), false, 0),                     // up to 3.9e28
            2 => new decimal(rng.Next(1, 50), 0, 0, false, 28),                                 // the smallest amounts
            3 => new decimal(rng.Next(), rng.Next(), rng.Next(1 << rng.Next(1, 31)), false, (byte)rng.Next(29)),
            4 => decimal.MaxValue,
            5 => new decimal(-1, -1, -1, false, (byte)rng.Next(1, 29)),                         // the largest of its scale
            6 => new decimal(rng.Next(1, 1000), 0, 0, false, (byte)rng.Next(29)),
            _ => Ordinary(rng),
        };

        private static IEnumerable<decimal> BalancesAround(decimal total, Random rng)
        {
            yield return total;
            yield return 0M;
            yield return -1M;
            yield return decimal.MaxValue;
            yield return decimal.MinValue;
            yield return Any(rng);
            foreach (var step in new[] { 0.0000000000000000000000000001M, 0.00000001M, 1M })
            {
                decimal? above = null, below = null;
                try { above = total + step; } catch (OverflowException) { }
                try { below = total - step; } catch (OverflowException) { }
                if (above.HasValue) yield return above.Value;
                if (below.HasValue) yield return below.Value;
            }
        }

        /// <summary>Compares every outflow of every transfer of a block with the walk; returns how many totals came from the kept sums and how many were added up.</summary>
        private static (int Kept, int Added, int Overflowed) AssertAsTheWalk(List<Transaction> block, Dictionary<Transaction, List<(string ScUid, decimal Amount)>> outflows, Random rng, string label)
        {
            List<(string ScUid, decimal Amount)> OutflowsOf(Transaction t) =>
                t.TransactionType == TransactionType.VBTC_V2_TRANSFER && outflows.TryGetValue(t, out var known) ? known.ToList() : new();

            var siblings = Siblings(block, OutflowsOf);
            int kept = 0, added = 0, overflowed = 0;
            foreach (var tx in block.Where(t => t.TransactionType == TransactionType.VBTC_V2_TRANSFER))
            {
                foreach (var (uid, amount) in OutflowsOf(tx).Append(("absent:9", 1.5M)))
                {
                    string Case() => $"{label}: {JsonConvert.SerializeObject(block.Select(b => new { b.FromAddress, b.Hash, b.TransactionType, Out = OutflowsOf(b).Select(o => $"{o.ScUid}={o.Amount}") }))} tx {block.IndexOf(tx)} outflow {uid}={amount}";

                    (decimal BlockTotal, bool SameContractSibling) walk;
                    try { walk = WalkTotal(block, OutflowsOf, tx, uid, amount); }
                    catch (OverflowException)
                    {
                        // A total past the largest decimal refused the block (the addition threw); it still does.
                        Assert.True(Record.Exception(() => siblings.OnVault(tx, uid, amount)) is OverflowException, Case());
                        overflowed++;
                        continue;
                    }

                    var total = siblings.OnVault(tx, uid, amount);
                    Assert.True(walk.SameContractSibling == total.OthersDraw, Case());
                    foreach (var balance in BalancesAround(walk.BlockTotal, rng))
                        Assert.True((walk.BlockTotal > balance) == total.Exceeds(balance), $"{Case()} total {walk.BlockTotal} balance {balance}");
                    if (total.FromKeptSums) kept++; else added++;
                }
            }
            return (kept, added, overflowed);
        }

        private static (List<Transaction> Block, Dictionary<Transaction, List<(string ScUid, decimal Amount)>> Outflows) RandomTransfers(Random rng, Func<Random, decimal> amountOf)
        {
            var vaults = new[] { "v:1", "v:2", "V:1", "v:3" };
            var hashes = Enumerable.Range(0, rng.Next(1, 8)).Select(i => (string?)$"h{i}").Append(null).ToArray();
            var outflows = new Dictionary<Transaction, List<(string ScUid, decimal Amount)>>(ReferenceEqualityComparer.Instance);
            var block = Enumerable.Range(0, rng.Next(1, 10)).Select(_ =>
            {
                var tx = new Transaction
                {
                    FromAddress = Senders[rng.Next(rng.Next(4) == 0 ? Senders.Length : 2)],
                    Hash = hashes[rng.Next(hashes.Length - (rng.Next(6) == 0 ? 0 : 1))],
                    TransactionType = rng.Next(8) == 0 ? TransactionType.TX : TransactionType.VBTC_V2_TRANSFER,
                };
                // One vault can be named more than once by a transfer; some transfers draw on none.
                outflows[tx] = Enumerable.Range(0, rng.Next(0, 5)).Select(_ => (vaults[rng.Next(vaults.Length)], amountOf(rng))).ToList();
                return tx;
            }).ToList();
            return (block, outflows);
        }

        [Fact]
        public void VaultTotals_OfOrdinaryAmounts_AreTheWalksTotals_AndComeFromTheKeptSums()
        {
            var rng = new Random(553);
            var kept = 0;
            for (var round = 0; round < 4000; round++)
            {
                var (block, outflows) = RandomTransfers(rng, Ordinary);
                var counts = AssertAsTheWalk(block, outflows, rng, $"round {round}");
                Assert.Equal((0, 0), (counts.Added, counts.Overflowed));
                kept += counts.Kept;
            }
            Assert.True(kept > 10000, $"kept {kept}");
        }

        [Fact]
        public void VaultTotals_OfAnyAmounts_AreTheWalksTotals_RoundedAndOverflowingAsItDid()
        {
            var rng = new Random(554);
            int kept = 0, added = 0, overflowed = 0;
            for (var round = 0; round < 12000; round++)
            {
                // Mostly ordinary amounts with an odd one among them, or every amount odd.
                var odd = rng.Next(3);
                var (block, outflows) = RandomTransfers(rng, r => odd == 0 || r.Next(odd == 1 ? 6 : 1) == 0 ? Any(r) : Ordinary(r));
                var counts = AssertAsTheWalk(block, outflows, rng, $"round {round}");
                kept += counts.Kept; added += counts.Added; overflowed += counts.Overflowed;
            }
            Assert.True(kept > 5000 && added > 5000 && overflowed > 1000, $"kept {kept}, added {added}, overflowed {overflowed}");
        }

        [Fact]
        public void VaultTotals_AtTheEdgeOfWhatADecimalHolds_AreTheWalksTotals()
        {
            // 28 decimal places hold up to 7.9228162514264337593543950335: a total that reaches it exactly is still exact,
            // and one step more is rounded by the addition.
            var largest = new decimal(-1, -1, -1, false, 28);
            var step = new decimal(1, 0, 0, false, 28);
            var rng = new Random(1);
            foreach (var parts in new[]
            {
                new[] { largest - step, step },
                new[] { largest - step, step, step },
                new[] { step, largest - step, step },
                new[] { largest, 5 * step, 5 * step, 5 * step },
                new[] { 5 * step, largest, 5 * step, 5 * step },
                new[] { largest, largest, 1M },
                new[] { 4M + step, 4M - step, step },
                new[] { decimal.MaxValue - 1M, 1M },
                new[] { decimal.MaxValue - 1M, 0.4M, 0.4M, 0.4M },
                new[] { 0.4M, decimal.MaxValue - 1M, 0.4M, 0.4M },
                new[] { decimal.MaxValue, 0.5M },
                new[] { decimal.MaxValue, 0.4M, step },
            })
            {
                var outflows = new Dictionary<Transaction, List<(string ScUid, decimal Amount)>>(ReferenceEqualityComparer.Instance);
                var block = parts.Select((p, i) =>
                {
                    var tx = new Transaction { FromAddress = "xSenderA", Hash = $"h{i}", TransactionType = TransactionType.VBTC_V2_TRANSFER };
                    outflows[tx] = new() { ("v:1", p) };
                    return tx;
                }).ToList();
                AssertAsTheWalk(block, outflows, rng, string.Join(" + ", parts));
            }
        }

        [Fact]
        public void VaultTotals_ReadFromTransferData_CountTheSendersOtherTransfersOnTheVault()
        {
            Transaction Transfer(string hash, string from, params (string ScUid, decimal Amount)[] inputs) => new()
            {
                FromAddress = from,
                Hash = hash,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = inputs.Length == 1
                    ? JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = inputs[0].ScUid, Amount = inputs[0].Amount })
                    : JsonConvert.SerializeObject(new { Function = VBTCService.MultiTransferFunction, Inputs = inputs.Select(i => new { SCUID = i.ScUid, i.Amount }) }),
            };

            var single = Transfer("h1", "xSenderA", ("v:1", 0.4M));
            var multi = Transfer("h2", "xSenderA", ("v:1", 0.2M), ("v:2", 0.3M));
            var alone = Transfer("h3", "xSenderA", ("v:3", 0.7M));
            var another = Transfer("h4", "xSenderB", ("v:1", 5M));
            var siblings = Siblings(new() { single, multi, alone, another });

            var onFirst = siblings.OnVault(multi, "v:1", 0.2M);
            Assert.True(onFirst.OthersDraw);
            Assert.True(onFirst.Exceeds(0.5M));    // 0.2 + 0.4 held against 0.5
            Assert.False(onFirst.Exceeds(0.6M));
            Assert.True(siblings.OnVault(single, "v:1", 0.4M).Exceeds(0.59999999M));

            var onSecond = siblings.OnVault(multi, "v:2", 0.3M);
            Assert.False(onSecond.OthersDraw);
            Assert.False(onSecond.Exceeds(0.3M));
            Assert.True(onSecond.Exceeds(0.29999999M));

            // A transfer with no sibling on its vault is judged on its own amount.
            var onThird = siblings.OnVault(alone, "v:3", 0.7M);
            Assert.False(onThird.OthersDraw);
            Assert.False(onThird.Exceeds(0.7M));
        }

        [Fact]
        public void VaultTotals_OfOneSendersTransfers_AreWorkedOutInOnePassOverThem()
        {
            // One sender's 1,000 transfers, each drawing on the same 25 vaults.
            var vaults = Enumerable.Range(0, 25).Select(v => $"v:{v}").ToArray();
            var outflows = new Dictionary<Transaction, List<(string ScUid, decimal Amount)>>(ReferenceEqualityComparer.Instance);
            var block = Enumerable.Range(0, 1000).Select(i =>
            {
                var tx = new Transaction { FromAddress = "xSenderA", Hash = $"h{i}", TransactionType = TransactionType.VBTC_V2_TRANSFER };
                outflows[tx] = vaults.Select((v, n) => (v, 0.00000001M * (i + n + 1))).ToList();
                return tx;
            }).ToList();
            var reads = 0;
            var siblings = Siblings(block, t => { reads++; return outflows[t]; });

            foreach (var tx in block)
                foreach (var (uid, amount) in outflows[tx])
                {
                    var total = siblings.OnVault(tx, uid, amount);
                    Assert.True(total.OthersDraw && total.FromKeptSums);
                }

            Assert.Equal(block.Count, reads);       // not 25,000 checks x 1,000 siblings
            Assert.Equal(0, siblings.Walked);
            // And the totals are the walk's: every vault's draws of all 1,000 transfers.
            var first = siblings.OnVault(block[0], "v:0", outflows[block[0]][0].Amount);
            var walk = WalkTotal(block, t => outflows[t], block[0], "v:0", outflows[block[0]][0].Amount);
            Assert.Equal(0.00500500M, walk.BlockTotal);
            Assert.True(first.Exceeds(walk.BlockTotal - 0.00000001M));
            Assert.False(first.Exceeds(walk.BlockTotal));
        }

        // ── From Globals.VaultBlockTotalExactHeight: the exact sum ─────────────────────────────────────────────────

        private static System.Numerics.BigInteger Exact(decimal value)
        {
            var bits = decimal.GetBits(value);
            var mantissa = ((System.Numerics.BigInteger)(uint)bits[2] << 64) | ((System.Numerics.BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
            var units = mantissa * System.Numerics.BigInteger.Pow(10, 28 - ((bits[3] >> 16) & 0xFF));
            return bits[3] < 0 ? -units : units;
        }

        [Fact]
        public void FromTheExactSumHeight_OrdinaryTotalsAreTheSame_AndEveryTotalIsTheExactSum_WithNothingAddedOneByOne()
        {
            var rng = new Random(8270);
            int same = 0, exactOnly = 0, tooLarge = 0;
            for (var round = 0; round < 8000; round++)
            {
                var ordinary = round % 2 == 0;
                var (block, outflows) = RandomTransfers(rng, r => ordinary || r.Next(3) == 0 ? (ordinary ? Ordinary(r) : Any(r)) : Ordinary(r));
                List<(string ScUid, decimal Amount)> OutflowsOf(Transaction t) =>
                    t.TransactionType == TransactionType.VBTC_V2_TRANSFER ? outflows[t].ToList() : new();
                var below = Siblings(block, OutflowsOf);
                var from = Siblings(block, OutflowsOf, exactTotals: true);

                foreach (var tx in block.Where(t => t.TransactionType == TransactionType.VBTC_V2_TRANSFER))
                {
                    foreach (var (uid, amount) in OutflowsOf(tx))
                    {
                        // The exact sum, worked out here from the block: the amount and every other-hash outflow of the sender on the vault.
                        var exact = Exact(amount) + block
                            .Where(x => x.TransactionType == TransactionType.VBTC_V2_TRANSFER && x.FromAddress == tx.FromAddress && x.Hash != tx.Hash)
                            .SelectMany(OutflowsOf).Where(o => o.ScUid == uid)
                            .Aggregate(System.Numerics.BigInteger.Zero, (sum, o) => sum + Exact(o.Amount));

                        if (exact > Exact(decimal.MaxValue))
                        {
                            Assert.IsType<OverflowException>(Record.Exception(() => from.OnVault(tx, uid, amount)));
                            tooLarge++;
                            continue;
                        }
                        var total = from.OnVault(tx, uid, amount);
                        Assert.True(total.FromKeptSums);
                        foreach (var balance in BalancesAround(amount, rng).Concat(new[] { Any(rng), Ordinary(rng) }))
                            Assert.Equal(exact > Exact(balance), total.Exceeds(balance));

                        // Where the walk's addition was exact (every total of ordinary amounts), nothing changes at the height.
                        var before = Record.Exception(() => below.OnVault(tx, uid, amount)) == null ? below.OnVault(tx, uid, amount) : (SameSenderSiblings.VaultTotal?)null;
                        if (before is { FromKeptSums: true } kept)
                        {
                            Assert.Equal(kept.OthersDraw, total.OthersDraw);
                            foreach (var balance in BalancesAround(amount, rng))
                                Assert.Equal(kept.Exceeds(balance), total.Exceeds(balance));
                            same++;
                        }
                        else
                        {
                            Assert.False(ordinary);
                            exactOnly++;
                        }
                    }
                }
                Assert.Equal(0, from.Walked);
            }
            Assert.True(same > 10000 && exactOnly > 2000 && tooLarge > 300, $"same {same}, exact only {exactOnly}, too large {tooLarge}");
        }

        [Fact]
        public void ATotalTheAdditionRounded_IsRoundedBelowTheExactSumHeight_AndExactFromIt()
        {
            // 28 decimal places hold up to 7.9228162514264337593543950335. Three more steps of 5 in the last place: added
            // one by one each is rounded away (the running total keeps 27 places); their exact sum is 15 more.
            var largest = new decimal(-1, -1, -1, false, 28);
            var five = new decimal(5, 0, 0, false, 28);
            var outflows = new Dictionary<Transaction, List<(string ScUid, decimal Amount)>>(ReferenceEqualityComparer.Instance);
            var block = new[] { largest, five, five, five }.Select((p, i) =>
            {
                var tx = new Transaction { FromAddress = "xSenderA", Hash = $"h{i}", TransactionType = TransactionType.VBTC_V2_TRANSFER };
                outflows[tx] = new() { ("v:1", p) };
                return tx;
            }).ToList();
            var walk = WalkTotal(block, t => outflows[t], block[0], "v:1", largest);
            Assert.Equal(7.922816251426433759354395034M, walk.BlockTotal);
            var balance = 7.922816251426433759354395034M;

            var below = Siblings(block, t => outflows[t]).OnVault(block[0], "v:1", largest);
            Assert.False(below.FromKeptSums);
            Assert.False(below.Exceeds(balance));

            var from = Siblings(block, t => outflows[t], exactTotals: true).OnVault(block[0], "v:1", largest);
            Assert.True(from.FromKeptSums);
            Assert.True(from.Exceeds(balance));
            Assert.False(from.Exceeds(7.922816251426433759354395035M));
        }

        // ── Block validation asks the kept answers ─────────────────────────────────────────────────────────────────

        [Fact]
        [Trait("Category", "CodeRules")]
        public void BlockValidation_AsksTheKeptAnswers_AndNoLongerWalksASendersTransactionsPerTransaction()
        {
            var source = File.ReadAllText(Path.Combine(Root(), "VerifiedXCore", "Services", "BlockValidatorService.cs"));
            Assert.Equal(2, Occurrences(source, "siblings.OtherCallOnContract(blkTransaction, (string?)scData[\"ContractUID\"])"));
            Assert.Equal(1, Occurrences(source, "siblings.OnVault(blkTransaction, vbtcScUID, vbtcAmount)"));
            // The one walk left is the token branch's (TokenTransfer()/TokenBurn() written as a call list).
            Assert.Equal(1, Occurrences(source, "x.FromAddress == blkTransaction.FromAddress"));
            Assert.Equal(0, Occurrences(source, "VbtcOutflows(otx)"));
            Assert.Equal(1, Occurrences(source, "new SameSenderSiblings(block.Transactions, VbtcOutflows, siblingCalls, block.Height >= Globals.VaultBlockTotalExactHeight)"));
        }

        private static int Occurrences(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;
    }
}
