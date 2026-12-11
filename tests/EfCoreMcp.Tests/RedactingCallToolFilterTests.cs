using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using EfCoreMcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace EfCoreMcp.Tests;

/// <summary>
/// Verifies that tool-call failures are redacted before they leave the server, keeping query rejection codes.
/// </summary>
public sealed class RedactingCallToolFilterTests
{
    private const string Password = "Sup3r-S3cret!";

    private static readonly ConnectionSecretRedactor Redactor = new(new ContextConnectionOptions
    {
        AssemblyPath = "x.dll",
        ConnectionString = $"Host=localhost;Username=svc;Password={Password}"
    });

    [Fact]
    public async Task InvokeAsync_ExceptionMessageWithPassword_ThrowsMcpExceptionWithoutSecret()
    {
        var ex = await Assert.ThrowsAsync<McpException>(() => RedactingCallToolFilter.InvokeAsync(
            _ => ValueTask.FromException<CallToolResult>(
                new InvalidOperationException($"password authentication failed: {Password.ToUpperInvariant()}")),
            Redactor,
            CancellationToken.None).AsTask());

        Assert.Equal("password authentication failed: [REDACTED]", ex.Message);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task InvokeAsync_PasswordEchoedInPosition_IsRedacted()
    {
        var ex = await Assert.ThrowsAsync<McpException>(() => RedactingCallToolFilter.InvokeAsync(
            _ => ValueTask.FromException<CallToolResult>(
                new InvalidOperationException($"connection failed for Password={Password};Host=localhost")),
            Redactor,
            CancellationToken.None).AsTask());

        Assert.DoesNotContain(Password, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("connection failed for Password=[REDACTED];Host=localhost", ex.Message);
    }

    [Fact]
    public async Task InvokeAsync_QueryRejectionWithSecret_KeepsCodeAndRedactsReason()
    {
        var rejection = new QueryRejection(QueryRejectionCode.LimitExceeded, $"bad value {Password}");

        var ex = await Assert.ThrowsAsync<QueryRejectedException>(() => RedactingCallToolFilter.InvokeAsync(
            _ => ValueTask.FromException<CallToolResult>(new QueryRejectedException(rejection)),
            Redactor,
            CancellationToken.None).AsTask());

        Assert.Equal(QueryRejectionCode.LimitExceeded, ex.Code);
        Assert.Equal("bad value [REDACTED]", ex.Rejection.Reason);
        Assert.DoesNotContain(Password, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeAsync_ExceptionWithoutSecret_RethrowsSameInstance()
    {
        var original = new InvalidOperationException("table not found");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => RedactingCallToolFilter.InvokeAsync(
            _ => ValueTask.FromException<CallToolResult>(original),
            Redactor,
            CancellationToken.None).AsTask());

        Assert.Same(original, thrown);
    }

    [Fact]
    public async Task InvokeAsync_Cancellation_IsNotRewrapped()
    {
        var original = new OperationCanceledException($"cancelled near {Password}");

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() => RedactingCallToolFilter.InvokeAsync(
            _ => ValueTask.FromException<CallToolResult>(original),
            Redactor,
            CancellationToken.None).AsTask());

        Assert.Same(original, thrown);
    }

    [Fact]
    public async Task InvokeAsync_ErrorResultTextWithPassword_IsRedacted()
    {
        var result = await RedactingCallToolFilter.InvokeAsync(
            _ => ValueTask.FromResult(new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = $"login with {Password.ToLowerInvariant()} failed" }]
            }),
            Redactor,
            CancellationToken.None);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("login with [REDACTED] failed", text.Text);
    }

    [Fact]
    public async Task InvokeAsync_SuccessResult_IsReturnedUnchanged()
    {
        var success = new CallToolResult
        {
            IsError = false,
            Content = [new TextContentBlock { Text = Password }]
        };

        var result = await RedactingCallToolFilter.InvokeAsync(
            _ => ValueTask.FromResult(success),
            Redactor,
            CancellationToken.None);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal(Password, text.Text);
    }
}
