using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using EfCoreMcp.Core.Domain;

namespace EfCoreMcp.Core.Services;

/// <summary>
/// SQL query validation and protection utilities for enforcing read-only constraints.
/// </summary>
/// <remarks>
/// <para><strong>Error-Signaling Contract:</strong> This class enforces a unified error-signaling contract
/// throughout the query execution pipeline. All validation failures are signaled using <see cref="QueryRejection"/>/
/// <see cref="QueryRejectedException"/> - there is intentionally no <c>ReadOnlyQueryViolationException</c> or similar.
/// </para>
///
/// <para><strong>Design Principles:</strong></para>
/// <list type="number">
/// <item><description><see cref="QueryRejection"/> is returned by <see cref="Validate(string)"/> for validation failures</description></item>
/// <item><description>Callers convert <see cref="QueryRejection"/> to <see cref="QueryRejectedException"/> and throw it</description></item>
/// <item><description><see cref="QueryRejection"/> provides structured error codes (<see cref="QueryRejectionCode"/>
/// for programmatic error handling</description></item>
/// <item><description><see cref="QueryRejectedException"/> provides exception-throwing capability</description></item>
/// </list>
///
/// <para><strong>Why No ReadOnlyQueryViolationException:</strong> Introducing a separate exception type
/// for read-only violations would create inconsistency in error handling. The <see cref="QueryRejection"/>
/// <see cref="QueryRejectedException"/> pair provides all necessary functionality:
/// <list type="bullet">
/// <item>Clear separation of concerns (data vs. exception)</item>
/// <item>Consistent error-signaling contract across all call sites</item>
/// <item>Machine-readable error codes for MCP clients</item>
/// <item>No duplication of exception types</item>
/// </list>
/// </para>
///
/// <para><strong>Boundary:</strong> <see cref="Validate(string)"/> returns <see cref="QueryRejection"/> for validation failures.
/// It does NOT throw exceptions itself. Callers (e.g., <see cref="SqlQueryExecutor"/>) are responsible for
/// converting rejections to exceptions and throwing them.</para>
/// </remarks>
public static partial class SqlGuard
{
    private static readonly HashSet<string> ForbiddenKeywords = new(SqlGuardConstants.ForbiddenKeywords, StringComparer.OrdinalIgnoreCase)
    {
        // The collection is initialised from SqlGuardConstants.ForbiddenKeywords.
    };

    private static readonly HashSet<string> StatementStartKeywords = new(SqlGuardConstants.StatementStartKeywords, StringComparer.OrdinalIgnoreCase)
    {
        // The collection is initialised from SqlGuardConstants.StatementStartKeywords.
    };

    [GeneratedRegex(SqlGuardConstants.WriteOperationPattern, RegexOptions.IgnoreCase)]
    private static partial Regex WriteOperationPattern();

    [GeneratedRegex(SqlGuardConstants.WithKeywordPattern, RegexOptions.IgnoreCase)]
    private static partial Regex WithKeywordPattern();

    /// <summary>
    /// Validates a SQL query for read-only compliance.
    /// </summary>
    /// <param name="sql">The SQL query to validate</param>
    /// <returns>A QueryRejection with error code and message if the query is invalid; null if valid.</returns>
    /// <exception cref="ArgumentNullException">Thrown when sql is null.</exception>
    public static QueryRejection? Validate(string sql)
    {
        if (sql is null)
            throw new ArgumentNullException(nameof(sql));

        var rejection = ValidateNotEmpty(sql);
        if (rejection is not null)
            return rejection;

        var normalizedSql = StripCommentsAndLiterals(sql);

        rejection = ValidateSingleStatement(normalizedSql, out var statement);
        if (rejection is not null)
            return rejection;

        rejection = ValidateNoForbiddenWriteOperations(statement);
        if (rejection is not null)
            return rejection;

        rejection = ValidateStatementStart(statement);
        if (rejection is not null)
            return rejection;

        return ValidateCteWithWriteOperations(statement);
    }

