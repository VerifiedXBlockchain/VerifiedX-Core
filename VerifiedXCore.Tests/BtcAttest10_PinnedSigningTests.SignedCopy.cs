using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signer stops leading the ceremony for a pinned transaction only when it holds the transaction signed: its own
    /// copy from a ceremony it led, or a copy a host shows whose every input verifies against the pinned coins. Either is
    /// sent again, to every host, with no ceremony. What a host says about the transaction's confirmations decides nothing.
    /// </summary>
    public partial class BtcAttest10_PinnedSigningTests
    {
        /// <summary>Hosts that each answer a raw transaction as given and take broadcasts; restores everything when disposed.</summary>
        private sealed class FakeHosts : IDisposable
        {
            private readonly List<ClientSettings>? _priorServers = Globals.ClientSettings;
            private readonly Func<ClientSettings, string, Task<string?>> _priorFetch = BtcWithdrawalSigner.FetchRawTx;
            private readonly Func<ClientSettings, string, Task<(string? TxHash, string? Error)>> _priorBroadcast = BitcoinTransactionService.BroadcastToServer;
            private readonly Func<ClientSettings, string, Task<(bool Ok, int Confirms)>> _priorQuery = BitcoinTransactionService.QueryConfirms;
            public int Fetches;
            public readonly ConcurrentBag<(string Host, string Hex)> Sent = new();

            /// <param name="hosts">Each host's raw transaction (null: it has none), how many confirmations it claims, and whether it passes a broadcast on.</param>
            public FakeHosts(params (string Host, string? RawTx, int Confirms, bool Honest)[] hosts)
            {
                Globals.ClientSettings = hosts.Select(h => new ClientSettings { Host = h.Host, Port = 50002, UseSsl = true }).ToList();
                BtcWithdrawalSigner.FetchRawTx = (server, _) =>
                {
                    Fetches++;
                    return Task.FromResult(hosts.First(h => h.Host == server.Host).RawTx);
                };
                BitcoinTransactionService.QueryConfirms = (server, _) => Task.FromResult((true, hosts.First(h => h.Host == server.Host).Confirms));
                BitcoinTransactionService.BroadcastToServer = (server, hex) =>
                {
                    Sent.Add((server.Host, hex));
                    var host = hosts.First(h => h.Host == server.Host);
                    // A host that swallows a transaction gives no answer and passes nothing on.
                    return Task.FromResult<(string?, string?)>(host.Honest ? (BtcTx.Parse(hex, Network.Main).GetHash().ToString(), null) : (null, null));
                };
            }

            public void Dispose()
            {
                BtcWithdrawalSigner.FetchRawTx = _priorFetch;
                BitcoinTransactionService.BroadcastToServer = _priorBroadcast;
                BitcoinTransactionService.QueryConfirms = _priorQuery;
                Globals.ClientSettings = _priorServers;
            }
        }

        private static string Host(string name) => $"{name}-{Guid.NewGuid():N}";

        /// <summary>A vault whose key this test holds, funded, with one withdrawal pinned on it.</summary>
        private async Task<(Key Key, VaultPin Pin, string First)> PinnedOnAKeyHeldHere()
        {
            await Start();
            var key = new Key();
            var vault = await CreateVault(H1 + 1, depositAddress: key.PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Network.Main).ToString(), keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = Signers.Select(s => s.Address).ToList();
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _realKnown;
            BtcWithdrawalSigner.ForgetSignedCopies();
            return (key, pin, addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).First());
        }

        /// <summary>The pinned transaction with every input signed by the vault's key, as the signers' ceremony signs it.</summary>
        private static string SignedCopy(Key key, VaultPin pin)
        {
            var tx = BtcTx.Parse(pin.TxHex, Network.Main);
            var script = key.PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Network.Main).ScriptPubKey;
            var spent = tx.Inputs.Select(i => new TxOut(Money.Satoshis(BtcAttestStore.Coin(BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N))!.ValueSats), script)).ToArray();
            var precomputed = tx.PrecomputeTransactionData(spent);
            for (var i = 0; i < tx.Inputs.Count; i++)
            {
                var hash = tx.GetSignatureHashTaproot(precomputed, new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default });
                tx.Inputs[i].WitScript = new WitScript(Op.GetPushOp(key.SignTaprootKeySpend(hash, TaprootSigHash.Default).ToBytes()));
            }
            Assert.Equal(pin.Txid, tx.GetHash().ToString());
            return tx.ToHex();
        }

        private async Task<bool> Leads(string me, VaultPin pin)
        {
            var led = 0;
            BtcWithdrawalSigner.SignAndBroadcast = (_, _) => { led++; return Task.FromResult((false, "validators unreachable")); };
            BtcWithdrawalSigner.ForgetAttempts();
            await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight);
            return led > 0;
        }

        [Fact]
        public async Task TwoHostsSayingBitcoinHasThePinnedTransaction_WithNoSignedCopy_DoNotStopTheLeader()
        {
            var (_, pin, first) = await PinnedOnAKeyHeldHere();
            using var hosts = new FakeHosts((Host("a"), null, 0, true), (Host("b"), null, 0, true), (Host("c"), null, 3, true));

            Assert.True(await Leads(first, pin));
            Assert.Equal(3, hosts.Fetches);
            Assert.Empty(hosts.Sent);
        }

        [Fact]
        public async Task AHostShowingThePinnedTransactionUnsigned_OrSignedByAnotherKey_DoesNotStopTheLeader()
        {
            var (_, pin, first) = await PinnedOnAKeyHeldHere();
            // Same txid every time: a segwit txid does not cover the witness, so the unsigned transaction, or one signed by
            // a key that is not the vault's, has the signed one's id.
            using var hosts = new FakeHosts((Host("a"), pin.TxHex, 1, true), (Host("b"), SignedCopy(new Key(), pin), 1, true), (Host("c"), "not a transaction", 1, true));

            Assert.True(await Leads(first, pin));
            Assert.Equal(3, hosts.Fetches);
            Assert.Empty(hosts.Sent);
        }

        [Fact]
        public async Task AHostShowingAValidlySignedCopy_IsSentToEveryHost_WithNoCeremony()
        {
            var (key, pin, first) = await PinnedOnAKeyHeldHere();
            var signed = SignedCopy(key, pin);
            var (a, b, c) = (Host("a"), Host("b"), Host("c"));
            using var hosts = new FakeHosts((a, null, -1, true), (b, signed, 0, true), (c, pin.TxHex, 0, false));

            Assert.False(await Leads(first, pin));
            Assert.Equal(new[] { a, b, c }.OrderBy(h => h), hosts.Sent.Select(s => s.Host).OrderBy(h => h));
            Assert.All(hosts.Sent, s => Assert.Equal(signed, s.Hex));
        }

        [Fact]
        public async Task AHostThatDoesNotAnswer_DoesNotHoldUpAValidCopyFromAnother()
        {
            var (key, pin, first) = await PinnedOnAKeyHeldHere();
            var signed = SignedCopy(key, pin);
            var (silent, answers) = (Host("silent"), Host("answers"));
            using var hosts = new FakeHosts((silent, null, 0, true), (answers, signed, 0, true));
            BtcWithdrawalSigner.FetchRawTx = async (server, _) =>
            {
                if (server.Host != silent) return signed;
                await Task.Delay(TimeSpan.FromSeconds(20));
                return null;
            };
            var clock = System.Diagnostics.Stopwatch.StartNew();

            Assert.False(await Leads(first, pin));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed.TotalSeconds:0.0} s");
            Assert.Equal(2, hosts.Sent.Count);
        }

        [Fact]
        public async Task ItsOwnSignedCopy_IsSentAgainWithNoCeremonyAndNoFetch_UntilTheWithdrawalLeavesPinned()
        {
            var (key, pin, first) = await PinnedOnAKeyHeldHere();
            var signed = SignedCopy(key, pin);
            var ceremonies = 0;
            var priorValidator = Globals.ValidatorAddress;
            Globals.ValidatorAddress = first;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            foreach (var s in Signers)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            // The ceremony signs; the broadcast after it fails, so the transaction is not out yet.
            BtcWithdrawalSigner.CeremonyForTests = (_, _) =>
            {
                ceremonies++;
                return Task.FromResult((false, "", signed, "Failed to broadcast transaction: no answer", (FrostCeremonyOutcome?)null));
            };
            try
            {
                using var hosts = new FakeHosts((Host("a"), null, 0, true), (Host("b"), null, 0, true));
                BtcWithdrawalSigner.ForgetAttempts();
                Assert.Single(await BtcWithdrawalSigner.TickAsync(first, pin.PinnedAtVfxHeight));
                Assert.Equal(1, ceremonies);
                Assert.True(BtcWithdrawalSigner.HoldsSignedCopy(pin.Txid));
                var fetchesBefore = hosts.Fetches;

                BtcWithdrawalSigner.ForgetAttempts();
                Assert.Empty(await BtcWithdrawalSigner.TickAsync(first, pin.PinnedAtVfxHeight));
                Assert.Equal(1, ceremonies);
                Assert.Equal(fetchesBefore, hosts.Fetches);
                Assert.Equal(2, hosts.Sent.Count);
                Assert.All(hosts.Sent, s => Assert.Equal(signed, s.Hex));

                // Bitcoin's block with it is reported: the withdrawal is settled and the copy is let go.
                await Report(_btc.Mine(BtcTx.Parse(signed, Network.Main)));
                BtcWithdrawalSigner.ForgetAttempts();
                Assert.Empty(await BtcWithdrawalSigner.TickAsync(first, Tip + 500));
                Assert.False(BtcWithdrawalSigner.HoldsSignedCopy(pin.Txid));
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                foreach (var s in Signers) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }

        [Fact]
        public async Task ABroadcast_GoesToEveryHost_AndOneHonestHostIsEnough()
        {
            var tx = Network.Main.CreateTransaction();
            tx.Inputs.Add(new OutPoint(uint256.One, 0));
            tx.Outputs.Add(Money.Satoshis(50_000), new Key().PubKey.GetAddress(ScriptPubKeyType.TaprootBIP86, Network.Main));
            var (swallows, honest) = (Host("swallows"), Host("honest"));
            using var hosts = new FakeHosts((swallows, null, 0, false), (honest, null, 0, true));

            var (ok, txid, error) = await BitcoinTransactionService.BroadcastTransaction(tx);

            Assert.True(ok, error);
            Assert.Equal(tx.GetHash().ToString(), txid);
            Assert.Equal(new[] { honest, swallows }.OrderBy(h => h), hosts.Sent.Select(s => s.Host).OrderBy(h => h));
        }
    }
}
