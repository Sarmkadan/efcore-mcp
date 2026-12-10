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