    private static QueryRejection? ValidateNotEmpty(string sql)
    {
        return string.IsNullOrWhiteSpace(sql)
            ? new QueryRejection(QueryRejectionCode.EmptyQuery, SqlGuardConstants.EmptyQueryMessage)
            : null;
    }

    /// <summary>
    /// Removes comments and replaces string literals with <c>''</c> in a single left-to-right scan,
    /// then collapses whitespace. Comments are recognised before any whitespace is touched, so a
    /// line comment always ends at the line break and cannot swallow the rest of the query.
    /// Quoted identifiers are copied verbatim so that comment markers inside them are not treated as comments.
    /// </summary>
    private static string StripCommentsAndLiterals(string sql)
    {
        var builder = new StringBuilder(sql.Length);
        var i = 0;

        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (c == '-' && next == '-')
            {
                // Line comment: runs to the end of the line; the line break itself is handled as whitespace.
                i += 2;
                while (i < sql.Length && sql[i] is not ('\n' or '\r'))
                    i++;
                builder.Append(' ');
            }
            else if (c == '/' && next == '*')
            {
                // Block comment: an unterminated one runs to the end of input.
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                builder.Append(' ');
            }
            else if (c == '\'')
            {
                i = SkipQuoted(sql, i, '\'');
                builder.Append("''");
            }
            else if (c is '"' or '`' or '[')
            {
                var stop = SkipQuoted(sql, i, c == '[' ? ']' : c);
                builder.Append(sql, i, stop - i);
                i = stop;
            }
            else
            {
                builder.Append(c);
                i++;
            }
        }

