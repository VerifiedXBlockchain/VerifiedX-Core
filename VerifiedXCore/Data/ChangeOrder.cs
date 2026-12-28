using System.Globalization;
using LiteDB;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// Rows of the contract state read by an index in the order they were last changed (LastModifiedHeight, then id), for a reader that
    /// stops after a while and goes on later from the place it got to. A row that is made, changes hands or is written again meanwhile
    /// comes after that place: nothing is missed, and nothing that stayed as it was is read twice.
    ///
    /// A place is an index key: whose row it is, the height and the id. Whose a row is can be whatever text a transaction names. An index
    /// key over 1,023 bytes is refused with its write, and how texts of other characters than letters and digits sort depends on the machine
    /// (its version of the sort rules, a half character kept as another), so that a reader could miss rows or go round for ever. So a text
    /// that is no address, longer than any or with other characters, has no such key (<see cref="IndexBy"/>): the row is written as before
    /// and is found under no one. Its key is empty where the database might still take the text for an address, which it does not when the
    /// text has a sign or a space in it, as names and the chain's own placeholder addresses (Token_Base) have, of whose rows there can be any
    /// number: those have a null key and are read by no one.
    /// </summary>
    internal static class ChangeOrder
    {
        /// <summary>The height part of an index expression. (A row older than the field counts as changed at 0.)</summary>
        internal const string HeightExpression = "FORMAT(COALESCE($.LastModifiedHeight, 0), 'D19')";

        /// <summary>The index expression for the rows of whom <paramref name="whose"/> names, each with its <paramref name="id"/>.</summary>
        internal static string IndexBy(string whose, string id) => IndexById(whose, $"{HeightExpression} + '|' + {id}");

        /// <summary>The same bounded owner prefix with the requested ordering inside each owner.</summary>
        internal static string IndexById(string whose, string id) => $"IIF(IS_MATCH({whose}, '{SignOrSpace}') = true, null, IIF(IS_MATCH({whose}, '[^0-9A-Za-z]') = true OR LENGTH({whose}) > 128, '', {whose} + '|' + {id}))";
        /// <summary>The characters of ASCII that are seen and are no letter or digit: the sort rules a node's database is made with (en-US) leave none of them out of a comparison, as those of some languages do.</summary>
        private const string SignOrSpace = "[ -/:-@[-`{-~]";

        /// <summary>How many rows one query takes at most, and how long it goes on for: a document can be some megabytes.</summary>
        internal const int RowsAQuery = 64;
        internal const int QueryMs = 50;

        /// <summary>Called for each row read (tests count them, and move their clocks).</summary>
        internal static Action? RowReadForTests;

        internal static string Key(string? whose, long height, string id) => Start(whose) + Number(height) + "|" + id;
        internal static string Number(long n) => n.ToString("D19", CultureInfo.InvariantCulture);
        /// <summary>Before the first row of <paramref name="whose"/>, and after the last.</summary>
        internal static string Start(string? whose) => whose + "|";
        internal static string End(string? whose) => whose + "|9999999999999999999";

        /// <summary>How the index orders two places: as the database compares text.</summary>
        internal static int Compare(string a, string b) => DbContext.DB_SmartContractStateTrei.Collation.Compare(a, b);

        /// <summary>
        /// The rows of <paramref name="whose"/> after <paramref name="place"/> ("" for all), each with its place, read a few at a time as
        /// they are asked for. The database compares without regard to letter case, and a text can be made to sort among another's rows, so
        /// rows of others can be among them: the caller compares, and goes on after them too.
        /// </summary>
        internal static IEnumerable<(string Place, TRow Row)> After<TDoc, TRow>(Func<ILiteCollection<TDoc>?> rows, string index, string whose, string place,
            Func<ILiteQueryable<TDoc>, ILiteQueryableResult<TRow>> select, Func<TRow, string> placeOf)
        {
            if (place.Length == 0) place = Start(whose);
            while (rows() is { } collection)
            {
                var more = false;
                foreach (var row in AFew(select(collection.Query().Where(BsonExpression.Create(index + " BETWEEN @0 AND @1", place, End(whose))).OrderBy(BsonExpression.Create(index)))))
                {
                    var at = placeOf(row);
                    if (at == place && !more) continue; // the one the last query ended with
                    (place, more) = (at, true);
                    yield return (at, row);
                }
                if (!more) yield break;
            }
        }

        /// <summary>All rows of <paramref name="whose"/>, and of others among them as <see cref="After"/> has them, in one query: for a block, which waits for all of them.</summary>
        internal static IEnumerable<T> All<T>(ILiteCollection<T> rows, string index, string whose) => Read(rows, BsonExpression.Create(index + " BETWEEN @0 AND @1", Start(whose), End(whose)));

        /// <summary>The rows of a text that is no address, but that the database might take for one.</summary>
        internal static IEnumerable<T> OfNoAddress<T>(ILiteCollection<T> rows, string index) => Read(rows, DbQuery.EQ(index, ""));

        internal static IEnumerable<T> Read<T>(ILiteCollection<T> rows, BsonExpression which)
        {
            foreach (var row in rows.Query().Where(which).ToEnumerable())
            {
                RowReadForTests?.Invoke();
                yield return row;
            }
        }

        /// <summary>The first rows of a query: as many as fit its limits, and two at least where there are two.</summary>
        internal static List<T> AFew<T>(ILiteQueryableResult<T> query)
        {
            var (rows, from) = (new List<T>(), Environment.TickCount64);
            foreach (var row in query.Limit(RowsAQuery).ToEnumerable())
            {
                RowReadForTests?.Invoke();
                rows.Add(row);
                if (rows.Count > 1 && Environment.TickCount64 - from >= QueryMs) break;
            }
            return rows;
        }

        /// <summary>
        /// Where a later reader goes on: after <paramref name="place"/>, but not past the heights whose writes were all there when this
        /// one began (<paramref name="through"/>: StateData.StateAppliedThrough, read before the first row). The rows of a block that is
        /// being applied are written in any order, so one that sorts before the place may still come.
        /// </summary>
        internal static string Settled(string place, string whose, long through)
        {
            var settled = Start(whose) + Number(through + 1);
            return place.Length == 0 || Compare(place, settled) < 0 ? place : settled;
        }
    }
}
