namespace EfCoreMcp.Core.Services;

/// <summary>
/// Thrown when a database operation still fails with a transient error after every retry attempt.
/// The original provider exception is preserved as <see cref="Exception.InnerException"/>.
/// </summary>
internal sealed class TransientQueryException(string message, Exception innerException) : Exception(message, innerException);