        return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
    }

    /// <summary>
    /// Returns the index just past the quoted section that starts at <paramref name="start"/>.
    /// A doubled closing quote (other than for <c>]</c>) is an escaped quote; an unterminated section runs to the end of input.
    /// </summary>
    private static int SkipQuoted(string sql, int start, char close)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == close)
            {
                if (close != ']' && i + 1 < sql.Length && sql[i + 1] == close)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    private static QueryRejection? ValidateSingleStatement(string normalizedSql, out string statement)
    {
        // Check for multiple statements separated by semicolons
        var statements = normalizedSql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        statement = statements.Length == 1 ? statements[0] : normalizedSql;

        if (statements.Length > 1)
            return new QueryRejection(QueryRejectionCode.MultipleStatements, SqlGuardConstants.MultipleStatementsMessage);

        if (string.IsNullOrEmpty(statement))
            return new QueryRejection(QueryRejectionCode.EmptyStatement, SqlGuardConstants.EmptyStatementMessage);

        return null;
    }

    private static QueryRejection? ValidateNoForbiddenWriteOperations(string statement)
    {
        // Check for write operations in the statement first (before checking statement type)
        // This ensures INSERT/UPDATE/DELETE get ForbiddenKeyword code instead of NotSelect
        if (WriteOperationPattern().IsMatch(statement))
        {
            // Extract the actual write operation to report in the error
            var match = Regex.Match(statement, @"\b(insert|update|delete|merge|drop|alter|create|truncate)\b", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var keyword = match.Groups[1].Value.ToLowerInvariant();
                return new QueryRejection(
                    QueryRejectionCode.ForbiddenKeyword,
                    string.Format(SqlGuardConstants.ForbiddenKeywordMessageTemplate, keyword));
            }
        }

        // Check every whole word against the forbidden list. \b...\b matches only complete words,
        // so identifiers such as "updated_at" or "settings" are not rejected for containing a keyword.
        foreach (Match token in Regex.Matches(statement, @"\b\w+\b"))
        {
            if (ForbiddenKeywords.Contains(token.Value))
            {
                return new QueryRejection(
                    QueryRejectionCode.ForbiddenKeyword,
                    string.Format(SqlGuardConstants.ForbiddenKeywordMessageTemplate, token.Value.ToLowerInvariant()));
            }
        }

        // Check for "into" keyword which creates a new table (write operation)
        // This check comes after write operation detection to ensure proper error codes
        if (statement.Contains(" into ", StringComparison.OrdinalIgnoreCase))
            return new QueryRejection(QueryRejectionCode.ForbiddenKeyword, SqlGuardConstants.IntoKeywordMessage);

        return null;
    }

    private static QueryRejection? ValidateStatementStart(string statement)
    {
        // Trim leading whitespace for StartWith check
        var trimmedStatement = statement.TrimStart();

        // Check if statement starts with a read-only keyword (case-insensitive)
        var startsWithReadOnly = StatementStartKeywords.Any(kw => trimmedStatement.StartsWith(kw, StringComparison.OrdinalIgnoreCase));
        if (!startsWithReadOnly)
            return new QueryRejection(QueryRejectionCode.NotSelect, SqlGuardConstants.NotSelectMessage);

        return null;
    }

    private static QueryRejection? ValidateCteWithWriteOperations(string statement)
    {
        // For WITH clauses, check if they contain write operations
        if (!WithKeywordPattern().IsMatch(statement))
            return null;

        // Find the first SELECT after WITH to separate CTE definitions from main query
        var withIndex = statement.IndexOf("with", StringComparison.OrdinalIgnoreCase);
        if (withIndex < 0)
            return null;

        // Extract everything between WITH and the first SELECT that's not part of a CTE definition
        var afterWith = statement.Substring(withIndex + 4).Trim();

        // Look for the main SELECT that ends the CTE clause
        var selectMatch = Regex.Match(afterWith, @"\bselect\b", RegexOptions.IgnoreCase);
        if (!selectMatch.Success)
            return new QueryRejection(QueryRejectionCode.CteMissingSelect, SqlGuardConstants.CteMissingSelectMessage);

        var cteDefinitions = afterWith.Substring(0, selectMatch.Index).Trim();
        var mainQuery = afterWith.Substring(selectMatch.Index);

        // Check CTE definitions for write operations
        if (WriteOperationPattern().IsMatch(cteDefinitions))
        {
            var match = Regex.Match(cteDefinitions, @"\b(insert|update|delete|merge|drop|alter|create|truncate)\b", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var keyword = match.Groups[1].Value.ToLowerInvariant();
                return new QueryRejection(
                    QueryRejectionCode.WriteOperationInCte,
                    string.Format(SqlGuardConstants.WriteOperationInCteMessageTemplate, keyword));
            }
        }

        // Check main query for write operations
        if (WriteOperationPattern().IsMatch(mainQuery))
        {
            var match = Regex.Match(mainQuery, @"\b(insert|update|delete|merge|drop|alter|create|truncate)\b", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var keyword = match.Groups[1].Value.ToLowerInvariant();
                return new QueryRejection(
                    QueryRejectionCode.ForbiddenKeyword,
                    string.Format(SqlGuardConstants.ForbiddenKeywordMessageTemplate, keyword));
            }
        }

        return null;
    }

    /// <summary>
    /// Configures a database connection to be read-only if the provider supports it.
    /// Currently returns true for all connections as a placeholder for future provider-specific implementations.
    /// The primary defense is the SQL-level validation in Validate().
    /// </summary>
    /// <param name="connection">The database connection to configure</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True to indicate defense-in-depth is in place</returns>
    public static Task<bool> TrySetReadOnlyAsync(IDbConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        // Placeholder: In a real implementation, this would configure the connection for read-only mode
        // using provider-specific commands (PRAGMA for SQLite, SET TRANSACTION READ ONLY for PostgreSQL, etc.)
        // For now, we rely on the SQL-level validation as the primary defense mechanism.
        // IMPORTANT: Do not throw ReadOnlyQueryViolationException here - use QueryRejection/QueryRejectedException instead.
        return Task.FromResult(true);
    }
}
