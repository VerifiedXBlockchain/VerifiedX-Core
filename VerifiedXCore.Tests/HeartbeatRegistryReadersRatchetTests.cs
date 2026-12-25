using System;
using System.IO;
using System.Linq;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The seats (ValidatorSeats) are the one population every consensus signing role reads from SeatRolesHeight. A role that
    /// builds its own set from the heartbeat registry instead (validators whose heartbeats were mined lately, which the caster
    /// committee decides) is the class the seats close. The files below read the registry today: for their earlier rules
    /// below the height, for node-local choices (whom to contact, connection limits, displays), or as the seats' own source.
    /// A new file that reads it fails here until it is shown to be one of those and added with the reason.
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class HeartbeatRegistryReadersRatchetTests
    {
        private static readonly string[] Allowed =
        {
            "Bitcoin/Attestation/BtcAttestApply.cs",            // report signers below SeatRolesHeight; vault registration
            "Bitcoin/Attestation/BtcPaymentBookingAttest.cs",
            "Bitcoin/Attestation/BtcReportService.cs",          // whom to ask for report signatures (node-local)
            "Bitcoin/Attestation/BtcVaultKeyService.cs",        // a re-key leader's turn and participant pick (checked against the seats)
            "Bitcoin/Attestation/BtcVaultKeys.cs",              // healthy-holder rule; ceremony check below SeatRolesHeight
            "Bitcoin/Attestation/BtcVaultKeys.S3CMove.cs",      // an S3C vault's new holders: S3C validators, who are not seats
            "Bitcoin/Attestation/BtcWithdrawalSigner.cs",
            "Bitcoin/Attestation/Net/BtcLightClient.cs",
            "Bitcoin/Controllers/VBTCController.cs",            // displays and wallet-side participant picks
            "Bitcoin/FROST/FrostConnectionLimits.cs",           // connection budgets (node-local)
            "Bitcoin/FROST/FrostDkgAttestation.cs",             // ceremony check below SeatRolesHeight (seats from it); the signing
                                                                // room's leaders below it and S3C holders from it (node-local)
            "Bitcoin/FROST/FrostHolderEndpoints.cs",
            "Bitcoin/FROST/FrostKeyShareBinding.cs",
            "Bitcoin/FROST/FrostRound2Delivery.cs",             // where an origin is reached to pull its commitment (node-local)
            "Bitcoin/FROST/FrostServer.cs",
            "Bitcoin/FROST/FrostStartup.cs",                    // a participant's own checks of a start
            "Bitcoin/FROST/Models/FrostValidatorKeyStore.cs",
            "Bitcoin/Services/BaseSignerSetPolicy.cs",          // the Base list until the Base contract's list is the seats
            "Bitcoin/Services/BaseValidatorSyncService.cs",
            "Bitcoin/Services/FrostKeyBackupService.cs",
            "Bitcoin/Services/SecurityFigures.Operators.cs",    // operator shares before the seats are kept (a display)
            "Bitcoin/Services/UserBridgeMintService.cs",
            "Bitcoin/Services/VBTCCancellationVoting.cs",       // S3C vaults' voters, and every vault below SeatRolesHeight
            "Bitcoin/Services/VBTCService.cs",
            "Bitcoin/Services/VBTCValidatorRegistry.cs",        // the registry itself
            "Controllers/ValidatorController.cs",
            "Data/StateData.cs",
            "Program.cs",
            "Services/CasterDiscoveryService.cs",               // stale-entry pruning (candidates are seats from SeatRolesHeight)
            "Services/LedgerIntegrityRules.cs",                 // ceremony check below SeatRolesHeight
            "Services/NetworkStallSurvey.cs",
            "Services/TransactionValidatorService.cs",          // registration and exit rules
            "Services/ValidatorBond.cs",                        // the bonds start from the active set
            "Services/ValidatorSeats.cs",                       // the first seats read who was seen recently
            "Services/ValidatorService.cs",
            "Services/ValidatorSnapshotService.cs",
        };

        [Fact]
        public void NoNewFile_BuildsASetFromTheHeartbeatRegistry()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !Directory.Exists(Path.Combine(root.FullName, "VerifiedXCore", "Services"))) root = root.Parent;
            Assert.NotNull(root);
            var source = Path.Combine(root!.FullName, "VerifiedXCore");
            var readers = Directory.GetFiles(source, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                .Where(f =>
                {
                    var text = File.ReadAllText(f);
                    return text.Contains("GetActiveValidatorsAt(") || text.Contains("GetActiveValidators()") || text.Contains("GetPublicValidators()") || text.Contains("GetValidatorsSeenWithin(");
                })
                .Select(f => Path.GetRelativePath(source, f).Replace(Path.DirectorySeparatorChar, '/'))
                .OrderBy(f => f, StringComparer.Ordinal).ToList();
            var added = readers.Except(Allowed, StringComparer.Ordinal).ToList();
            Assert.True(added.Count == 0, "Files that read the heartbeat registry and are not listed: " + string.Join(", ", added)
                + ". A consensus signer set reads ValidatorSeats from SeatRolesHeight; list a file only for an earlier rule or a node-local choice.");
        }
    }
}
