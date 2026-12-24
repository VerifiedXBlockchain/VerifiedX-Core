using System;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// For a test of a send route whose peers are not what it checks: until disposed, one peer takes every transaction this
    /// node relays and waits for an answer to (TransactionData.RelayOwn), so the route answers as it does on a connected node.
    /// </summary>
    internal sealed class PeersTakeEverySend : IDisposable
    {
        private readonly Func<Transaction, Task<P2PClient.RelayAnswers>> _prior = TransactionData.HearPeers;

        public PeersTakeEverySend() => TransactionData.HearPeers = _ => Task.FromResult(new P2PClient.RelayAnswers(1, 0, 0));

        public void Dispose() => TransactionData.HearPeers = _prior;
    }
}
