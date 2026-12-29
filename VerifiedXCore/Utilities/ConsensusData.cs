using System.Globalization;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using VerifiedXCore.Models;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// The one reader of a transaction's Data on the consensus paths from <see cref="Globals.StrictDataReaderHeight"/>.
    /// Data is read as RFC 8259 JSON with fixed settings, so every rule and every apply step that reads it reads the same
    /// values, and so does any other JSON reader:
    /// <list type="bullet">
    /// <item>a name used twice in one object is refused, and so are two names that differ only in the case of A-Z;</item>
    /// <item>comments, trailing commas, single quotes, unquoted names, hexadecimal and leading-zero numbers, NaN,
    /// undefined, constructors, unescaped control characters and anything after the value are refused;</item>
    /// <item>a number with a fraction or an exponent is read as a decimal, and refused when a decimal cannot hold it
    /// exactly (never read through double);</item>
    /// <item>strings stay strings (no date conversion), and an escape that is not valid UTF-16 is refused;</item>
    /// <item>nesting deeper than <see cref="MaxDepth"/> is refused;</item>
    /// <item>names are matched exactly: the indexers are ordinal, and <see cref="ToObject{T}(JToken)"/> refuses a name
    /// that matches a member only when case is ignored.</item>
    /// </list>
    /// Below the height the <c>Parse*</c> and <c>ToObject</c> entry points read exactly as the code they replace did.
    /// </summary>
    public static class ConsensusData
    {
        /// <summary>The deepest nesting accepted: an object or array inside 63 others.</summary>
        public const int MaxDepth = 64;

        /// <summary>The most significant digits a decimal holds exactly in every case.</summary>
        private const int MaxDecimalDigits = 28;

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static readonly JsonLoadSettings LoadSettings = new()
        {
            CommentHandling = CommentHandling.Load,
            DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
            LineInfoHandling = LineInfoHandling.Ignore,
        };

        /// <summary>The serializer typed reads use: no metadata properties, no type names, no date conversion.</summary>
        private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Decimal,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            TypeNameHandling = TypeNameHandling.None,
            MaxDepth = MaxDepth,
        });

        /// <summary>Whether the strict reader is in force for a transaction judged or applied at this height.</summary>
        public static bool IsStrict(long height) => height >= Globals.StrictDataReaderHeight;

        /// <summary>
        /// Reads Data with the strict rules. False, with the reason, when it is refused; never throws.
        /// </summary>
        public static bool TryRead(string? data, out JToken? token, out string? reason)
        {
            if (data != null)
            {
                // Inside TextReads.Once, the same text is read with the strict rules once.
                var read = TextReads.Of(data, TextReads.Mode.Strict, d => (Ok: ReadStrict(d, out var t, out var r), Token: t, Reason: r));
                (token, reason) = (read.Token, read.Reason);
                return read.Ok;
            }
            return ReadStrict(data, out token, out reason);
        }

        private static bool ReadStrict(string? data, out JToken? token, out string? reason)
        {
            token = null;
            if (data == null)
            {
                reason = "Data is empty.";
                return false;
            }
            reason = CheckSyntax(data);
            if (reason != null)
                return false;
            try
            {
                using var reader = new JsonTextReader(new StringReader(data))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Decimal,
                    MaxDepth = null, // CheckSyntax bounds the depth
                };
                token = JToken.ReadFrom(reader, LoadSettings);
                if (reader.Read())
                    throw new JsonReaderException("Additional content after the value.");
                return true;
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException)
            {
                token = null;
                reason = $"Data is not strict JSON: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// Data as an object, read exactly as <c>JObject.Parse</c> reads it, except that from
        /// <see cref="Globals.DataDatesAsTextHeight"/> a string stays the string it is. <c>JObject.Parse</c> turns date-shaped
        /// text (an ISO 8601 date with an offset) into a date in this node's time zone and reads it back reformatted, so two
        /// nodes in different time zones read the same Data as different text. Refuses nothing <c>JObject.Parse</c> accepts,
        /// so Data already on chain reads as before in every other way.
        /// </summary>
        public static JObject ParseObjectNoDates(string? data, long height)
        {
            if (height < Globals.DataDatesAsTextHeight)
                return data == null ? JObject.Parse(data!) : TextReads.ObjectParse(data);
            return ParseObjectNoDates(data);
        }

        /// <summary>
        /// A field read as a JSON boolean only: true or false for a JSON true or false, null for an absent field, a JSON null
        /// or anything else (a number, a string, an object). Never throws: a typed read of a number throws for one past the
        /// range it converts through.
        /// </summary>
        public static bool? StrictBool(JToken? token) =>
            token?.Type == JTokenType.Boolean ? (bool)token : null;

        /// <summary>
        /// Data as an object, read exactly as <c>JObject.Parse</c> reads it except that a string stays the string it is, at
        /// any height (see <see cref="ParseObjectNoDates(string?, long)"/>).
        /// </summary>
        public static JObject ParseObjectNoDates(string? data) =>
            data == null ? ReadObjectNoDates(data) : TextReads.Of(data, TextReads.Mode.ObjectNoDates, ReadObjectNoDates);

        private static JObject ReadObjectNoDates(string? data)
        {
            using var reader = new JsonTextReader(new StringReader(data!)) { DateParseHandling = DateParseHandling.None };
            var result = JObject.Load(reader);
            while (reader.Read()) { } // as JObject.Parse: the reader refuses anything after the object but a comment
            return result;
        }

        /// <summary>
        /// The text one field of Data holds, read as tokens: nothing is built of the rest. The same text as
        /// <c>(string?)ParseObjectNoDates(data)[name]</c>, or with <paramref name="inner"/> that field of the object
        /// <paramref name="name"/> holds; null too where that throws: Data that does not read as an object, or a field that holds an
        /// object or a list. For what a node decides for itself over many transactions. Numbers are converted all the same, so Data
        /// full of them takes nearly as long as built whole: a pass that comes back to the same transactions keeps the answers
        /// (<see cref="WaitingDataReads"/>). A fault of this node's own (it is out of memory) is thrown: it says nothing of the Data.
        /// </summary>
        public static string? TextOf(string? data, string name, string? inner = null)
        {
            if (string.IsNullOrEmpty(data)) return null;
            try
            {
                BeforeTextReadForTests?.Invoke();
                using var reader = new JsonTextReader(new StringReader(data)) { DateParseHandling = DateParseHandling.None };
                if (!NextValue(reader) || reader.TokenType != JsonToken.StartObject) return null;
                string? text = null;
                var (inside, ended) = (false, false); // inside: in the object the field name holds
                while (Next(reader))
                {
                    if (reader.TokenType == JsonToken.EndObject)
                    {
                        if (reader.Depth == 0) ended = true;
                        else if (reader.Depth == 1) inside = false;
                    }
                    else if (reader.TokenType == JsonToken.PropertyName && reader.Depth == (inside ? 2 : 1) && (string?)reader.Value == (inside ? inner : name))
                    {
                        text = null; // of a name given again the last counts
                        if (!NextValue(reader)) return null;
                        if (reader.TokenType is JsonToken.StartObject or JsonToken.StartArray or JsonToken.StartConstructor)
                            inside |= inner != null && reader.TokenType == JsonToken.StartObject;
                        else if (inside || inner == null)
                            text = (string?)JToken.ReadFrom(reader);
                    }
                }
                return ended ? text : null;
            }
            catch (Exception ex) when (!Data.StateData.IsNodeLocalFault(ex)) { return null; }
        }

        /// <summary>Tests only: runs before <see cref="TextOf"/> reads a field.</summary>
        internal static Action? BeforeTextReadForTests;

        /// <summary>Moves to the next token; false at the end of the text. A constructor without a name is refused, as when it is built.</summary>
        private static bool Next(JsonTextReader reader)
        {
            if (!reader.Read()) return false;
            if (reader.TokenType == JsonToken.StartConstructor && string.IsNullOrEmpty(reader.Value as string))
                throw new JsonReaderException("A constructor has no name.");
            return true;
        }

        /// <summary>Moves to the next token that is no comment; false at the end of the text.</summary>
        private static bool NextValue(JsonTextReader reader)
        {
            while (Next(reader))
                if (reader.TokenType != JsonToken.Comment) return true;
            return false;
        }

        /// <summary>
        /// Data as an array, read exactly as <c>JsonConvert.DeserializeObject&lt;JArray&gt;</c> reads it, except that from
        /// <see cref="Globals.DataDatesAsTextHeight"/> a string stays the string it is (see <see cref="ParseObjectNoDates"/>).
        /// </summary>
        public static JArray? ParseArrayNoDates(string? data, long height)
        {
            if (height < Globals.DataDatesAsTextHeight)
                return TextReads.Parsed(data!, text => JsonConvert.DeserializeObject<JArray>(text));
            return TextReads.Parsed(data!, text =>
            {
                var settings = JsonConvert.DefaultSettings?.Invoke() ?? new JsonSerializerSettings();
                settings.DateParseHandling = DateParseHandling.None;
                return JsonConvert.DeserializeObject<JArray>(text, settings);
            });
        }

        /// <summary>Reads Data with the strict rules; throws a <see cref="JsonReaderException"/> when it is refused.</summary>
        public static JToken Read(string? data) =>
            TryRead(data, out var token, out var reason) ? token! : throw new JsonReaderException(reason ?? "Data is refused.");

        /// <summary>Data as an object. From the height the strict read, below it <c>JObject.Parse</c>; throws as that does.</summary>
        public static JObject ParseObject(string? data, long height)
        {
            if (!IsStrict(height))
                return data == null ? JObject.Parse(data!) : TextReads.ObjectParse(data);
            return Read(data) as JObject ?? throw new JsonReaderException("Data is not a JSON object.");
        }

        /// <summary>
        /// Data as an array. From the height the strict read, below it <c>JsonConvert.DeserializeObject&lt;JArray&gt;</c>;
        /// throws as that does.
        /// </summary>
        public static JArray ParseArray(string? data, long height)
        {
            if (!IsStrict(height))
                return TextReads.Parsed(data!, text => JsonConvert.DeserializeObject<JArray>(text))!;
            return Read(data) as JArray ?? throw new JsonReaderException("Data is not a JSON array.");
        }

        /// <summary>
        /// A typed read of part of Data. From the height <see cref="ToObject{T}(JToken)"/>, below it
        /// <c>token.ToObject&lt;T&gt;()</c>.
        /// </summary>
        public static T? ToObject<T>(JToken token, long height) => IsStrict(height) ? ToObject<T>(token) : TextReads.Parsed(token, t => t.ToObject<T>());

        /// <summary>
        /// A typed read of a token the strict reader gave. Newtonsoft binds a name to a member ignoring case when no
        /// member has that exact name, so <c>"amount"</c> filled <c>Amount</c> for a typed reader and nothing for an
        /// indexer: a name that matches a member only when case is ignored is refused, at every level.
        /// </summary>
        public static T? ToObject<T>(JToken token) => TextReads.Parsed(token, t =>
        {
            var mismatch = CaseMismatch(t, typeof(T), 0);
            if (mismatch != null)
                throw new JsonSerializationException($"Data names \"{mismatch}\" in a case its reader does not use.");
            return t.ToObject<T>(Serializer);
        });

        /// <summary>
        /// Whether a default reader would see an object or an array at the start of Data (after any whitespace and
        /// comments). Such Data is read as a structure by some rule or apply step, so from the height it must pass the
        /// strict reader. Plain text, such as a memo, is not; nor is a lone value followed by text ("2 coffees").
        /// </summary>
        public static bool IsJsonShaped(string? data)
        {
            if (string.IsNullOrEmpty(data))
                return false;
            try
            {
                using var reader = new JsonTextReader(new StringReader(data)) { DateParseHandling = DateParseHandling.None, MaxDepth = null };
                while (reader.Read())
                {
                    if (reader.TokenType == JsonToken.Comment)
                        continue;
                    if (reader.TokenType != JsonToken.StartObject && reader.TokenType != JsonToken.StartArray)
                        return false;
                    reader.Skip();
                    return true;
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException) { }
            return false;
        }

        /// <summary>
        /// From <see cref="Globals.StrictDataReaderHeight"/> a transaction's Data that is a JSON object or array
        /// (<see cref="IsJsonShaped"/>) passes the strict reader, on admission and in a block, so validation and state
        /// application only ever read Data the strict reader accepts. Private transactions' payloads have their own
        /// codec. Null when the rule passes.
        /// </summary>
        public static string? Refusal(Transaction tx, long height)
        {
            if (tx == null || !IsStrict(height) || string.IsNullOrEmpty(tx.Data)
                || Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType))
                return null;
            if (!IsJsonShaped(tx.Data))
                return null;
            return TryRead(tx.Data, out _, out var reason) ? null : $"A transaction's Data must be strict JSON. {reason}";
        }

        /// <summary>
        /// Why a transaction's Data is refused for text shaped as a date that no date can hold, or null. Such Data is JSON to a
        /// reader that keeps strings as written, and throws in one that turns date-shaped text into dates, so two rules could
        /// answer differently for one transaction. Not asked of transactions that quote what others wrote or signed (evidence,
        /// attestations, a Base burn's refund with the destination its burner named): their sender cannot choose other text.
        /// </summary>
        public static string? DateTextRefusal(Transaction tx) =>
            tx == null || string.IsNullOrEmpty(tx.Data)
            || tx.TransactionType is TransactionType.VALIDATOR_EVIDENCE or TransactionType.VBTC_V2_BRIDGE_BURN_REFUND
            || Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
            || Reads(tx.Data, DateParseHandling.DateTime) || !Reads(tx.Data, DateParseHandling.None)
                ? null
                : $"{Services.TransactionValidatorService.UnreadableDataPrefix}it carries text written as a date that no date can hold.";

        /// <summary>Whether Data reads to its end as JSON with date-shaped text treated as <paramref name="dates"/> says.</summary>
        private static bool Reads(string data, DateParseHandling dates) =>
            TextReads.Of(data, dates == DateParseHandling.None ? TextReads.Mode.ScanAsWritten : TextReads.Mode.ScanWithDates, d => Scans(d, dates));

        private static bool Scans(string data, DateParseHandling dates)
        {
            try
            {
                using var reader = new JsonTextReader(new StringReader(data)) { DateParseHandling = dates, SupportMultipleContent = true, MaxDepth = null };
                while (reader.Read()) { }
                return reader.Depth == 0; // not cut off inside an object or an array
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException) { return false; }
        }

        // ── The syntax pass ─────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The RFC 8259 grammar, the name rules, the number rule and the depth, read token by token with
        /// System.Text.Json's reader (which allows none of Newtonsoft's extensions). Null when the text passes.
        /// </summary>
        private static string? CheckSyntax(string data)
        {
            byte[] bytes;
            try { bytes = StrictUtf8.GetBytes(data); }
            catch (EncoderFallbackException) { return "Data holds text that is not valid UTF-16."; }

            var reader = new System.Text.Json.Utf8JsonReader(bytes, new System.Text.Json.JsonReaderOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
                MaxDepth = MaxDepth,
            });
            // The names seen in each open object, exactly and with A-Z folded.
            var names = new Stack<(HashSet<string> Exact, HashSet<string> Folded)?>();
            try
            {
                while (reader.Read())
                {
                    switch (reader.TokenType)
                    {
                        case System.Text.Json.JsonTokenType.StartObject:
                            names.Push((new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal)));
                            break;
                        case System.Text.Json.JsonTokenType.StartArray:
                            names.Push(null);
                            break;
                        case System.Text.Json.JsonTokenType.EndObject:
                        case System.Text.Json.JsonTokenType.EndArray:
                            names.Pop();
                            break;
                        case System.Text.Json.JsonTokenType.PropertyName:
                            {
                                var name = reader.GetString()!;
                                var seen = names.Peek()!.Value;
                                if (!seen.Exact.Add(name))
                                    return $"Data names \"{name}\" twice in one object.";
                                if (!seen.Folded.Add(FoldAsciiCase(name)))
                                    return $"Data names \"{name}\" in two spellings in one object.";
                                break;
                            }
                        case System.Text.Json.JsonTokenType.String:
                            reader.GetString(); // an escape that is not valid UTF-16 throws
                            break;
                        case System.Text.Json.JsonTokenType.Number:
                            {
                                var text = Encoding.ASCII.GetString(reader.ValueSpan);
                                if (!NumberFitsDecimal(text))
                                    return $"Data holds the number {text}, which a decimal cannot hold exactly.";
                                break;
                            }
                    }
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
            {
                return $"Data is not strict JSON: {ex.Message}";
            }
            return null;
        }

        /// <summary>A-Z folded to a-z and nothing else, so the result never depends on a machine's culture tables.</summary>
        public static string FoldAsciiCase(string name)
        {
            var chars = name.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
                if (chars[i] >= 'A' && chars[i] <= 'Z')
                    chars[i] = (char)(chars[i] + 32);
            return new string(chars);
        }

        /// <summary>
        /// Whether a JSON number reads exactly. An integer (no fraction, no exponent) is read exactly as a long or a
        /// BigInteger. Any other number is read as a decimal, so it must be one: its value, digits and power of ten,
        /// equal the decimal's (1E-30 and 0.1000000000000000000000000000001 would round silently).
        /// </summary>
        private static bool NumberFitsDecimal(string text)
        {
            if (text.IndexOfAny(new[] { '.', 'e', 'E' }) < 0)
                return true;
            if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return false;
            var (digits, exponent) = Normalize(text);
            if (digits.Length == 0)
                return value == 0M;
            if (digits.Length > MaxDecimalDigits)
                return false;
            var (valueDigits, valueExponent) = Normalize(value);
            return valueDigits == digits && valueExponent == exponent;
        }

        /// <summary>A number's significant digits (no leading or trailing zeros) and the power of ten of the last one.</summary>
        private static (string Digits, long Exponent) Normalize(string text)
        {
            var body = text.TrimStart('-');
            long exponent = 0;
            var e = body.IndexOfAny(new[] { 'e', 'E' });
            if (e >= 0)
            {
                if (!long.TryParse(body[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
                    return ("overflow", long.MinValue);
                body = body[..e];
            }
            var dot = body.IndexOf('.');
            if (dot >= 0)
            {
                exponent -= body.Length - dot - 1;
                body = body.Remove(dot, 1);
            }
            body = body.TrimStart('0');
            var trimmed = body.TrimEnd('0');
            exponent += body.Length - trimmed.Length;
            return (trimmed, exponent);
        }

        private static (string Digits, long Exponent) Normalize(decimal value)
        {
            var bits = decimal.GetBits(value);
            var scale = (bits[3] >> 16) & 0xFF;
            var mantissa = new BigInteger((uint)bits[0]) | (new BigInteger((uint)bits[1]) << 32) | (new BigInteger((uint)bits[2]) << 64);
            var digits = mantissa.IsZero ? "" : mantissa.ToString(CultureInfo.InvariantCulture);
            var trimmed = digits.TrimEnd('0');
            return (trimmed, -scale + (digits.Length - trimmed.Length));
        }

        /// <summary>
        /// The first name, at any level, that matches a member of the type it is read into only when case is ignored;
        /// null when there is none.
        /// </summary>
        private static string? CaseMismatch(JToken token, Type type, int depth)
        {
            if (depth > MaxDepth)
                return null;
            var contract = Serializer.ContractResolver.ResolveContract(Nullable.GetUnderlyingType(type) ?? type);
            switch (contract)
            {
                case JsonObjectContract objectContract when token is JObject obj:
                    foreach (var property in obj.Properties())
                    {
                        var exact = objectContract.Properties.FirstOrDefault(p => string.Equals(p.PropertyName, property.Name, StringComparison.Ordinal));
                        if (exact == null)
                        {
                            if (objectContract.Properties.Any(p => !p.Ignored && string.Equals(p.PropertyName, property.Name, StringComparison.OrdinalIgnoreCase)))
                                return property.Name;
                            continue;
                        }
                        if (exact.PropertyType != null && CaseMismatch(property.Value, exact.PropertyType, depth + 1) is { } inner)
                            return inner;
                    }
                    return null;
                case JsonArrayContract arrayContract when token is JArray array && arrayContract.CollectionItemType != null:
                    foreach (var item in array)
                        if (CaseMismatch(item, arrayContract.CollectionItemType, depth + 1) is { } inner)
                            return inner;
                    return null;
                case JsonDictionaryContract dictionaryContract when token is JObject dict && dictionaryContract.DictionaryValueType != null:
                    foreach (var property in dict.Properties())
                        if (CaseMismatch(property.Value, dictionaryContract.DictionaryValueType, depth + 1) is { } inner)
                            return inner;
                    return null;
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// One read of a transaction's Data for many readers: inside <see cref="Once{T}"/> (the block producer's facts of a row,
    /// Data.CandidateFacts, and its full check of a candidate) each way of reading that text (<see cref="Mode"/>) reads it once, and every reader that reads it the
    /// same way gets that result, a value or the exception it threw. Outside it, each reads the text itself, as before. The
    /// readers given a shared result only read it.
    /// </summary>
    internal static class TextReads
    {
        internal enum Mode { DeserializeArray, ObjectParse, TokenParse, ObjectNoDates, Strict, ScanAsWritten, ScanWithDates }

        private sealed class Memo
        {
            public Memo(string text) => Text = text;
            public string Text { get; }
            public Dictionary<Mode, (object? Value, Exception? Error)> Reads { get; } = new();
        }

        // Flows with the work across awaits (a full check is asynchronous), and is put back as each scope ends.
        private static readonly System.Threading.AsyncLocal<Memo?> _current = new();
        private static Memo? _memo { get => _current.Value; set => _current.Value = value; }

        /// <summary>Runs <paramref name="read"/> with <paramref name="text"/> read once for each way it is read.</summary>
        public static T Once<T>(string? text, Func<T> read)
        {
            if (text == null) return read();
            var prior = _memo;
            _memo = new Memo(text);
            try { return read(); }
            finally { _memo = prior; }
        }

        /// <summary>As <see cref="Once{T}"/>, for a scope: until disposed, <paramref name="text"/> is read once for each way it is read.</summary>
        public static Scope Holding(string? text)
        {
            var prior = _memo;
            if (text != null) _memo = new Memo(text);
            return Scope.After(prior);
        }

        /// <summary>A scope of <see cref="Holding"/>: puts back what was before it when disposed.</summary>
        public readonly struct Scope : IDisposable
        {
            private readonly Memo? _prior;
            private Scope(Memo? prior) => _prior = prior;
            internal static Scope After(object? prior) => new((Memo?)prior);
            public void Dispose() => _memo = _prior;
        }

        /// <summary><paramref name="parse"/> of <paramref name="text"/>, or what it gave the first time inside <see cref="Once{T}"/>.</summary>
        public static T Of<T>(string text, Mode mode, Func<string, T> parse)
        {
            var memo = _memo;
            System.Threading.Interlocked.Increment(ref _askedForTests);
            if (memo == null || !ReferenceEquals(memo.Text, text)) { System.Threading.Interlocked.Increment(ref _parsesForTests); return Parsed(text, parse); }
            lock (memo)
            {
                if (memo.Reads.TryGetValue(mode, out var read))
                {
                    if (read.Error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(read.Error).Throw();
                    return (T)read.Value!;
                }
                try
                {
                    System.Threading.Interlocked.Increment(ref _parsesForTests);
                    var value = parse(text);
                    memo.Reads[mode] = (value, null);
                    return value;
                }
                catch (Exception ex) when (!Data.StateData.IsOutOfMemory(ex)) // that one says nothing of the text: the next to ask reads it again
                {
                    memo.Reads[mode] = (null, ex);
                    throw;
                }
            }
        }

        /// <summary>
        /// <paramref name="parse"/> of <paramref name="text"/>, or of a part read of it. That this node was out of memory for it is noted as it is thrown
        /// (<see cref="Data.StateData.IsOutOfMemory"/>), so a verdict reached through a catch that answered for it is known to be none.
        /// </summary>
        internal static T Parsed<TText, T>(TText text, Func<TText, T> parse)
        {
            try { return parse(text); }
            catch (Exception ex) when (Data.StateData.IsOutOfMemory(ex)) { throw; }
        }

        /// <summary>How many times a text was read through here, and asked for (tests).</summary>
        internal static long ParsesForTests => System.Threading.Interlocked.Read(ref _parsesForTests);
        internal static long AskedForTests => System.Threading.Interlocked.Read(ref _askedForTests);
        private static long _parsesForTests, _askedForTests;

        public static JArray? DeserializeArray(string text) => Of(text, Mode.DeserializeArray, t => JsonConvert.DeserializeObject<JArray>(t));
        public static JObject ObjectParse(string text) => Of(text, Mode.ObjectParse, JObject.Parse);
        public static JToken TokenParse(string text) => Of(text, Mode.TokenParse, JToken.Parse);
    }
}
