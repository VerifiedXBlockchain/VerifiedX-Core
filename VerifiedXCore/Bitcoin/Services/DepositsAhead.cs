using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Models;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// For a pass over an address's vaults, one after the other: before one of them is gone over, the Bitcoin servers are asked for the
    /// balances of the next few that need one, several at once (<see cref="DepositBalanceLookup.AskAheadAsync"/>), so that the pass finds
    /// them answered. Those are the vaults the address owns that the chain does not watch. No code is run for it. Once one got no answer the
    /// pass asks for each by itself: some servers take a few calls at a time only.
    /// </summary>
    internal sealed class DepositsAhead
    {
        /// <summary>How many vaults are looked at ahead: their answers are remembered for a while only (<see cref="DepositBalanceLookup.CacheTtl"/>).</summary>
        private const int AFew = 32;

        private readonly string _owner;
        private readonly Queue<string> _vaults;
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly VBTCChainView.PassShare _share;
        private bool _unanswered;

        /// <param name="vaults">Those of the pass, in its order.</param>
        /// <param name="share">The pass's, in which nothing of this counts: it is for no more vaults than the pass comes to, and a few.</param>
        public DepositsAhead(string owner, IEnumerable<string> vaults, VBTCChainView.PassShare share) => (_owner, _vaults, _share) = (owner, new(vaults), share);

        /// <summary>To be called for each vault as the pass comes to it.</summary>
        public async Task BeforeAsync(string scUID)
        {
            if (!_unanswered && !_seen.Contains(scUID)) await _share.NotCounting(LookAheadAsync());
        }

        private async Task<bool> LookAheadAsync()
        {
            await Task.Yield(); // the share's clock stands still by then
            var addresses = new List<string>();
            for (var i = 0; i < AFew && _vaults.TryDequeue(out var next); i++)
            {
                _seen.Add(next);
                try
                {
                    if (Attestation.BtcAttestBalance.IsAttestedVault(next) || SmartContractStateTrei.GetSmartContractHeader(next) is not { } contract
                        || contract.OwnerAddress != _owner || !VBTCChainView.AnswerKept(contract)) continue;
                    if (VBTCChainView.FromState(contract.CodeOnly())?.Feature.DepositAddress is { Length: > 0 } address) addresses.Add(address);
                }
                catch (Exception) { } // the pass reads it again, and says so
            }
            return _unanswered = !await DepositBalanceLookup.AskAheadAsync(addresses);
        }
    }
}
