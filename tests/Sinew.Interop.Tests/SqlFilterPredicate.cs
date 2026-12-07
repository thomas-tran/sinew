using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Azure.Messaging.ServiceBus;

namespace Sinew.Interop.Tests;

/// <summary>
/// A small evaluator for subscription-filter predicates written in the style of the Service Bus SQL filter, run over the properties a
/// message carries. It is test code written from the documented syntax. It is NOT the broker's evaluator, it has not been compared with
/// the broker's results, and a predicate that passes here may be rejected or evaluated differently by a real subscription.
/// </summary>
/// <remarks>
/// Supported: <c>=</c>, <c>&lt;&gt;</c>, <c>!=</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>AND</c>, <c>OR</c>, <c>NOT</c>,
/// parentheses, <c>IN (...)</c>, <c>LIKE</c> with <c>%</c> and <c>_</c>, <c>IS [NOT] NULL</c>, <c>EXISTS(name)</c>, string literals in single
/// quotes (<c>''</c> escapes a quote), integer and decimal literals, <c>TRUE</c> and <c>FALSE</c>, user properties by name or in
/// square brackets, and the system properties <c>sys.Label</c>, <c>sys.CorrelationId</c>, <c>sys.MessageId</c> and
/// <c>sys.ContentType</c>. A comparison with a missing property is false (not an error). A lookup function decides how names match; over a
/// <see cref="ServiceBusReceivedMessage"/> they match case-insensitively, because the Service Bus emulator does (EmulatorFilterRoutingTests;
/// the real service is not checked). String values still compare case-sensitively.
/// </remarks>
internal sealed class SqlFilterPredicate
{
    private readonly Func<Func<string, object?>, bool> _predicate;

    private SqlFilterPredicate(Func<Func<string, object?>, bool> predicate) => _predicate = predicate;

    public static SqlFilterPredicate Parse(string text)
    {
        var parser = new Parser(Tokenize(text), text);
        var predicate = parser.ParseOr();
        parser.ExpectEnd();
        return new SqlFilterPredicate(predicate);
    }

    /// <summary>Evaluates over the properties a Service Bus message carries: user properties plus the system properties named above.</summary>
    public bool Matches(ServiceBusReceivedMessage message) => Matches(name => name switch
    {
        "sys.Label" => message.Subject,
        "sys.CorrelationId" => message.CorrelationId,
        "sys.MessageId" => message.MessageId,
        "sys.ContentType" => message.ContentType,
        _ => message.ApplicationProperties.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value,
    });

    public bool Matches(Func<string, object?> lookup) => _predicate(lookup);

    private enum Kind
    {
        Name,
        Text,
        Number,
        Symbol,
        Word,
        End,
    }

