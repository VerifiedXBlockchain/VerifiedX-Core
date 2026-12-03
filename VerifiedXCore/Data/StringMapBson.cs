using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// How a string-to-string map (an NFT's properties, for one) is stored. LiteDB reads a document field named
    /// "_type" as the name of the type to build the document as, and a map's keys are its document's fields, so a map
    /// with that key could not be read back and failed every typed read that returned its row. A key that is "type"
    /// after one or more underscores is stored with one underscore more and read back without it; every other key is
    /// stored as it is. A map is read as the fields it has, so a row written with a "_type" key before is readable too.
    /// </summary>
    public static class StringMapBson
    {
        public static void Register(BsonMapper mapper) =>
            mapper.RegisterType<Dictionary<string, string>>(
                map =>
                {
                    var document = new BsonDocument();
                    foreach (var (key, value) in map)
                        document[Stored(key)] = value == null ? BsonValue.Null : new BsonValue(value);
                    return document;
                },
                bson =>
                {
                    if (bson == null || !bson.IsDocument) return null!;
                    var map = new Dictionary<string, string>();
                    foreach (var field in bson.AsDocument)
                        map[Read(field.Key)] = field.Value.IsNull ? null! : field.Value.IsString ? field.Value.AsString : field.Value.ToString();
                    return map;
                });

        /// <summary>"type" after one or more underscores: "_type", "__type", and so on.</summary>
        private static bool TypeAfterUnderscores(string key) =>
            key.Length >= 5 && key.EndsWith("type", StringComparison.Ordinal) && key.AsSpan(0, key.Length - 4).TrimStart('_').IsEmpty;

        internal static string Stored(string key) => TypeAfterUnderscores(key) ? "_" + key : key;

        /// <summary>The key a stored field stands for. A bare "_type" is only ever a row written before keys were stored this way.</summary>
        internal static string Read(string field) => field.Length > 5 && TypeAfterUnderscores(field) ? field.Substring(1) : field;
    }
}
