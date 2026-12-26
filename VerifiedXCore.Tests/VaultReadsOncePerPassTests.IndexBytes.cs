using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// The index by destination is counted in the cache's limit with the payments, from when they are kept: two vaults whose payments
        /// differ only in how many outputs are of at least dust are counted apart by what their indexes take, 16 bytes for each such output.
        /// </summary>
        [Fact]
        public async Task TheIndexByDestination_IsCountedInTheCachesLimit()
        {
            const int payments = 50, outputs = 10;
            await Start();
            KeptPaymentsCache.ClearForTests();
            var (wide, narrow) = (await CreateVault(Tip + 1, keyHolders: Signers), await CreateVault(Tip + 1, keyHolders: Signers));
            foreach (var (vault, atLeastDust) in new[] { (wide, outputs), (narrow, 1) })
                for (var i = 0; i < payments; i++)
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|{i}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                        Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 200_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                        Outputs = Enumerable.Range(0, outputs).Select(o => new BtcTxOutput { ScriptHex = "0014" + $"{o:x2}" + new string('e', 38), Sats = o < atLeastDust ? 10_000 : 100 }).ToList(),
                    });
            (long Counted, long Index) Kept(string uid)
            {
                var (counted, index) = (KeptPaymentsCache.SizeForTests.Bytes, KeptPaymentsCache.IndexBytesForTests);
                var set = KeptPaymentsCache.PackedSeenSince(uid, 0, Tip + 1, null);
                KeptPaymentsCache.Reduced(set, Destination.ToHex(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                return (KeptPaymentsCache.SizeForTests.Bytes - counted, KeptPaymentsCache.IndexBytesForTests - index);
            }
            var (a, b) = (Kept(wide.Uid), Kept(narrow.Uid));
            Assert.Equal(16L * payments * (outputs - 1), a.Index - b.Index);
            Assert.Equal(a.Index - b.Index, a.Counted - b.Counted);
        }
    }
}
