using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using EfCoreMcp.Core.Domain;

namespace EfCoreMcp.Core.Services;

/// <summary>
/// Removes the secret values of a connection string from arbitrary text, such as provider exception messages.
/// </summary>
/// <remarks>
/// Secrets are the values of Password, Pwd, Account Key, Access Key, Token and, when present, the user identifier keys.
/// Each value is matched case-insensitively at any position, including inside larger words, and replaced with <c>[REDACTED]</c>.
/// Values shorter than four characters are ignored to avoid mangling unrelated text.
/// If the connection string cannot be parsed, the whole raw string is treated as a secret.
/// </remarks>
public sealed class ConnectionSecretRedactor
{
    /// <summary>Replacement text written in place of each secret value.</summary>
    public const string Placeholder = "[REDACTED]";

    private const int MinSecretLength = 4;

    private static readonly string[] SecretKeys =
    [
        "Password", "Pwd", "Account Key", "AccountKey", "Access Key", "AccessKey", "Token",
        "User ID", "UserID", "User Id", "Uid", "Username", "User"
    ];

    private readonly Regex? _pattern;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionSecretRedactor"/> class from the connection options.
    /// </summary>
    /// <param name="options">The connection options whose connection string supplies the secret values.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="options"/> is null.</exception>
    public ConnectionSecretRedactor(ContextConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var secrets = ExtractSecrets(options.ConnectionString);
        if (secrets.Count > 0)
        {
            // Longest first so that a secret which contains another one is matched as a whole.
            var alternation = string.Join("|", secrets.OrderByDescending(s => s.Length).Select(Regex.Escape));
            _pattern = new Regex(alternation, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }

    /// <summary>
    /// Replaces every secret value found in <paramref name="text"/> with <see cref="Placeholder"/>.
    /// </summary>
    /// <param name="text">The text to scan, typically an exception message.</param>
    /// <returns>The text with secrets redacted, or the input unchanged when no secret occurs.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="text"/> is null.</exception>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _pattern is null ? text : _pattern.Replace(text, Placeholder);
    }

    private static List<string> ExtractSecrets(string? connectionString)
    {
        var secrets = new List<string>();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return secrets;
        }

        DbConnectionStringBuilder builder;
        try
        {
            builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            // Unparseable input: fail closed by treating the whole raw string as a secret.
            AddIfLongEnough(secrets, connectionString);
            return secrets;
        }

        foreach (var key in SecretKeys)
        {
            if (builder.TryGetValue(key, out var value))
            {
                AddIfLongEnough(secrets, Convert.ToString(value, CultureInfo.InvariantCulture));
            }
        }

        return secrets;
    }

    private static void AddIfLongEnough(List<string> secrets, string? value)
    {
        if (value is { Length: >= MinSecretLength } && !secrets.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            secrets.Add(value);
        }
    }
}
