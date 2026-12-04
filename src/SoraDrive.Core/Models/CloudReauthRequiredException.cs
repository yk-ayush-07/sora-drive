namespace SoraDrive.Core.Models;

/// <summary>
/// Thrown when an account's stored refresh/access credentials have expired or been revoked
/// and user interaction is required to re-authenticate.
/// </summary>
public sealed class CloudReauthRequiredException : InvalidOperationException
{
    public string AccountId { get; }

    public CloudReauthRequiredException(string accountId, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        AccountId = accountId;
    }
}
