using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The full check of a transaction (TransactionValidatorService.VerifyTX) reads the clock only through ClockRules, and
    /// every clock rule there is listed as one a transaction can come to fail by waiting (ClockRules.Dying, which a block
    /// producer's precheck applies through ClockRules.ProducerRefusal) or one it can only come to pass. A clock rule added to
    /// VerifyTX outside ClockRules, or to ClockRules without a place in either list, fails here.
    /// </summary>
    public class ClockRulesTests
    {
        private static readonly string[] ClockReads =
        {
            "TimeUtil.", "NowForAgeRules", "NowForWaitRules", "DateTime.UtcNow", "DateTime.Now", "DateTimeOffset.UtcNow", "DateTimeOffset.Now",
            "GetReserveTime", "IsTxTimestampStale", "Environment.TickCount", "Stopwatch",
        };

        private static string Source(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", relative)))
                dir = dir.Parent;
            Assert.NotNull(dir);
            return File.ReadAllText(Path.Combine(dir!.FullName, "VerifiedXCore", relative));
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheFullCheck_ReadsTheClockOnlyThroughClockRules()
        {
            var validator = Source(Path.Combine("Services", "TransactionValidatorService.cs"));
            var lines = validator.Split('\n').Select((text, i) => (Text: text.Trim(), Line: i + 1))
                .Where(l => !l.Text.StartsWith("//") && !l.Text.StartsWith("///"))
                .Where(l => ClockReads.Any(read => l.Text.Contains(read))).ToList();
            Assert.True(lines.Count == 0, "Read the clock through ClockRules: " + string.Join("; ", lines.Select(l => $"line {l.Line}: {l.Text}")));
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryClockRule_IsListedAsDyingOrRipening_AndTheProducerAppliesEveryDyingOne()
        {
            var rules = typeof(ClockRules).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(m => m.Name).Where(n => n != nameof(ClockRules.ProducerRefusal)).Distinct().ToList();
            Assert.Empty(ClockRules.Dying.Intersect(ClockRules.Ripening));
            Assert.Empty(rules.Except(ClockRules.Dying).Except(ClockRules.Ripening));
            Assert.Empty(ClockRules.Dying.Concat(ClockRules.Ripening).Except(rules));

            var source = Source(Path.Combine("Services", "ClockRules.cs"));
            var start = source.IndexOf("public static string? ProducerRefusal(", StringComparison.Ordinal);
            var end = source.IndexOf("private static string? FunctionOf(", start, StringComparison.Ordinal);
            var body = source[start..end];
            Assert.All(ClockRules.Dying, rule => Assert.Matches(new Regex(@"\b" + rule + @"\("), body));
        }

        private static Transaction Adnr(object data) => new()
        {
            FromAddress = "xNameOwner", ToAddress = "Adnr_Base", TransactionType = TransactionType.ADNR, Timestamp = TimeUtil.GetTime(),
            Data = JsonConvert.SerializeObject(data),
        };

        [Fact]
        public void TheProducer_FindsEachDyingRuleThatCanBeReadFromTheTransaction()
        {
            var priorSigner = Globals.BtcNameSignerOwnsAddressHeight;
            try
            {
                var now = TimeUtil.GetTime();
                // A reserve account's payment that no longer unlocks 21 hours after the clock.
                Transaction ReservePayment(long unlock) => new()
                {
                    FromAddress = "xRBXsomeReserve", ToAddress = "xSomeone", TransactionType = TransactionType.TX, Timestamp = now, UnlockTime = unlock,
                };
                Assert.NotNull(ClockRules.ProducerRefusal(ReservePayment(TimeUtil.GetReserveTime(-3) - 1)));
                Assert.Null(ClockRules.ProducerRefusal(ReservePayment(TimeUtil.GetReserveTime(-3) + 600)));

                // A Bitcoin name creation's signed message, below and from the height its message names the owner.
                Globals.BtcNameSignerOwnsAddressHeight = long.MaxValue;
                Assert.NotNull(ClockRules.ProducerRefusal(Adnr(new { Function = "BTCAdnrCreate()", Message = (now - 31 * 60).ToString() })));
                Assert.Null(ClockRules.ProducerRefusal(Adnr(new { Function = "BTCAdnrCreate()", Message = now.ToString() })));
                Globals.BtcNameSignerOwnsAddressHeight = 0;
                Assert.NotNull(ClockRules.ProducerRefusal(Adnr(new { Function = "BTCAdnrCreate()", Message = $"{now - 31 * 60}:xNameOwner:a.btc" })));
                // A Bitcoin name transfer's acceptance.
                var tooOld = now - VerifiedXCore.Bitcoin.Services.BtcNameSignatures.TransferAcceptanceMaxAgeSeconds - 1;
                Assert.NotNull(ClockRules.ProducerRefusal(Adnr(new { Function = "BTCAdnrTransfer()", BTCToMessage = $"{tooOld}:xNameOwner:a.btc" })));
                Assert.Null(ClockRules.ProducerRefusal(Adnr(new { Function = "BTCAdnrTransfer()", BTCToMessage = $"{now}:xNameOwner:a.btc" })));

                // The hour.
                Assert.NotNull(ClockRules.ProducerRefusal(new Transaction { FromAddress = "xA", ToAddress = "xB", TransactionType = TransactionType.TX, Timestamp = now - Globals.MaxTxAgeSeconds - 1 }));
            }
            finally
            {
                Globals.BtcNameSignerOwnsAddressHeight = priorSigner;
            }
        }
    }
}
