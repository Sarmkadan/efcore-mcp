using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EfCoreMcp.Core.Services;

/// <summary>
/// Parses the query_entity filter mini-language into an expression tree without Dynamic LINQ.
/// The accepted grammar is a closed subset: comparisons (==, !=, &lt;, &lt;=, &gt;, &gt;=) between a mapped
/// property and a parameter or literal, Contains/StartsWith/EndsWith on string properties, &amp;&amp;/and,
/// ||/or and parentheses. Anything else is rejected, and the filter text never reaches the database.
/// </summary>
internal static class EntityFilterParser
{
    private const int MaxNestingDepth = 64;

    private static readonly HashSet<string> ComparisonOperators = ["==", "!=", "<", "<=", ">", ">="];

    private static readonly HashSet<Type> NumericTypes =
    [
        typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
        typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)
    ];

    /// <summary>
    /// Parses <paramref name="filter"/> into a predicate over <paramref name="entityType"/>'s CLR type.
    /// </summary>
    /// <param name="filter">Filter text such as <c>Name == @0 &amp;&amp; Age &gt; @1</c>.</param>
    /// <param name="parameters">Values for <c>@name</c> references, keyed without the '@'.</param>
    /// <param name="entityType">Entity whose non-shadow scalar properties may be referenced.</param>
    /// <returns>A lambda of type <c>Func&lt;TEntity, bool&gt;</c> for the entity's CLR type.</returns>
    /// <exception cref="InvalidOperationException">Thrown for syntax errors, unknown properties or operators, undefined parameters, or values that do not fit the property type.</exception>
    public static LambdaExpression Parse(string filter, IReadOnlyDictionary<string, object> parameters, IEntityType entityType)
    {
        if (string.IsNullOrWhiteSpace(filter))
            throw new InvalidOperationException("Filter expression cannot be null or whitespace.");

        var tokens = Tokenize(filter);
        return new Parser(tokens, parameters, entityType).ParseFilter();
    }

    private enum TokenKind { Identifier, Parameter, String, Number, Operator, OpenParen, CloseParen, Dot, End }

    private readonly record struct Token(TokenKind Kind, string Text, int Position);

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
                continue;
            }

            var start = i;
            if (char.IsLetter(c) || c == '_')
            {
                i = ScanWhile(text, i, IsWordChar);
                tokens.Add(new Token(TokenKind.Identifier, text[start..i], start));
            }
            else if (c == '@')
            {
                i = ScanWhile(text, i + 1, IsWordChar);
                if (i == start + 1)
                    throw new InvalidOperationException($"Parameter name expected after '@' at position {start}.");
                tokens.Add(new Token(TokenKind.Parameter, text[(start + 1)..i], start));
            }
            else if (c == '\'')
            {
                var value = ReadStringLiteral(text, ref i);
                tokens.Add(new Token(TokenKind.String, value, start));
            }
            else if (char.IsDigit(c) || (c == '-' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
            {
                i = ScanWhile(text, i + 1, char.IsDigit);
                if (i + 1 < text.Length && text[i] == '.' && char.IsDigit(text[i + 1]))
                    i = ScanWhile(text, i + 1, char.IsDigit);
                tokens.Add(new Token(TokenKind.Number, text[start..i], start));
            }
            else if (c is '=' or '!' or '<' or '>' or '&' or '|')
            {
                var two = i + 1 < text.Length ? text.Substring(i, 2) : string.Empty;
                if (two is "==" or "!=" or "<=" or ">=" or "&&" or "||")
                {
                    tokens.Add(new Token(TokenKind.Operator, two, start));
                    i += 2;
                }
                else if (c is '<' or '>')
                {
                    tokens.Add(new Token(TokenKind.Operator, c.ToString(), start));
                    i++;
                }
                else
                {
                    throw new InvalidOperationException($"Unsupported operator at position {start}. Use '==' for equality and '&&' or '||' for logic.");
                }
            }
            else if (c == '(')
            {
                tokens.Add(new Token(TokenKind.OpenParen, "(", start));
                i++;
            }
            else if (c == ')')
            {
                tokens.Add(new Token(TokenKind.CloseParen, ")", start));
                i++;
            }
            else if (c == '.')
            {
                tokens.Add(new Token(TokenKind.Dot, ".", start));
                i++;
            }
            else
            {
                throw new InvalidOperationException($"Unexpected character at position {start}.");
            }
        }

        tokens.Add(new Token(TokenKind.End, string.Empty, text.Length));
        return tokens;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int ScanWhile(string text, int index, Func<char, bool> predicate)
    {
        while (index < text.Length && predicate(text[index])) index++;
        return index;
    }

    /// <summary>
    /// Reads a single-quoted literal starting at <paramref name="index"/>. A doubled quote ('') stands for one quote character.
    /// </summary>
    private static string ReadStringLiteral(string text, ref int index)
    {
        var start = index;
        var builder = new System.Text.StringBuilder();
        index++;
        while (true)
        {
            if (index >= text.Length)
                throw new InvalidOperationException($"Unterminated string literal starting at position {start}.");

            if (text[index] == '\'')
            {
                if (index + 1 < text.Length && text[index + 1] == '\'')
                {
                    builder.Append('\'');
                    index += 2;
                    continue;
                }
                index++;
                return builder.ToString();
            }

            builder.Append(text[index]);
            index++;
        }
    }

    private abstract record Operand;

    private sealed record PropertyOperand(IProperty Property, MemberExpression Member) : Operand;

    private sealed record ValueOperand(object? Value, string Source) : Operand;

    private sealed class Parser(List<Token> tokens, IReadOnlyDictionary<string, object> parameters, IEntityType entityType)
    {
        private readonly ParameterExpression _root = Expression.Parameter(entityType.ClrType, "e");
        private int _position;
        private int _depth;

        private Token Current => tokens[_position];

        private Token Peek(int offset) => tokens[Math.Min(_position + offset, tokens.Count - 1)];

        public LambdaExpression ParseFilter()
        {
            var body = ParseOr();
            if (Current.Kind != TokenKind.End)
                throw Unexpected(Current);
            return Expression.Lambda(body, _root);
        }

        private Expression ParseOr()
        {
            var left = ParseAnd();
            while (IsLogical("||", "or"))
            {
                _position++;
                left = Expression.OrElse(left, ParseAnd());
            }
            return left;
        }

        private Expression ParseAnd()
        {
            var left = ParsePrimary();
            while (IsLogical("&&", "and"))
            {
                _position++;
                left = Expression.AndAlso(left, ParsePrimary());
            }
            return left;
        }

        private Expression ParsePrimary()
        {
            if (Current.Kind == TokenKind.OpenParen)
            {
                if (++_depth > MaxNestingDepth)
                    throw new InvalidOperationException($"Filter nesting exceeds {MaxNestingDepth} levels.");

                _position++;
                var inner = ParseOr();
                Expect(TokenKind.CloseParen);
                _depth--;
                return inner;
            }

            if (Current.Kind == TokenKind.Identifier && Peek(1).Kind == TokenKind.Dot)
                return ParseMethodCall();

            var left = ParseOperand();
            if (Current.Kind != TokenKind.Operator || !ComparisonOperators.Contains(Current.Text))
                throw Unexpected(Current);

            var op = Current.Text;
            _position++;
            return BuildComparison(left, op, ParseOperand());
        }

        private bool IsLogical(string symbol, string keyword) =>
            (Current.Kind == TokenKind.Operator && Current.Text == symbol) ||
            (Current.Kind == TokenKind.Identifier && string.Equals(Current.Text, keyword, StringComparison.OrdinalIgnoreCase));

        private Operand ParseOperand()
        {
            var token = Current;
            switch (token.Kind)
            {
                case TokenKind.Parameter:
                    _position++;
                    return new ValueOperand(LookupParameter(token.Text), "@" + token.Text);

                case TokenKind.String:
                    _position++;
                    return new ValueOperand(token.Text, "string literal");

                case TokenKind.Number:
                    _position++;
                    return new ValueOperand(ParseNumber(token.Text), "number literal");

                case TokenKind.Identifier when IsKeyword(token.Text, "true"):
                    _position++;
                    return new ValueOperand(true, "boolean literal");

                case TokenKind.Identifier when IsKeyword(token.Text, "false"):
                    _position++;
                    return new ValueOperand(false, "boolean literal");

                case TokenKind.Identifier when IsKeyword(token.Text, "null"):
                    _position++;
                    return new ValueOperand(null, "null literal");

                case TokenKind.Identifier when IsKeyword(token.Text, "and") || IsKeyword(token.Text, "or"):
                    throw new InvalidOperationException($"Unexpected keyword '{token.Text}' at position {token.Position}.");

                case TokenKind.Identifier when Peek(1).Kind == TokenKind.Dot:
                    throw new InvalidOperationException(
                        $"Nested member access is not supported at position {token.Position}. Filter only on scalar properties of '{entityType.ClrType.Name}'.");

                case TokenKind.Identifier:
                    _position++;
                    return CreatePropertyOperand(FindProperty(token.Text));

                default:
                    throw Unexpected(token);
            }
        }

        private Expression ParseMethodCall()
        {
            var propertyToken = Current;
            _position++;
            Expect(TokenKind.Dot);

            var methodToken = Current;
            if (methodToken.Kind != TokenKind.Identifier)
                throw Unexpected(methodToken);
            _position++;

            var property = FindProperty(propertyToken.Text);
            if (property.ClrType != typeof(string))
                throw new InvalidOperationException(
                    $"Method '{methodToken.Text}' requires a string property, but '{property.Name}' is not a string.");

            var methodName = StringMethods.FirstOrDefault(m => string.Equals(m, methodToken.Text, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"Unsupported method '{methodToken.Text}' at position {methodToken.Position}. Allowed methods: {string.Join(", ", StringMethods)}.");

            Expect(TokenKind.OpenParen);
            if (ParseOperand() is not ValueOperand argument)
                throw new InvalidOperationException($"Argument of '{methodName}' must be a parameter or string literal.");
            Expect(TokenKind.CloseParen);

            var value = ConvertValue(argument.Value, typeof(string), argument.Source, "string");
            if (value is null)
                throw new InvalidOperationException($"Argument of '{methodName}' cannot be null.");

            var method = typeof(string).GetMethod(methodName, [typeof(string)])!;
            return Expression.Call(CreateMember(property), method, Expression.Constant(value, typeof(string)));
        }

        private static readonly string[] StringMethods = ["Contains", "StartsWith", "EndsWith"];

        private Expression BuildComparison(Operand left, string op, Operand right)
        {
            if (left is PropertyOperand && right is PropertyOperand)
                throw new InvalidOperationException("Comparing two properties is not supported. Compare a property with a parameter or literal.");
            if (left is ValueOperand && right is ValueOperand)
                throw new InvalidOperationException("Each comparison must reference one entity property.");

            var (property, value, effectiveOp) = left is PropertyOperand p
                ? (p, (ValueOperand)right, op)
                : (((PropertyOperand)right), (ValueOperand)left, Flip(op));

            var propertyType = property.Property.ClrType;
            var underlying = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
            var isOrdering = effectiveOp is "<" or "<=" or ">" or ">=";
            if (isOrdering && !IsOrderable(underlying))
                throw new InvalidOperationException(
                    $"Operator '{effectiveOp}' is not supported for property '{property.Property.Name}' of type {underlying.Name}.");

            var converted = ConvertValue(value.Value, propertyType, value.Source, property.Property.Name);
            if (isOrdering && converted is null)
                throw new InvalidOperationException($"Operator '{effectiveOp}' cannot be used with a null value.");

            var member = property.Member;
            var constant = Expression.Constant(converted, propertyType);

            if (isOrdering && underlying == typeof(string))
            {
                // string has no comparison operators in expression trees; EF translates string.Compare.
                var compare = Expression.Call(typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!, member, constant);
                return CompareWithZero(effectiveOp, compare);
            }

            return effectiveOp switch
            {
                "==" => Expression.Equal(member, constant),
                "!=" => Expression.NotEqual(member, constant),
                "<" => Expression.LessThan(member, constant),
                "<=" => Expression.LessThanOrEqual(member, constant),
                ">" => Expression.GreaterThan(member, constant),
                ">=" => Expression.GreaterThanOrEqual(member, constant),
                _ => throw new InvalidOperationException($"Unsupported operator '{effectiveOp}'.")
            };
        }

        private static Expression CompareWithZero(string op, Expression compare)
        {
            var zero = Expression.Constant(0);
            return op switch
            {
                "<" => Expression.LessThan(compare, zero),
                "<=" => Expression.LessThanOrEqual(compare, zero),
                ">" => Expression.GreaterThan(compare, zero),
                _ => Expression.GreaterThanOrEqual(compare, zero)
            };
        }

        private static string Flip(string op) => op switch
        {
            "<" => ">",
            "<=" => ">=",
            ">" => "<",
            ">=" => "<=",
            _ => op
        };

        private static bool IsOrderable(Type underlying) =>
            NumericTypes.Contains(underlying) ||
            underlying == typeof(string) ||
            underlying == typeof(DateTime) ||
            underlying == typeof(DateTimeOffset);

        private PropertyOperand CreatePropertyOperand(IProperty property) =>
            new(property, CreateMember(property));

        private MemberExpression CreateMember(IProperty property)
        {
            MemberInfo member = (MemberInfo?)property.PropertyInfo ?? property.FieldInfo
                ?? throw new InvalidOperationException($"Property '{property.Name}' has no CLR member to read.");
            return Expression.MakeMemberAccess(_root, member);
        }

        private IProperty FindProperty(string name)
        {
            var candidates = entityType.GetProperties().Where(p => !p.IsShadowProperty()).ToList();
            var property = candidates.FirstOrDefault(p => p.Name == name)
                ?? candidates.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

            if (property is null)
            {
                var available = string.Join(", ", candidates.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
                throw new InvalidOperationException(
                    $"Property '{name}' not found on entity '{entityType.ClrType.Name}'. Available properties: {available}.");
            }

            if (!IsSupportedType(Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType))
                throw new InvalidOperationException(
                    $"Property '{property.Name}' of type {property.ClrType.Name} cannot be used in a filter.");

            return property;
        }

        private object? LookupParameter(string name)
        {
            if (parameters.TryGetValue(name, out var value))
                return value;

            throw new InvalidOperationException(
                $"Filter references undefined parameter '@{name}'. " +
                $"Defined parameters: {string.Join(", ", parameters.Keys.OrderBy(k => k, StringComparer.Ordinal))}.");
        }

        private void Expect(TokenKind kind)
        {
            if (Current.Kind != kind)
                throw Unexpected(Current);
            _position++;
        }

        private static InvalidOperationException Unexpected(Token token) =>
            token.Kind == TokenKind.End
                ? new InvalidOperationException("Filter ended unexpectedly.")
                : new InvalidOperationException($"Unexpected {token.Kind} at position {token.Position}.");

        private static bool IsKeyword(string text, string keyword) =>
            string.Equals(text, keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSupportedType(Type underlying) =>
        underlying.IsEnum ||
        NumericTypes.Contains(underlying) ||
        underlying == typeof(string) ||
        underlying == typeof(bool) ||
        underlying == typeof(Guid) ||
        underlying == typeof(DateTime) ||
        underlying == typeof(DateTimeOffset);

    private static object ParseNumber(string text)
    {
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
            return whole;
        if (decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fraction))
            return fraction;
        throw new InvalidOperationException("Number literal is out of range.");
    }

    /// <summary>
    /// Converts a filter value (string, number, boolean, null or a JsonElement from MCP) to the CLR type of the target property.
    /// Returns null only when the target type is nullable.
    /// </summary>
    private static object? ConvertValue(object? raw, Type targetType, string source, string targetName)
    {
        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
        var value = raw is JsonElement json ? FromJson(json, source) : raw;

        if (value is null)
        {
            if (targetType.IsValueType && underlying == targetType)
                throw new InvalidOperationException($"{source} is null, but '{targetName}' is not nullable.");
            return null;
        }

        try
        {
            if (underlying == typeof(string))
                return value as string ?? throw Mismatch(source, targetName, underlying);

            if (underlying == typeof(bool))
                return value is bool b ? b : throw Mismatch(source, targetName, underlying);

            if (underlying.IsEnum)
            {
                if (value is string name && Enum.TryParse(underlying, name, ignoreCase: true, out var parsed) && Enum.IsDefined(underlying, parsed))
                    return parsed;
                throw Mismatch(source, targetName, underlying);
            }

            if (underlying == typeof(Guid))
                return value is string g && Guid.TryParse(g, out var guid) ? guid : throw Mismatch(source, targetName, underlying);

            if (underlying == typeof(DateTime))
                return value is string d && DateTime.TryParse(d, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? dt
                    : throw Mismatch(source, targetName, underlying);

            if (underlying == typeof(DateTimeOffset))
                return value is string o && DateTimeOffset.TryParse(o, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
                    ? dto
                    : throw Mismatch(source, targetName, underlying);

            if (NumericTypes.Contains(underlying))
                return ConvertNumber(value, underlying, source, targetName);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            throw Mismatch(source, targetName, underlying);
        }

        throw Mismatch(source, targetName, underlying);
    }

    private static object ConvertNumber(object value, Type underlying, string source, string targetName)
    {
        if (value is bool or string || !NumericTypes.Contains(value.GetType()))
            throw Mismatch(source, targetName, underlying);

        if (underlying == typeof(float) || underlying == typeof(double))
            return Convert.ChangeType(value, underlying, CultureInfo.InvariantCulture)!;

        var whole = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        if (underlying != typeof(decimal) && decimal.Truncate(whole) != whole)
            throw new InvalidOperationException($"{source} is not a whole number, but '{targetName}' is {underlying.Name}.");

        return Convert.ChangeType(whole, underlying, CultureInfo.InvariantCulture)!;
    }

    private static object? FromJson(JsonElement json, string source) => json.ValueKind switch
    {
        JsonValueKind.String => json.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number when json.TryGetInt64(out var whole) => whole,
        JsonValueKind.Number when json.TryGetDecimal(out var fraction) => fraction,
        JsonValueKind.Number => json.GetDouble(),
        _ => throw new InvalidOperationException($"{source} must be a scalar value (string, number, boolean or null).")
    };

    private static InvalidOperationException Mismatch(string source, string targetName, Type underlying) =>
        new($"{source} cannot be converted to {underlying.Name} for '{targetName}'.");
}
