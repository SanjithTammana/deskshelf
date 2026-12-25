using System.Globalization;
using System.Text.RegularExpressions;

namespace DeskShelf;

internal static class SearchMath
{
    private const int Limit = 256;
    private const string Number = @"[0-9]*\.?[0-9]+(?:[eE][+-]?[0-9]+)?";
    private static readonly Regex Conversion = new(
        @"\A([+-]?" + Number + @")\s*([a-z]+)\s+in\s+([a-z]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private enum UnitKind { Length, Mass, Time, Temperature }
    private sealed record Unit(UnitKind Kind, double Scale, double Offset = 0);

    private static readonly Dictionary<string, Unit> Units = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mm"] = new(UnitKind.Length, 0.001), ["cm"] = new(UnitKind.Length, 0.01),
        ["m"] = new(UnitKind.Length, 1), ["km"] = new(UnitKind.Length, 1000),
        ["in"] = new(UnitKind.Length, 0.0254), ["inch"] = new(UnitKind.Length, 0.0254), ["inches"] = new(UnitKind.Length, 0.0254),
        ["ft"] = new(UnitKind.Length, 0.3048), ["foot"] = new(UnitKind.Length, 0.3048), ["feet"] = new(UnitKind.Length, 0.3048),
        ["yd"] = new(UnitKind.Length, 0.9144), ["mi"] = new(UnitKind.Length, 1609.344),
        ["mile"] = new(UnitKind.Length, 1609.344), ["miles"] = new(UnitKind.Length, 1609.344),
        ["g"] = new(UnitKind.Mass, 0.001), ["kg"] = new(UnitKind.Mass, 1),
        ["oz"] = new(UnitKind.Mass, 0.028349523125), ["lb"] = new(UnitKind.Mass, 0.45359237), ["lbs"] = new(UnitKind.Mass, 0.45359237),
        ["s"] = new(UnitKind.Time, 1), ["sec"] = new(UnitKind.Time, 1), ["min"] = new(UnitKind.Time, 60),
        ["h"] = new(UnitKind.Time, 3600), ["hr"] = new(UnitKind.Time, 3600), ["days"] = new(UnitKind.Time, 86400),
        ["c"] = new(UnitKind.Temperature, 1), ["f"] = new(UnitKind.Temperature, 5d / 9, 32),
        ["k"] = new(UnitKind.Temperature, 1, 273.15)
    };

    public static string? Answer(string? query)
    {
        if (query is null || query.Length > Limit) return null;
        query = query.Trim();
        var match = Conversion.Match(query);
        if (match.Success)
        {
            if (!ReadNumber(match.Groups[1].ValueSpan, out var amount)
                || !Units.TryGetValue(match.Groups[2].Value, out var from)
                || !Units.TryGetValue(match.Groups[3].Value, out var to) || from.Kind != to.Kind)
                return null;
            var converted = from == to ? amount : (amount - from.Offset) * (from.Scale / to.Scale) + to.Offset;
            return double.IsFinite(converted) ? $"{Format(converted)} {match.Groups[3].Value.ToLowerInvariant()}" : null;
        }
        return Sum(query) is { } sum ? Format(sum) : null;
    }

    private static string Format(double value) => (value == 0 ? 0 : value).ToString("G15", CultureInfo.InvariantCulture);

    private static bool ReadNumber(ReadOnlySpan<char> text, out double number) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static double? Sum(string query)
    {
        var values = new Stack<double>();
        var operators = new Stack<char>();
        var operand = true;
        var operation = false;
        var at = 0;
        while (at < query.Length)
        {
            var c = query[at++];
            if (char.IsWhiteSpace(c)) continue;
            if (operand)
            {
                if (c is '+' or '-' or '(')
                {
                    operators.Push(c == '(' ? '(' : c == '+' ? 'p' : 'n');
                    continue;
                }
                if (!char.IsAsciiDigit(c) && c != '.') return null;
                var start = at - 1;
                while (at < query.Length && (char.IsAsciiDigit(query[at]) || query[at] == '.')) at++;
                if (at < query.Length && query[at] is 'e' or 'E')
                {
                    at++;
                    if (at < query.Length && query[at] is '+' or '-') at++;
                    while (at < query.Length && char.IsAsciiDigit(query[at])) at++;
                }
                if (!ReadNumber(query.AsSpan(start, at - start), out var number)) return null;
                values.Push(number);
                operand = false;
                continue;
            }

            if (c == ')')
            {
                while (operators.TryPeek(out var top) && top != '(')
                    if (!Apply(values, operators.Pop())) return null;
                if (!operators.TryPop(out _)) return null;
                continue;
            }
            if (c == '%')
            {
                while (at < query.Length && char.IsWhiteSpace(query[at])) at++;
                if (!query.AsSpan(at).StartsWith("of", StringComparison.OrdinalIgnoreCase)) return null;
                at += 2;
            }
            else if (c is not ('+' or '-' or '*' or '/' or '^')) return null;

            while (operators.TryPeek(out var top) && (Priority(top) > Priority(c) || Priority(top) == Priority(c) && c != '^'))
                if (!Apply(values, operators.Pop())) return null;
            operators.Push(c);
            operand = operation = true;
        }
        if (operand || !operation) return null;
        while (operators.TryPop(out var op))
            if (!Apply(values, op)) return null;
        return values.Count == 1 ? values.Pop() : null;
    }

    private static int Priority(char op) => op switch { '^' => 4, 'p' or 'n' => 3, '*' or '/' or '%' => 2, '+' or '-' => 1, _ => 0 };

    private static bool Apply(Stack<double> values, char op)
    {
        if (op == '(' || !values.TryPop(out var right)) return false;
        if (op is 'p' or 'n')
        {
            values.Push(op == 'n' ? -right : right);
            return true;
        }
        if (!values.TryPop(out var left)) return false;
        var result = op switch
        {
            '+' => left + right, '-' => left - right, '*' => left * right, '/' => left / right,
            '%' => left / 100 * right, '^' => Math.Pow(left, right), _ => double.NaN
        };
        if (!double.IsFinite(result)) return false;
        values.Push(result);
        return true;
    }
}
