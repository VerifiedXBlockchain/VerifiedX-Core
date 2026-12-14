using System;
using System.IO;
using LiteDB;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A write LiteDB refuses for a document over its size is a fault of the node's storage for the apply: the steps of the
    /// transaction before it were written and it was not. Taken as a step that wrote, a bridge lock was recorded while its
    /// debit was lost, and an unlock consumed its burn while its credit was lost.
    /// </summary>
    public class DocumentSizeFaultTests : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"docsize_{Guid.NewGuid():N}.db");

        public void Dispose() { try { File.Delete(_path); } catch { } }

        [Fact]
        public void A_document_over_LiteDBs_size_is_a_storage_fault_of_the_apply()
        {
            using var db = new LiteDatabase($"Filename={_path};Connection=direct");
            var col = db.GetCollection("big");
            Exception? thrown = null;
            try { col.Insert(new BsonDocument { ["_id"] = 1, ["data"] = new string('x', 17 * 1024 * 1024) }); }
            catch (Exception ex) { thrown = ex; }
            Assert.NotNull(thrown);
            Assert.True(StateData.IsDocumentTooLarge(thrown));
            Assert.True(StateData.IsNodeLocalFault(thrown));
            Assert.True(StateData.IsNodeLocalFault(new InvalidOperationException("the contract was not written", thrown))); // wrapped, as writers rethrow it
            Assert.False(StateData.IsNodeLocalFault(new LiteException(0, "some other refusal")));
        }
    }
}
