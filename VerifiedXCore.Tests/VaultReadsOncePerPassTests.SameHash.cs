using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The kept payments' index by destination finds payments by a hash of the scripts they pay. Two scripts of one hash (found here by
    /// trying scripts, as the hash starts from a number drawn for the process): the views of one are made of the payments that pay it, and a
    /// payment that pays only the other, under the same hash, is left out.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task APaymentThatOnlySharesTheDestinationsHash_IsLeftOutOfItsViews()
        {
            var (one, other) = TwoScriptsOfOneHash();
            Assert.Equal(KeptPaymentsCache.HashForTests(one), KeptPaymentsCache.HashForTests(other));
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            VaultPaymentRow Kept(int i, byte[] script, long bitcoinHeight)
            {
                var row = new VaultPaymentRow
                {
                    Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|{i}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                    Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 20_000, BitcoinHeight = bitcoinHeight, SeenAtVfxHeight = Tip,
                    Outputs = new List<BtcTxOutput> { new() { ScriptHex = Convert.ToHexString(script).ToLowerInvariant(), Sats = 10_000 } },
                };
                BtcAttestStore.SavePayment(row);
                return row;
            }
            var paysOne = Kept(1, one, 2);
            var paysOther = Kept(2, other, 3);
            var last = Kept(3, Destination.ToBytes(), 4); // the last open payment, in every view
            var set = KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 1, null);
            var views = KeptPaymentsCache.Reduced(set, Convert.ToHexString(one).ToLowerInvariant(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            Assert.Equal(new[] { paysOne.Txid, last.Txid }.OrderBy(t => t, StringComparer.Ordinal), views.Select(v => v.Txid).OrderBy(t => t, StringComparer.Ordinal));
            Assert.DoesNotContain(views, v => v.Txid == paysOther.Txid);
        }

        /// <summary>Two P2WPKH scripts that share the index's hash in this process: about 80,000 tried, by the birthday bound of 32 bits.</summary>
        private static (byte[] One, byte[] Other) TwoScriptsOfOneHash()
        {
            var seen = new Dictionary<uint, byte[]>();
            var random = new Random(1);
            while (true)
            {
                var script = new byte[22];
                script[1] = 0x14;
                random.NextBytes(script.AsSpan(2));
                var hash = KeptPaymentsCache.HashForTests(script);
                if (seen.TryGetValue(hash, out var first)) return (first, script);
                seen[hash] = script;
            }
        }
    }
}
