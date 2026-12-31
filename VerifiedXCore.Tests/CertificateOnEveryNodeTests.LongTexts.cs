using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class CertificateOnEveryNodeTests
    {
        /// <summary>
        /// The texts a block's hash does not cover and a node sets before it stores the block (Block.SetTextsOutsideTheHash), and the entries
        /// of its certificate. Read: a rule judges it, so a copy with another text there is not the producer's block.
        /// </summary>
        private static readonly (string Name, bool Read, Action<Block, string> Set)[] TextsOutsideTheHash =
        {
            ("a reward's signature", false, (b, text) => b.Transactions[0].Signature = text),
            ("the state root", false, (b, text) => b.StateRoot = text),
            ("the adjudicator's signature", false, (b, text) => b.AdjudicatorSignature = text),
            ("the VRF proof below its height", false, (b, text) => b.VrfProof = text),
            ("the VRF mix below its height", false, (b, text) => b.VrfMix = text),
            ("an entry of the certificate", false, (b, text) => b.ConsensusCertificate!.Attestations.Insert(0, new CasterAttestation { CasterAddress = "x", Signature = text })),
            ("many entries of the certificate", false, (b, text) => b.ConsensusCertificate!.Attestations.AddRange(Enumerable.Range(0, text.Length / 60).Select(i => new CasterAttestation { CasterAddress = "x" + i, Signature = "s" }))),
            ("the certificate's block", true, (b, text) => b.ConsensusCertificate!.BlockHash = text),
            ("the certificate's producer", true, (b, text) => b.ConsensusCertificate!.WinnerAddress = text),
            ("the certificate's block before", true, (b, text) => b.ConsensusCertificate!.PrevHash = text),
            ("the producer's signature, spelled longer", true, (b, text) => b.ValidatorSignature = b.ValidatorSignature.Replace(".", "." + new string('1', text.Length))),
        };

        /// <summary>
        /// A copy with a text there that is longer than a block may be keeps its block's hash. A hub refuses it for its size, and a caster
        /// neither signs nor keeps it; where nothing is measured it is judged, and is the producer's block unless a rule reads the text.
        /// A block pushed or downloaded has its certificate made again from the entries that count, whatever block it names. A refusal
        /// is said of the copy and of its sender only: nothing is kept against the block's hash or its height, the block is taken from the
        /// next sender, and it is stored without the text whichever copy was taken. So it is on both sides of
        /// Globals.TransactionsAsWrittenHeight; from it, a text where a reward has no signature is gone once the block is read.
        /// </summary>
        [Theory]
        [InlineData("hub", true)]
        [InlineData("validators' hub", true)]
        [InlineData("casters' hub", true)]
        [InlineData("the casters' own store", true)]
        [InlineData("message 7", false)]
        [InlineData("message 7 to a caster", false)]
        [InlineData("pushed to a caster", false)]
        [InlineData("download", false)]
        public async Task ACopyWithALongTextOutsideTheHash_SaysNothingOfItsBlock_WhichTheNextSenderBrings(string route, bool measured)
        {
            await StartTheChain();
            typeof(Nodes.BlockcasterNode).GetField("_acceptedHeight", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, -1L); // another test's chain was longer
            var prior = (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.CanonicalSignatureHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes);
            try
            {
                (Globals.TransactionsAsWrittenHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs) = (long.MaxValue, new(), 0);
                Globals.CertEnforceHeight = Globals.DownloadCertificateHeight = Globals.CanonicalSignatureHeight = Tip + 1;
                foreach (var asWritten in new[] { false, true })
                {
                    if (asWritten) Globals.TransactionsAsWrittenHeight = Tip + 1;
                    foreach (var (name, read, set) in TextsOutsideTheHash)
                    {
                        var good = NextBlock(Committee.Take(3), null);
                        Globals.MaxBlockSizeBytes = (int)BlockStaging.LocalSize(good) + 20_000; // room for the entries a certificate may keep
                        var copy = Relayed(good);
                        set(copy, new string('t', 300_000));
                        Assert.Equal(good.Hash, copy.GetBlockHash());

                        const string next = "172.28.11.2";
                        await Send(route, copy, Peer);
                        var trimmed = route == "hub" && name.EndsWith("of the certificate") || asWritten && name == "a reward's signature"; // before it is measured
                        var madeAgain = name.StartsWith("the certificate's") && route != "pushed to a caster";
                        Assert.True((measured ? trimmed : !read || madeAgain) == (Tip == good.Height), $"{name}: tip {Tip}, block {good.Height}");
                        Assert.False(BlockValidatorService.WasRefusedForItsContents(good.Height, good.Hash), name);
                        Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
                        Assert.False(Globals.BannedIPs.ContainsKey(next));

                        await Send(route, good, next);
                        Assert.True(good.Hash == Globals.LastBlock.Hash, $"{name}: the block is not taken after the copy");
                        var kept = BlockchainData.GetBlockByHeight(good.Height)!;
                        Assert.True(BlockStaging.LocalSize(kept) <= Globals.MaxBlockSizeBytes, name);
                        Assert.Equal((kept.GetStateRoot(), null, null, null), (kept.StateRoot, kept.AdjudicatorSignature, kept.VrfProof, kept.VrfMix));
                        Assert.Equal((good.ValidatorSignature, null), (kept.ValidatorSignature, kept.Transactions[0].Signature));
                        Assert.True(ConsensusCertificateVerifier.HasValidCertificate(kept.ForCertificateCheck()), name);
                        Globals.BannedIPs.Clear();
                    }
                }
            }
            finally
            {
                (Globals.TransactionsAsWrittenHeight, Globals.CertEnforceHeight, Globals.CanonicalSignatureHeight, Globals.BannedIPs, Globals.BlockProcessingDelayMs, Globals.MaxBlockSizeBytes) = prior;
                Globals.NetworkValidators.TryRemove(Producer.Address, out _);
            }
        }
    }
}
