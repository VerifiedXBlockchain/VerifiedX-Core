using System;
using System.Text;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A text is judged from a copy of its own bytes: the copy takes what the text takes written out, not what a text of
    /// its length could take at most, and a text of characters of two, three and four bytes is judged whole.
    /// </summary>
    public class BoundedJsonTextBufferTests
    {
        private static readonly JsonShape Any = new(MaxDepth: 8, MaxItems: int.MaxValue, MaxContainers: 64, MaxStringBytes: int.MaxValue);

        [Fact]
        public void JudgingALongText_TakesNoMoreThanItsOwnBytes()
        {
            // Six million plain characters are six million bytes; three bytes a character would be eighteen million.
            var text = "[\"" + new string('a', 6_000_000) + "\"]";

            var before = GC.GetAllocatedBytesForCurrentThread();
            var refusal = BoundedJson.Refusal(text, Any);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Null(refusal);
            Assert.True(allocated < 2L * text.Length, $"allocated {allocated} bytes for a text of {text.Length}");
        }

        [Fact]
        public void TextOfLongerCharacters_IsJudgedWhole_ToItsLastByte()
        {
            // 4,096 bytes exactly, the whole of the copy it is judged from: 1,364 characters of three bytes, one of two,
            // and the two quotes.
            var value = new string('\u6F22', 1_364) + "\u00E9";
            var text = "\"" + value + "\"";
            Assert.Equal(4_096, Encoding.UTF8.GetByteCount(text));

            Assert.Null(BoundedJson.Refusal(text, Any));
            Assert.Null(BoundedJson.Refusal(text, Any with { MaxStringBytes = 4_094 }));
            Assert.Contains("longer than 4093 bytes", BoundedJson.Refusal(text, Any with { MaxStringBytes = 4_093 }));

            // Characters outside the basic plane are two of a text's characters and four of its bytes.
            var pairs = "\"" + string.Concat(System.Linq.Enumerable.Repeat("\U0001F600", 1_023)) + "ab\"";
            Assert.Equal(4_096, Encoding.UTF8.GetByteCount(pairs));
            Assert.Null(BoundedJson.Refusal(pairs, Any));
            Assert.Contains("longer than 4093 bytes", BoundedJson.Refusal(pairs, Any with { MaxStringBytes = 4_093 }));

            // Half of such a character at the end of a text is written as the three bytes that stand for it.
            var half = "\"" + new string('a', 4_091) + "\uD83D\"";
            Assert.Equal(4_096, Encoding.UTF8.GetByteCount(half));
            Assert.Null(BoundedJson.Refusal(half, Any));
            Assert.Contains("longer than 4093 bytes", BoundedJson.Refusal(half, Any with { MaxStringBytes = 4_093 }));
        }
    }
}
