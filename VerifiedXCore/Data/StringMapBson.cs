using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// How a string-to-string map (an NFT's properties, for one) is stored. LiteDB reads a document field named
    /// "_type" as the name of the type to build the document as, and a map's keys are its document's fields, so a map
    /// with that key could not be read back and failed every typed read that returned its row.
    ///
    /// A map without that key is stored as it always was: one field per key. A map with it is stored with every key
    /// behind <see cref="KeyPrefix"/> and with the field <see cref="Marker"/> set to true. The marker is a boolean,
    /// which no value of a string map is, so a document is never taken for a marked one by its keys alone and every
    /// document written before reads as the keys it has. A map is read as the fields it has, without a type lookup, so
    /// a row written with a "_type" key before is readable too.
    /// </summary>
    public static class StringMapBson
    {
        internal const string TypeField = "_type";
        internal const string Marker = "_keysPrefixed";
        internal const string KeyPrefix = "=";

        public static void Register(BsonMapper mapper) =>
            mapper.RegisterType<Dictionary<string, string>>(Write, Read);

        internal static BsonValue Write(Dictionary<string, string> map)
        {
            var document = new BsonDocument();
            var prefixed = map.ContainsKey(TypeField);
            if (prefixed) document[Marker] = true;
            foreach (var (key, value) in map)
                document[prefixed ? KeyPrefix + key : key] = value == null ? BsonValue.Null : new BsonValue(value);
            return document;
        }

        internal static Dictionary<string, string> Read(BsonValue bson)
        {
            if (bson == null || !bson.IsDocument) return null!;
            var document = bson.AsDocument;
            var prefixed = document.TryGetValue(Marker, out var marker) && marker.IsBoolean && marker.AsBoolean;
            var map = new Dictionary<string, string>();
            foreach (var field in document)
            {
                if (prefixed && field.Key == Marker) continue;
                var key = prefixed && field.Key.StartsWith(KeyPrefix, StringComparison.Ordinal) ? field.Key.Substring(KeyPrefix.Length) : field.Key;
                map[key] = field.Value.IsNull ? null! : field.Value.IsString ? field.Value.AsString : field.Value.ToString();
            }
            return map;
        }
    }
}
