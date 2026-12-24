using Newtonsoft.Json.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Who runs the seats (trust model of 3 December 2026, TM-V2). The safety assumption is that fewer than a third of P is
    /// dishonest, counted with the suspended seats that may come back to it (ValidatorSeats.InReference): the Base list keeps those an
    /// outage suspended, and a group that holds a third of them all has a third of P once its seats are back. When one operator
    /// runs a third of the seats, that assumption is a statement about the operator, and a reader has to see it. A validator names its operator in the "Operator" field of its own heartbeat or registration, which its
    /// key signs as part of the transaction: no party keeps the list, and each entry is checked by the transaction it came
    /// in. A validator's latest such transaction decides: a name declares it, an empty value withdraws it, and a transaction
    /// without the field (an older build) leaves the last declaration standing. A name that is not 1 to
    /// <see cref="OperatorNameMaxLength"/> plain characters counts as undeclared. Read-only, outside block validation.
    /// </summary>
    public static partial class SecurityFigures
    {
        public const int OperatorNameMaxLength = 64;
        public const string OperatorField = "Operator";

        public sealed class OperatorShare
        {
            public string Operator { get; set; } = "";
            public int Seats { get; set; }
            /// <summary>Its seats as a percentage of N, to two places.</summary>
            public decimal SharePercent { get; set; }
            /// <summary>A third of the seats or more: the dishonest bound of P is then about this one operator.</summary>
            public bool AtLeastAThird { get; set; }
            public List<string> Validators { get; set; } = new();
        }

        public sealed class OperatorDeclaration
        {
            public string Address { get; set; } = "";
            public string Operator { get; set; } = "";
            /// <summary>The transaction that carries it, signed by the validator's key, and the block it is in.</summary>
            public string TransactionHash { get; set; } = "";
            public long Height { get; set; }
        }

        /// <summary>What the shares are counted over: the seats in force, or before there are seats, the public validators.</summary>
        public const string BasisSeats = "seats", BasisPublicValidators = "public validators";

        /// <summary>What an operator name is, said with every figure: nobody checks it.</summary>
        public const string NamesAreSelfDeclared =
            "Each name is declared by the validator itself in its own signed heartbeat or registration. Nobody verifies it: a name says who a validator claims runs it, not who does.";

        public sealed class OperatorFigures
        {
            public long AsOfHeight { get; set; }
            /// <summary><see cref="BasisSeats"/>, or <see cref="BasisPublicValidators"/> before the seats are kept.</summary>
            public string Basis { get; set; } = BasisSeats;
            /// <summary><see cref="NamesAreSelfDeclared"/>.</summary>
            public string Names { get; set; } = NamesAreSelfDeclared;
            /// <summary>The seats counted: the set in force for the next block. 0 when the basis is the public validators.</summary>
            public long ChangePointHeight { get; set; }
            public int N { get; set; }
            /// <summary>By seats, most first (then by name).</summary>
            public List<OperatorShare> Declared { get; set; } = new();
            public int UndeclaredSeats { get; set; }
            public decimal UndeclaredSharePercent { get; set; }
            /// <summary>Each seat's declaration, with the transaction to check it against.</summary>
            public List<OperatorDeclaration> Declarations { get; set; } = new();
        }

        /// <summary>
        /// The operator name as declared, trimmed, or null when it is not 1 to 64 ASCII letters, digits, spaces or
        /// . - _ &amp; ' ( ) ,. ASCII only: a letter from another script that looks like a Latin one (a Cyrillic "а") would let
        /// one operator's seats pass for another's.
        /// </summary>
        public static string? OperatorName(string? raw)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > OperatorNameMaxLength) return null;
            return name.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == ' ' || ".-_&'(),".IndexOf(c) >= 0)) ? name : null;
        }

        /// <summary>What this validator puts in its heartbeats and registration: its configured operator, or "" (none).</summary>
        public static string DeclaredOperator() => OperatorName(Globals.ValidatorOperator) ?? "";

        /// <summary>
        /// The seats in force for the block after <paramref name="tip"/> and the operators they declared in the sign-of-life
        /// window (a seat with no transaction in it is suspended at the next change point). Null before the seats are kept.
        /// </summary>
        /// <summary>
        /// The operator each of <paramref name="addresses"/> declares in its latest register or heartbeat of the sign-of-life
        /// window up to <paramref name="tip"/> (see the class summary), by address; addresses with none are left out.
        /// </summary>
        internal static List<OperatorDeclaration> Declarations(long tip, HashSet<string> addresses)
        {
            var latest = new Dictionary<string, OperatorDeclaration?>(StringComparer.Ordinal);
            foreach (var (height, tx) in VBTCValidatorRegistry.ValidatorTxsWithin(tip, (int)Math.Min(int.MaxValue, Globals.SeatSignOfLifeBlocks)))
            {
                if (tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT && tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER) continue;
                if (string.IsNullOrEmpty(tx.FromAddress) || !addresses.Contains(tx.FromAddress)) continue;
                // Read once per kept transaction (VBTCValidatorRegistry.ReadOnce): (false, _) when it declares nothing.
                var asText = height >= Globals.DataDatesAsTextHeight;
                var (declares, name) = VBTCValidatorRegistry.ReadOnce(tx, asText ? "operator-text" : "operator", () =>
                {
                    JToken? field;
                    try { field = VerifiedXCore.Utilities.ConsensusData.ParseObjectNoDates(tx.Data, height)[OperatorField]; }
                    catch { return (false, (string?)null); }
                    if (field == null) return (false, (string?)null);          // an older build: the last declaration stands
                    return (true, field.Type == JTokenType.String ? OperatorName(field.Value<string>()) : null);
                });
                if (!declares) continue;
                latest[tx.FromAddress] = name == null ? null
                    : new OperatorDeclaration { Address = tx.FromAddress, Operator = name, TransactionHash = tx.Hash ?? "", Height = height };
            }
            return latest.Values.Where(d => d != null).Select(d => d!).OrderBy(d => d.Address, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Each operator's share of the seats in force for the block after <paramref name="tip"/>; before the seats are kept,
        /// of the public validators (the doc lists the shares from step 0), with <see cref="OperatorFigures.Basis"/> saying which.
        /// </summary>
        /// <summary>The public validators with a registration or heartbeat in the sign-of-life window up to <paramref name="tip"/>, the window the declarations are read in.</summary>
        private static List<string> PublicValidatorsSeen(long tip)
        {
            try
            {
                return VBTCValidatorRegistry.GetValidatorsSeenWithin(tip, (int)Math.Min(int.MaxValue, Globals.SeatSignOfLifeBlocks))
                    .Where(v => !v.IsS3C && !string.IsNullOrEmpty(v.ValidatorAddress)).Select(v => v.ValidatorAddress)
                    .Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
            }
            catch (Exception) { return new List<string>(); }   // a display: nothing to show rather than a failed route
        }

        internal static OperatorFigures? Operators(long tip)
        {
            var set = ValidatorSeats.SetInForceAt(tip + 1);
            var counted = set?.Members ?? PublicValidatorsSeen(tip);
            var declarations = Declarations(tip, new HashSet<string>(counted, StringComparer.Ordinal));
            var n = counted.Count;
            decimal Share(int count) => n == 0 ? 0 : Math.Round(count * 100M / n, 2);
            var declared = declarations
                .GroupBy(d => d.Operator, StringComparer.OrdinalIgnoreCase)
                .Select(g => new OperatorShare
                {
                    Operator = g.Select(d => d.Operator).OrderBy(x => x, StringComparer.Ordinal).First(),
                    Seats = g.Count(),
                    SharePercent = Share(g.Count()),
                    AtLeastAThird = g.Count() * 3 >= n,
                    Validators = g.Select(d => d.Address).ToList(),
                })
                .OrderByDescending(o => o.Seats).ThenBy(o => o.Operator, StringComparer.Ordinal).ToList();
            var undeclared = n - declarations.Count;
            return new OperatorFigures
            {
                AsOfHeight = tip,
                Basis = set == null ? BasisPublicValidators : BasisSeats,
                ChangePointHeight = set?.ChangePointHeight ?? 0,
                N = n,
                Declared = declared,
                UndeclaredSeats = undeclared,
                UndeclaredSharePercent = Share(undeclared),
                Declarations = declarations,
            };
        }
    }
}
