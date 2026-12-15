using System.Collections.Generic;

namespace Msgmcp.Core;

/// <summary>
/// The static description of one generated operation: route, origin, credential, success
/// statuses (status or "2XX" -> json|bytes|empty), request encoding (json|multipart|binary) and bounds.
/// Idempotent marks a required caller key (1-128); IdempotencyOptional an optional one (1-256)
/// the runtime generates as a UUID v4 when the caller passes none. Retry is the contract's
/// x-msgmcp-retry ("safe" or "keyed"); null means never.
/// </summary>
internal sealed record OperationSpec(
    string Id,
    string Method,
    string Path,
    string Origin,
    string Credential,
    IReadOnlyDictionary<string, string> Success,
    IReadOnlySet<string> Codes,
    string? Media = null,
    string? Request = null,
    bool Idempotent = false,
    bool IdempotencyOptional = false,
    string? Retry = null,
    string? CredentialQuery = null,
    int? MaxBody = null,
    int? MaxResponse = null,
    int? MaxDepth = null,
    int? MaxTokens = null);

/// <summary>One part of a multipart/form-data request body (for example a JPEG named "media").</summary>
public sealed record Part(string Name, string ContentType, byte[] Data);