    private readonly record struct Token(Kind Kind, string Text);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '\'')
            {
                var sb = new StringBuilder();
                i++;
                while (true)
                {
                    if (i >= text.Length)
                    {
                        throw new FormatException("Unterminated string literal in filter: " + text);
                    }

                    if (text[i] == '\'')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '\'')
                        {
                            sb.Append('\'');
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    sb.Append(text[i++]);
                }

                tokens.Add(new Token(Kind.Text, sb.ToString()));
            }
            else if (c == '[')
            {
                var end = text.IndexOf(']', i);
                if (end < 0)
                {
                    throw new FormatException("Unterminated [name] in filter: " + text);
                }

                tokens.Add(new Token(Kind.Name, text[(i + 1)..end]));
                i = end + 1;
            }
            else if (char.IsDigit(c) || (c == '-' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
            {
                var start = i++;
                while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.'))
                {
                    i++;
                }

                tokens.Add(new Token(Kind.Number, text[start..i]));
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var start = i++;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '.' or '-'))
                {
                    i++;
                }

                var word = text[start..i];
                var isKeyword = word.ToUpperInvariant() is "AND" or "OR" or "NOT" or "IN" or "LIKE" or "IS" or "NULL" or "TRUE" or "FALSE" or "EXISTS";
                tokens.Add(new Token(isKeyword ? Kind.Word : Kind.Name, isKeyword ? word.ToUpperInvariant() : word));
            }
            else
            {
                var two = i + 1 < text.Length ? text.Substring(i, 2) : string.Empty;
                if (two is "<>" or "!=" or "<=" or ">=")
                {
                    tokens.Add(new Token(Kind.Symbol, two));
                    i += 2;
                }
                else if (c is '=' or '<' or '>' or '(' or ')' or ',')
                {
                    tokens.Add(new Token(Kind.Symbol, c.ToString()));
                    i++;
                }
                else
                {
                    throw new FormatException($"Unexpected character '{c}' in filter: {text}");
                }
            }
        }

        tokens.Add(new Token(Kind.End, string.Empty));
        return tokens;
    }

    private sealed class Parser(List<Token> tokens, string source)
    {
        private int _position;

        private Token Current => tokens[_position];

        public void ExpectEnd()
        {
            if (Current.Kind != Kind.End)
            {
                throw new FormatException($"Unexpected '{Current.Text}' in filter: {source}");
            }
        }

        public Func<Func<string, object?>, bool> ParseOr()
        {
            var left = ParseAnd();
            while (IsWord("OR"))
            {
                _position++;
                var l = left;
                var r = ParseAnd();
                left = lookup => l(lookup) || r(lookup);
            }

            return left;
        }

        private Func<Func<string, object?>, bool> ParseAnd()
        {
            var left = ParseNot();
            while (IsWord("AND"))
            {
                _position++;
                var l = left;
                var r = ParseNot();
                left = lookup => l(lookup) && r(lookup);
            }

            return left;
        }

        private Func<Func<string, object?>, bool> ParseNot()
        {
            if (IsWord("NOT"))
            {
                _position++;
                var inner = ParseNot();
                return lookup => !inner(lookup);
            }

            return ParsePrimary();
        }

        private Func<Func<string, object?>, bool> ParsePrimary()
        {
            if (IsSymbol("("))
            {
                _position++;
                var inner = ParseOr();
                ExpectSymbol(")");
                return inner;
            }

            if (IsWord("EXISTS"))
            {
                _position++;
                ExpectSymbol("(");
                var name = NextName();
                ExpectSymbol(")");
                return lookup => lookup(name) is not null;
            }

            var left = ParseOperand();
            if (IsWord("IS"))
            {
                _position++;
                var negate = IsWord("NOT");
                if (negate)
                {
                    _position++;
                }

                ExpectWord("NULL");
                return lookup => (left(lookup) is null) != negate;
            }

            var not = IsWord("NOT");
            if (not)
            {
                _position++;
            }

            if (IsWord("IN"))
            {
                _position++;
                ExpectSymbol("(");
                var items = new List<Func<Func<string, object?>, object?>> { ParseOperand() };
                while (IsSymbol(","))
                {
                    _position++;
                    items.Add(ParseOperand());
                }

                ExpectSymbol(")");
                return lookup => left(lookup) is { } value && items.Exists(item => Compare(value, item(lookup)) == 0) != not;
            }

            if (IsWord("LIKE"))
            {
                _position++;
                var pattern = ParseOperand();
                return lookup => left(lookup) is string text && pattern(lookup) is string like && LikeToRegex(like).IsMatch(text) != not;
            }

            if (not)
            {
                throw new FormatException("NOT must be followed by IN or LIKE here: " + source);
            }

            if (Current.Kind == Kind.Symbol && Current.Text is "=" or "<>" or "!=" or "<" or "<=" or ">" or ">=")
            {
                var op = Current.Text;
                _position++;
                var right = ParseOperand();
                return lookup =>
                {
                    var comparison = Compare(left(lookup), right(lookup));
                    return comparison is { } c && op switch
                    {
                        "=" => c == 0,
                        "<>" or "!=" => c != 0,
                        "<" => c < 0,
                        "<=" => c <= 0,
                        ">" => c > 0,
                        _ => c >= 0,
                    };
                };
            }

            // A bare operand is only meaningful as a boolean property or literal.
            return lookup => left(lookup) is true;
        }

        private Func<Func<string, object?>, object?> ParseOperand()
        {
            var token = Current;
            _position++;
            switch (token.Kind)
            {
                case Kind.Text:
                    return _ => token.Text;
                case Kind.Number:
                    var number = decimal.Parse(token.Text, CultureInfo.InvariantCulture);
                    return _ => number;
                case Kind.Name:
                    return lookup => lookup(token.Text);
                case Kind.Word when token.Text is "TRUE" or "FALSE":
                    var flag = token.Text == "TRUE";
                    return _ => flag;
                default:
                    throw new FormatException($"Expected a property or a literal but found '{token.Text}' in filter: {source}");
            }
        }

        private bool IsWord(string word) => Current.Kind == Kind.Word && Current.Text == word;

        private bool IsSymbol(string symbol) => Current.Kind == Kind.Symbol && Current.Text == symbol;

        private void ExpectSymbol(string symbol)
        {
            if (!IsSymbol(symbol))
            {
                throw new FormatException($"Expected '{symbol}' but found '{Current.Text}' in filter: {source}");
            }

            _position++;
        }

        private void ExpectWord(string word)
        {
            if (!IsWord(word))
            {
                throw new FormatException($"Expected {word} but found '{Current.Text}' in filter: {source}");
            }

            _position++;
        }

        private string NextName()
        {
            var token = Current;
            if (token.Kind != Kind.Name)
            {
                throw new FormatException($"Expected a property name but found '{token.Text}' in filter: {source}");
            }

            _position++;
            return token.Text;
        }
    }

    /// <summary>Strings compare ordinally (case-sensitive); a number compares with a numeric property; anything with null is not comparable.</summary>
    private static int? Compare(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (left is string a && right is string b)
        {
            return string.CompareOrdinal(a, b);
        }

        if (left is bool x && right is bool y)
        {
            return x.CompareTo(y);
        }

        if (TryNumber(left, out var m) && TryNumber(right, out var n))
        {
            return m.CompareTo(n);
        }

        return null;
    }

    private static bool TryNumber(object value, out decimal number)
    {
        switch (value)
        {
            case decimal d:
                number = d;
                return true;
            case int or long or short or byte:
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            case double or float:
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            default:
                number = 0;
                return false;
        }
    }

    private static Regex LikeToRegex(string like)
    {
        var pattern = new StringBuilder("^");
        foreach (var c in like)
        {
            pattern.Append(c switch { '%' => ".*", '_' => ".", _ => Regex.Escape(c.ToString()) });
        }

        return new Regex(pattern.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    }
}
