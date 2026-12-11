using EfCoreMcp.Core.Domain;
using EfCoreMcp.Core.Services;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EfCoreMcp.Tools;

/// <summary>
/// Call-tool filter that removes connection secrets from tool failures before they reach the MCP client.
/// </summary>
public static class RedactingCallToolFilter
{
    /// <summary>
    /// Creates a call-tool filter that applies <paramref name="redactor"/> to every tool call.
    /// </summary>
    /// <param name="redactor">The redactor holding the secret values to remove.</param>
    /// <returns>A filter to register with the MCP request filter pipeline.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="redactor"/> is null.</exception>
    public static McpRequestFilter<CallToolRequestParams, CallToolResult> Create(ConnectionSecretRedactor redactor)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        return next => (context, cancellationToken) =>
            InvokeAsync(ct => next(context, ct), redactor, cancellationToken);
    }

    /// <summary>
    /// Runs a tool call and redacts its failure, rethrowing exceptions whose messages contain a secret.
    /// </summary>
    /// <param name="next">The tool call to run.</param>
    /// <param name="redactor">The redactor holding the secret values to remove.</param>
    /// <param name="cancellationToken">Cancellation token passed to <paramref name="next"/>.</param>
    /// <returns>The tool result; error results have their text content redacted.</returns>
    /// <remarks>
    /// Exceptions whose message contains no secret are rethrown unchanged. Cancellation is never rewrapped.
    /// <see cref="QueryRejectedException"/> keeps its <see cref="QueryRejectionCode"/>; its reason is redacted.
    /// Other exceptions become <see cref="McpException"/> with the redacted message and no inner exception,
    /// so the original text is not left reachable from logs.
    /// </remarks>
    /// <exception cref="QueryRejectedException">Rethrown with a redacted reason when a rejection message contains a secret.</exception>
    /// <exception cref="McpException">Thrown in place of any other exception whose message contains a secret.</exception>
    public static async ValueTask<CallToolResult> InvokeAsync(
        Func<CancellationToken, ValueTask<CallToolResult>> next,
        ConnectionSecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(redactor);

        CallToolResult result;
        try
        {
            result = await next(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && redactor.Redact(ex.Message) != ex.Message)
        {
            throw Redacted(ex, redactor);
        }

        return RedactErrorResult(result, redactor);
    }

    private static Exception Redacted(Exception ex, ConnectionSecretRedactor redactor)
    {
        if (ex is QueryRejectedException rejected)
        {
            return new QueryRejectedException(
                new QueryRejection(rejected.Code, redactor.Redact(rejected.Rejection.Reason)));
        }

        return new McpException(redactor.Redact(ex.Message));
    }

    private static CallToolResult RedactErrorResult(CallToolResult result, ConnectionSecretRedactor redactor)
    {
        if (result.IsError != true || result.Content is null)
        {
            return result;
        }

        result.Content = result.Content
            .Select(block => block is TextContentBlock text
                ? new TextContentBlock { Text = redactor.Redact(text.Text) }
                : block)
            .ToList();
        return result;
    }
}
