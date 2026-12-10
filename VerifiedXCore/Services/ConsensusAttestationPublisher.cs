using System.Linq;
using System.Net.Http;
using System.Text;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    /// <summary>Submits this node's caster attestation to all known block casters (after local block acceptance).</summary>
    public static class ConsensusAttestationPublisher
    {
        public static async Task PublishLocalAsync(Block block)
        {
            try
            {
                // Wave 4: publish during bootstrap too — bootstrap blocks now carry seed attestations.
                if (!ConsensusCertificateRules.SupportsConsensusCertificate(block.Version))
                    return;
                if (!Globals.IsBlockCaster)
                    return;

                var acc = AccountData.GetLocalValidator();
                if (acc == null || acc.GetPrivKey == null)
                    return;

                var myAddr = acc.Address;
                if (!Globals.BlockCasters.Any(x => x.ValidatorAddress == myAddr))
                    return;

                // A caster that lost the validators signs nothing: see VreeService.StandDownReason.
                if (VreeService.StandDownReason(block.Height) != null)
                    return;

                // Nor the block that starts the membership chain with a committee older than one in force here.
                if (MembershipChain.ActivationSigningRefusal(block) != null)
                    return;

                // From the V2 height the guard signs and keeps the bytes it signed (AttestationGuard.SignFor).
                var stored = default(AttestationGuard.SignedAttestation);
                if (ConsensusMessageFormatter.NamesTheChainAt(block.Height))
                {
                    stored = AttestationGuard.SignFor(block, out _);
                    if (stored == null)
                        return;
                }
                // One block per height (AttestationGuard): a block accepted after this node signed another one at the
                // height — e.g. the majority block adopted by fork resolution — is already certified without us.
                else if (!AttestationGuard.TryClaim(block))
                    return;

                string sig;
                if (stored != null)
                    sig = stored.Signature;
                else
                {
                    var msg = ConsensusMessageFormatter.FormatAttestation(block.Height, block.Hash, block.Validator, block.PrevHash);
                    sig = SignatureService.CreateSignature(msg, acc.GetPrivKey, acc.PublicKey);
                }
                if (sig == "ERROR")
                    return;

                var body = new SubmitAttestationRequest
                {
                    BlockHeight = block.Height,
                    BlockHash = block.Hash,
                    WinnerAddress = block.Validator,
                    PrevHash = block.PrevHash,
                    CasterAddress = myAddr,
                    Signature = sig,
                    Text = stored?.Text,
                    Proof = stored?.Proof
                };

                var json = JsonConvert.SerializeObject(body);
                foreach (var peer in Globals.BlockCasters.ToList())
                {
                    if (!VerifiedXCore.Utilities.InputValidationHelper.TryGetPeerIP(peer.PeerIP, out var ip))
                        continue;
                    try
                    {
                        using var client = Globals.HttpClientFactory.CreateClient();
                        var uri = $"http://{ip}:{Globals.ValAPIPort}/valapi/validator/SubmitAttestation";
                        using var content = new StringContent(json, Encoding.UTF8, "application/json");
                        using var _ = await client.PostAsync(uri, content).WaitAsync(TimeSpan.FromSeconds(4));
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
