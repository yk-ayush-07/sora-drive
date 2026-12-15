namespace SoraDrive.Core.Models;

/// <summary>
/// Thrown when a server-side generation precondition fails (HTTP 412 Precondition Failed),
/// e.g. a GCS <c>ifGenerationMatch</c> update whose expected generation no longer matches
/// the current object generation. Callers (such as the write-back cache) must surface this
/// as a conflict and must never silently overwrite the remote object.
/// This deliberately does <b>not</b> derive from <see cref="InvalidOperationException"/> or
/// <see cref="System.Net.Http.HttpRequestException"/> so generic transient retry loops do
/// not retry a precondition failure.
/// </summary>
public sealed class CloudPreconditionFailedException : Exception
{
    /// <summary>Object/file identifier whose precondition failed, when known.</summary>
    public string? FileId { get; }

    /// <summary>Generation the caller expected to still be current, when known.</summary>
    public string? ExpectedGeneration { get; }

    public CloudPreconditionFailedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    public CloudPreconditionFailedException(
        string? fileId,
        string? expectedGeneration,
        string? message = null,
        Exception? innerException = null)
        : base(message ?? $"Precondition failed for '{fileId}': expected generation '{expectedGeneration}' is no longer current.", innerException)
    {
        FileId = fileId;
        ExpectedGeneration = expectedGeneration;
    }
}
