using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// The conditions of LiteDB.Query, with their values given as parameters. LiteDB.Query writes the value into the
    /// condition's text; the database compiles each text it has not seen, and keeps what it compiled for as long as the node
    /// runs. A look-up by a value that is new each time (a hash, an amount, a list of coins) then took longer to prepare than to
    /// run, 3 ms for fifty coins, and left memory behind each time. With parameters the text is the same every time: the
    /// same condition, read through the same index, giving the same rows in the same order.
    /// </summary>
    internal static class DbQuery
    {
        public static BsonExpression EQ(string field, BsonValue value) => BsonExpression.Create(field + " = @0", value);
        /// <summary>One of the values <paramref name="field"/> gives, an expression over a list, is <paramref name="value"/>.</summary>
        public static BsonExpression AnyEQ(string field, BsonValue value) => BsonExpression.Create(field + " ANY = @0", value);
        public static BsonExpression GT(string field, BsonValue value) => BsonExpression.Create(field + " > @0", value);
        public static BsonExpression GTE(string field, BsonValue value) => BsonExpression.Create(field + " >= @0", value);
        public static BsonExpression LT(string field, BsonValue value) => BsonExpression.Create(field + " < @0", value);
        /// <summary>From <paramref name="start"/> to <paramref name="end"/>, both included.</summary>
        public static BsonExpression Between(string field, BsonValue start, BsonValue end) => BsonExpression.Create(field + " BETWEEN @0 AND @1", start, end);
        /// <summary>
        /// Text that starts with <paramref name="value"/>. As in LiteDB.Query, % and _ in it stand for any text and any character,
        /// and an empty one is refused: every text starts with it.
        /// </summary>
        public static BsonExpression StartsWith(string field, string value) => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentNullException(nameof(value))
            : BsonExpression.Create(field + " LIKE @0", new BsonValue(value + "%"));
        public static BsonExpression In(string field, IEnumerable<BsonValue> values) => BsonExpression.Create(field + " IN @0", new BsonArray(values));
    }
}
