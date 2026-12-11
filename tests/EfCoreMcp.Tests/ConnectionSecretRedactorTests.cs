using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Verifies that connection secrets are removed from arbitrary text regardless of casing, position or surrounding words.
/// </summary>
public sealed class ConnectionSecretRedactorTests
{
    private const string Password = "Sup3r-S3cret!";

    private static ConnectionSecretRedactor Redactor(string? connectionString) =>
        new(new ContextConnectionOptions { AssemblyPath = "x.dll", ConnectionString = connectionString });

    private static ConnectionSecretRedactor PasswordRedactor() =>
        Redactor($"Host=localhost;Database=app;Username=svc;Password={Password}");

    [Theory]
    [InlineData("password authentication failed for user svc: Sup3r-S3cret!", "password authentication failed for user svc: [REDACTED]")]
    [InlineData("SUP3R-S3CRET! rejected", "[REDACTED] rejected")]
    [InlineData("login sup3r-s3cret! denied", "login [REDACTED] denied")]
    [InlineData("Password=Sup3r-S3cret!;Host=localhost", "Password=[REDACTED];Host=localhost")]
    [InlineData("PASSWORD=SUP3R-S3CRET!", "PASSWORD=[REDACTED]")]
    [InlineData("[Sup3r-S3cret!]", "[[REDACTED]]")]
    public void Redact_PasswordInAnyCasingOrPosition_IsReplaced(string message, string expected)
    {
        Assert.Equal(expected, PasswordRedactor().Redact(message));
    }

    [Fact]
    public void Redact_RepeatedPassword_ReplacesEveryOccurrence()
    {
        var result = PasswordRedactor().Redact($"{Password} then {Password.ToLowerInvariant()} and {Password}");

        Assert.Equal("[REDACTED] then [REDACTED] and [REDACTED]", result);
    }

    [Theory]
    [InlineData("xhunter22y", "x[REDACTED]y")]
    [InlineData("HUNTER22suffix", "[REDACTED]suffix")]
    [InlineData("prefixHunter22", "prefix[REDACTED]")]
    public void Redact_PasswordInsideOtherWords_IsStillReplaced(string message, string expected)
    {
        var redactor = Redactor("Server=db;Password=hunter22");

        Assert.Equal(expected, redactor.Redact(message));
    }

    [Fact]
    public void Redact_PasswordOfMinimumLength_IsReplaced()
    {
        var redactor = Redactor("Server=db;Pwd=abcd");

        Assert.Equal("[REDACTED] failed", redactor.Redact("abcd failed"));
    }

    [Fact]
    public void Redact_PasswordShorterThanFourCharacters_IsNotReplaced()
    {
        var redactor = Redactor("Server=db;Password=abc");

        Assert.Equal("abc is not a secret", redactor.Redact("abc is not a secret"));
    }

    [Fact]
    public void Redact_ShortPasswordInsideLongerWord_IsNotReplaced()
    {
        var redactor = Redactor("Server=db;Password=abc");

        Assert.Equal("abcdef", redactor.Redact("abcdef"));
    }

    [Theory]
    [InlineData("Server=db;Pwd=PwdSecret1", "login PwdSecret1 failed", "login [REDACTED] failed")]
    [InlineData("Server=db;Access Key=AccessKeyValue", "key AccessKeyValue", "key [REDACTED]")]
    [InlineData("Server=db;AccessKey=AccessKeyValue", "key AccessKeyValue", "key [REDACTED]")]
    [InlineData("Server=db;Account Key=AccountKeyVal", "key AccountKeyVal", "key [REDACTED]")]
    [InlineData("Server=db;Token=TokenValue123", "token TokenValue123", "token [REDACTED]")]
    [InlineData("Server=db;User ID=svc_account", "user svc_account", "user [REDACTED]")]
    public void Redact_SecretKeyVariants_AreReplaced(string connectionString, string message, string expected)
    {
        Assert.Equal(expected, Redactor(connectionString).Redact(message));
    }

    [Fact]
    public void Redact_QuotedPasswordWithSeparator_ReplacesParsedValue()
    {
        var redactor = Redactor("Server=db;Password=\"p@ss;word\"");

        Assert.Equal("auth [REDACTED] failed", redactor.Redact("auth p@ss;word failed"));
    }

    [Fact]
    public void Redact_OverlappingSecrets_RemovesLongerOneWhole()
    {
        var redactor = Redactor("Server=db;Password=Sup3r-S3cret;Token=Sup3r");

        Assert.Equal("[REDACTED] and [REDACTED]", redactor.Redact("Sup3r-S3cret and Sup3r"));
    }

    [Fact]
    public void Redact_NonSecretValues_AreLeftUntouched()
    {
        var redactor = PasswordRedactor();

        Assert.Equal("Database app on localhost", redactor.Redact("Database app on localhost"));
    }

    [Fact]
    public void Redact_ReplacementText_IsNotRedactedAgain()
    {
        var redactor = Redactor("Server=db;Password=REDACT");

        Assert.Equal("[REDACTED]", redactor.Redact("REDACT"));
    }

    [Fact]
    public void Redact_NoConnectionString_ReturnsMessageUnchanged()
    {
        Assert.Equal("anything Sup3r-S3cret!", Redactor(null).Redact("anything Sup3r-S3cret!"));
    }

    [Fact]
    public void Redact_UnparseableConnectionString_TreatsWholeStringAsSecret()
    {
        var raw = "Server=db;Password='unterminated;Pwd=\"x";
        var redactor = Redactor(raw);

        Assert.Equal("error near [REDACTED]", redactor.Redact($"error near {raw}"));
    }

    [Fact]
    public void Redact_NullText_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => PasswordRedactor().Redact(null!));
    }

    [Fact]
    public void Constructor_NullOptions_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ConnectionSecretRedactor(null!));
    }
}
