using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// What the passes over the whole pool ask of one field of a waiting transaction's Data, read once for as long as the
    /// transaction waits: kept with the text while that is in memory, as one pass asks several times, and by the text's digest
    /// from one pass to the next, as each reads the pool again. A block is proposed every few seconds, and a pool of the largest
    /// transactions, full of numbers, takes a good part of that to read; its digests take a sixtieth of the time.
    /// Holds the answers alone, two for each transaction a pool may have at most. Thread-safe. Node-local.
    /// </summary>
    internal sealed class WaitingDataReads
    {
        private readonly Func<string, string> _read;
        private readonly ConditionalWeakTable<string, string> _inMemory = new();
        private readonly TwoGenerationCache<string, string> _byDigest = new(Globals.MaxMempoolEntries, StringComparer.Ordinal);

        /// <summary>Tests only: how often Data was read.</summary>
        internal long ReadsForTests;

        /// <param name="read">Gives the answer for a Data, and nothing else goes into it. It is kept, so it is short whatever the Data holds.</param>
        public WaitingDataReads(Func<string, string> read) => _read = read;

        /// <summary>The answer for a Data; none when this node could not read it just now (it is out of memory), which is not kept: it is read again when it is next asked.</summary>
        // A caller keeping the answer across proposals must abandon that read on a local fault.
        public string Of(string data, bool forCache = false)
        {
            try { return _inMemory.GetValue(data, Kept); }
            catch (Exception ex) when (!forCache && Data.StateData.IsNodeLocalFault(ex)) { return ""; }
        }

        private string Kept(string data)
        {
            var digest = Digest(data);
            if (_byDigest.TryGet(digest, out var answer)) return answer;
            Interlocked.Increment(ref ReadsForTests);
            answer = _read(data);
            _byDigest.Set(digest, answer);
            return answer;
        }

        /// <summary>The SHA-256 of a text as it is in memory, in capital hex digits.</summary>
        internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));
    }
}
