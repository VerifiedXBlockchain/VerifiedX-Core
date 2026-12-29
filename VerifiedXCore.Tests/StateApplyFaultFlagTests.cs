using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A state apply that catches an error and goes on must flag a fault of this node's storage (StateData.NoteApplyStepFailed):
    /// the block is then reported as applied incompletely and the node repairs its state, where a silent catch left it holding
    /// other state than its peers after an earlier write of the same apply had landed. Every catch in StateData that neither
    /// rethrows nor flags fails here. A catch with no exception (a data format tried before another) writes nothing and is
    /// not checked; nor are the methods that only list or read, nor a catch that lets this node's lack of memory through, the one
    /// fault of its own there is in reading a text. Around a read of a transaction's Data a catch must let that through.
    /// </summary>
    public class StateApplyFaultFlagTests
    {
        /// <summary>Methods that read or parse and write nothing: a caught error there has no write to leave half-done.</summary>
        private static readonly string[] ReadOnlyMethods = { "StateCollections", "ReserveRowCall" };

        private static string Root([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        [Fact]
        [Trait("Category", "CodeRules")]
        public void Every_state_apply_catch_rethrows_or_flags_a_fault_of_this_nodes_storage()
        {
            var file = Path.Combine(Root(), "VerifiedXCore", "Data", "StateData.cs");
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            var silent = tree.GetRoot().DescendantNodes().OfType<CatchClauseSyntax>()
                .Where(c => c.Declaration?.Identifier.Text is { Length: > 0 })
                .Where(c => !LetsLackOfMemoryThrough(c))
                .Where(c => !c.Block.DescendantNodes().OfType<ThrowStatementSyntax>().Any())
                .Where(c => !c.Block.DescendantNodes().OfType<IdentifierNameSyntax>()
                    .Any(n => n.Identifier.Text is "NoteApplyStepFailed" or "NoteWithdrawalStoreStepFailed" or "IsNodeLocalFault"))
                .Select(c => c.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "?")
                .Where(m => !ReadOnlyMethods.Contains(m))
                .ToList();
            Assert.True(silent.Count == 0, "A catch that neither rethrows nor flags a node-local fault (NoteApplyStepFailed): " + string.Join(", ", silent));
        }

        private static bool LetsLackOfMemoryThrough(CatchClauseSyntax c) => c.Filter?.FilterExpression.ToString() == "!IsOutOfMemory(ex)";

        /// <summary>
        /// A read of Data that failed for want of memory was taken for what the Data says: the transaction was applied as another call, or not
        /// at all, and a delayed transfer was called back on this node alone.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void Every_read_of_Data_in_the_state_apply_lets_a_lack_of_memory_through()
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root(), "VerifiedXCore", "Data", "StateData.cs")));
            var reads = tree.GetRoot().DescendantNodes().OfType<TryStatementSyntax>()
                .Where(t => t.Block.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(m => m.Expression.ToString() is "ConsensusData" or "TextReads"))
                .SelectMany(t => t.Catches).Where(c => c.Block.Statements.Count == 0).ToList();
            Assert.True(reads.Count >= 11, $"{reads.Count} found");
            var taken = reads.Where(c => !LetsLackOfMemoryThrough(c)).Select(c => c.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "?").ToList();
            Assert.True(taken.Count == 0, "A failed read of Data is taken for what it says (use when (!IsOutOfMemory(ex))): " + string.Join(", ", taken));
        }

        /// <summary>
        /// A block rule that answers for whatever fails as it reads a text notes a lack of memory first, also one met after the parse: the rule would
        /// pass here what it refuses on every other node. Not where contract code runs: what that code takes is the same on every node. This looks at
        /// the catches of a try that names one of the three readers; one that reads through a helper is in the list of the test below.
        /// </summary>
        [Theory]
        [Trait("Category", "CodeRules")]
        [InlineData("Services/LedgerIntegrityRules.cs", 14)]
        [InlineData("Services/SmartContractDeployBinding.cs", 2)]
        [InlineData("Bitcoin/Attestation/BtcWithdrawals.ExitControl.cs", 2)]
        [InlineData("Bitcoin/Attestation/BtcWithdrawals.FeeBump.cs", 2)]
        [InlineData("Bitcoin/Attestation/BtcLegacyFreeze.cs", 1)]
        public void A_block_rule_that_answers_for_a_failed_read_notes_a_lack_of_memory(string file, int least)
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root(), "VerifiedXCore", Path.Combine(file.Split('/')))));
            var answers = tree.GetRoot().DescendantNodes().OfType<TryStatementSyntax>()
                .Where(t => t.Block.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(m => m.Expression.ToString().Split('.').Last() is "ConsensusData" or "TextReads" or "BoundedJson"))
                .SelectMany(t => t.Catches).Where(c => c.Filter == null && c.Declaration?.Type.ToString() is null or "Exception")
                .Select(c => (Catch: c, Method: c.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "?"))
                .Where(x => x.Method != nameof(VerifiedXCore.Services.LedgerIntegrityRules.StoredReadUnitsAsJudged)).ToList();
            Assert.True(answers.Count >= least, $"{answers.Count} found");
            var silent = answers.Where(x => !x.Catch.Block.ToString().Contains("StateData.IsOutOfMemory(ex);")).Select(x => x.Method).ToList();
            Assert.True(silent.Count == 0, "A failed read is answered for without a look at this node's memory (StateData.IsOutOfMemory(ex);): " + string.Join(", ", silent));
        }

        /// <summary>
        /// These answer for whatever fails in more than the parse, and a block is judged or applied by their answer: each such catch notes a lack of
        /// memory first, so the block is not judged, or does not count as applied in full.
        /// </summary>
        [Theory]
        [Trait("Category", "CodeRules")]
        [InlineData("Bitcoin/Attestation/BtcVaultKeys.S3CMove.cs", "MoveRequestOf", 1)]
        [InlineData("Bitcoin/Attestation/BtcPaymentBooking.cs", "OneVaultRequest", 1)]
        [InlineData("Bitcoin/Attestation/BtcMerkle.cs", "Check", 3)]
        [InlineData("Bitcoin/Attestation/BtcCanonicalWithdrawal.cs", "SignedVSize", 1)]
        [InlineData("Services/LedgerIntegrityRules.cs", "IdentifiersArePlainAscii", 2)]
        [InlineData("Services/LedgerIntegrityRules.cs", "TokenDocumentLimits", 2)]
        [InlineData("Services/TransactionValidatorService.cs", "EntryLimitRefusal", 1)]
        [InlineData("Services/TransactionValidatorService.cs", "TopicEndDateWrittenWithoutOffset", 1)]
        [InlineData("Services/LedgerIntegrityRules.cs", "DataHasJsonComment", 1)]
        [InlineData("Services/LedgerIntegrityRules.cs", "BodyDigest", 1)]
        [InlineData("Bitcoin/Services/BridgeIntraBlockGuard.cs", "AllocatedLockIds", 1)]
        [InlineData("Bitcoin/Services/BridgeIntraBlockGuard.cs", "UnreadableAllocations", 1)]
        [InlineData("Bitcoin/Services/BridgeIntraBlockGuard.cs", "ReadData", 1)]
        [InlineData("Bitcoin/Services/BridgeTxRules.cs", "ResolveVfxDestination", 1)]
        [InlineData("Bitcoin/Attestation/BtcCanonicalWithdrawal.cs", "TryDestinationScript", 1)]
        [InlineData("Bitcoin/Attestation/BtcAttestApply.cs", "RegisterVaultIfAny", 1)]
        [InlineData("Bitcoin/Attestation/BtcVaultKeys.cs", "FirstHeaderFrom", 1)]
        [InlineData("Bitcoin/Attestation/BtcSignerAttendance.cs", "TryRead", 1)]
        [InlineData("Models/ReserveTransactions.cs", "GetPendingVBTCTransferTotal", 2)]
        public void A_reader_that_answers_for_whatever_fails_notes_a_lack_of_memory(string file, string method, int catches)
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root(), "VerifiedXCore", Path.Combine(file.Split('/')))));
            var found = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.Text == method)
                .SelectMany(m => m.DescendantNodes().OfType<CatchClauseSyntax>()).Where(c => !Rethrows(c) || c.Block.ToString().Contains("IsOutOfMemory")).ToList();
            Assert.Equal(catches, found.Count);
            Assert.All(found, c => Assert.Contains("StateData.IsOutOfMemory(ex)", (c.Filter?.ToString() ?? "") + c.Block));
        }

        private static bool Rethrows(CatchClauseSyntax c) => c.Block.Statements.LastOrDefault() is ThrowStatementSyntax { Expression: null };

        /// <summary>
        /// Every catch-all of the ledger's rules, whatever its try reads, notes a lack of memory, or stands in a method known here with why it need
        /// not: a new one is one or the other.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void Every_catch_all_of_the_ledger_rules_notes_a_lack_of_memory_or_is_known()
        {
            var known = new HashSet<string>
            {
                // Contract code: what it takes is the same on every node. BodyDigest notes a lack of memory before it is read, ReadText and the readers of
                // its text tell a fault of this node, and a feature comes from there as its own type, never as text to parse.
                "CarriesTokenizationV2", "StoredFeatures", "HasEvolvingFeature", "RoyaltyOf", "RoyaltyIn", "VbtcV2DkgAttestation", "CreatedVaultDepositScript", "VbtcV1Creation",
                "ParseFacts", "WithinTextLimits", "StoredReadUnitsAsJudged",
                // They refuse for whatever fails, and the block is asked for again: nothing passes here that other nodes refuse.
                "V1TransferMultiInput", "MaxTxSizeBytes", "IsHonoredWhitelistEntry",
                // What this node puts in a block of its own, or reads for its wallet.
                "ReadsCodeThatCanChange", "MayReadContractCode", "ReadsOnlyCountedBodies", "ContractBodyReadRefusal",
            };
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(Root(), "VerifiedXCore", "Services", "LedgerIntegrityRules.cs")));
            var silent = tree.GetRoot().DescendantNodes().OfType<CatchClauseSyntax>()
                .Where(c => c.Declaration?.Type.ToString() is null or "Exception" && !Rethrows(c))
                .Where(c => c.Filter?.ToString() is not { } filter || (!filter.Contains("StateData.Is") && !filter.Contains("JsonException") && !filter.Contains("FaultIsThisNodes")))
                .Where(c => !c.Block.ToString().Contains("StateData.IsOutOfMemory(ex);"))
                .Select(c => c.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "?").ToHashSet();
            Assert.True(silent.IsSubsetOf(known), "Answers for a lack of this node's memory without noting it (StateData.IsOutOfMemory(ex);): " + string.Join(", ", silent.Except(known)));
            Assert.True(known.IsSubsetOf(silent), "No longer there, take it off the list: " + string.Join(", ", known.Except(silent)));
        }
    }
}
