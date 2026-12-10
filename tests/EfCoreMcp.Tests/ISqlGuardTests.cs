using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Regression tests for how <see cref="SqlGuard"/> strips comments and string literals before validation,
/// ensuring that a comment can never hide a statement that the database would execute.
/// </summary>
public class SqlGuardCommentTests
{
    [Fact]
    /// <summary>
    /// Verifies that a line comment ends at the newline, so a second statement after it is still seen and rejected.
    /// </summary>
    public void Validate_LineCommentEndingAtNewline_DoesNotHideSecondStatement()
    {
        var rejection = SqlGuard.Validate("SELECT 1 -- x\n; DROP TABLE Blogs");
        Assert.NotNull(rejection);
        Assert.Equal(QueryRejectionCode.MultipleStatements, rejection.Code);
    }

    [Fact]
    /// <summary>
    /// Verifies that a write keyword on the line after a line comment is still detected.
    /// </summary>
    public void Validate_LineCommentEndingAtNewline_DoesNotHideWriteKeyword()
    {
        var rejection = SqlGuard.Validate("SELECT 1 -- x\nDROP TABLE Blogs");
        Assert.NotNull(rejection);
        Assert.Equal(QueryRejectionCode.ForbiddenKeyword, rejection.Code);
    }

    [Fact]
    /// <summary>
    /// Verifies that a "--" inside a string literal is not treated as a comment, so a plain read-only query stays allowed.
    /// </summary>
    public void Validate_DoubleDashInsideStringLiteral_IsAllowed()
    {
        Assert.Null(SqlGuard.Validate("SELECT '--' AS marker FROM Blogs"));
    }

    [Fact]
    /// <summary>
    /// Verifies that an unterminated block comment runs to the end of input, so the text after its opening marker is not validated as SQL.
    /// </summary>
    public void Validate_UnterminatedBlockComment_IsTreatedAsRunningToEndOfInput()
    {
        Assert.Null(SqlGuard.Validate("SELECT 1 /* unfinished"));
    }
}

/// <summary>
/// Verifies that <see cref="SqlGuard"/> rejects whole-word forbidden keywords in otherwise SELECT-led queries,
/// while leaving identifiers that merely contain a keyword untouched.
/// </summary>
public class SqlGuardForbiddenKeywordTests
{
    [Theory]
    [InlineData("SELECT * FROM t WHERE x = 1 EXEC sp")]
    [InlineData("SELECT * FROM t WHERE x = 1 EXECUTE sp")]
    [InlineData("SELECT * FROM t WHERE x = 1 ATTACH foo")]
    [InlineData("SELECT * FROM t WHERE x = 1 DETACH foo")]
    [InlineData("SELECT * FROM t WHERE x = 1 PRAGMA foo")]
    [InlineData("SELECT * FROM t WHERE x = 1 VACUUM")]
    [InlineData("SELECT * FROM t WHERE x = 1 SET x = 2")]
    [InlineData("SELECT * FROM t WHERE x = 1 GRANT SELECT")]
    [InlineData("SELECT * FROM t WHERE x = 1 REVOKE SELECT")]
    [InlineData("SELECT * FROM t WHERE x = 1 COMMIT")]
    [InlineData("SELECT * FROM t WHERE x = 1 ROLLBACK")]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x WHERE 1 = 1 EXEC sp")]
    [InlineData("select * from t where x = 1 exec sp")]
    public void Validate_ForbiddenKeywordAsWholeWord_ReturnsForbiddenKeyword(string sql)
    {
        var rejection = SqlGuard.Validate(sql);
        Assert.NotNull(rejection);
        Assert.Equal(QueryRejectionCode.ForbiddenKeyword, rejection.Code);
    }

    [Fact]
    /// <summary>
    /// Verifies that the rejection message names the matched keyword in lower case.
    /// </summary>
    public void Validate_ForbiddenKeyword_MessageNamesKeyword()
    {
        var rejection = SqlGuard.Validate("SELECT * FROM t WHERE x = 1 EXEC sp");
        Assert.NotNull(rejection);
        Assert.Equal("Keyword 'exec' is not allowed in read-only mode.", rejection.Reason);
    }

    [Theory]
    [InlineData("SELECT updated_at, settings FROM t")]
    [InlineData("SELECT created_at, deleted_flag, reset_count FROM t")]
    [InlineData("SELECT settings.value FROM t")]
    [InlineData("SELECT * FROM t WHERE name = 'exec'")]
    [InlineData("SELECT * FROM t -- set x\nWHERE a = 1")]
    public void Validate_KeywordInsideIdentifierOrLiteral_IsAllowed(string sql)
    {
        Assert.Null(SqlGuard.Validate(sql));
    }
}
