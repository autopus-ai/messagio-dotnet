using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Msgmcp.Crm;

/// <summary>
/// Signs the identity token a browser or app presents with a publishable ingest key to attach a
/// user id. The backend holds the workspace identity secret; the device holds only the token.
/// The format is the contract's identity_token: a compact HS256 JWS whose header is exactly
/// {"alg","kid"} and whose claims are exactly {"wid","sub","iat","exp"}, in that order, so every
/// SDK emits byte-identical tokens for the same input.
/// </summary>
public static class IdentityTokens
{
    /// <summary>The longest lifetime the server accepts.</summary>
    public static readonly TimeSpan MaxTtl = TimeSpan.FromDays(7);
    private static readonly Regex Secret = new(@"^msk_id_[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Kid = new(@"^ik_[0-9a-f]{16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Workspace = new(@"^[!-~]{1,128}\z", RegexOptions.CultureInvariant);

    /// <summary>Signs a token; ttl is whole seconds from one second to seven days, issuedAt defaults to now.</summary>
    public static string Sign(string externalId, string workspaceId, TimeSpan ttl, string secret, string kid, DateTimeOffset? issuedAt = null)
    {
        MsgmcpException.Require(secret is not null && Secret.IsMatch(secret));
        MsgmcpException.Require(kid is not null && Kid.IsMatch(kid));
        MsgmcpException.Require(externalId is not null && CrmValidation.UserId.IsMatch(externalId));
        MsgmcpException.Require(workspaceId is not null && Workspace.IsMatch(workspaceId));
        MsgmcpException.Require(ttl.Ticks % TimeSpan.TicksPerSecond == 0 && ttl >= TimeSpan.FromSeconds(1) && ttl <= MaxTtl);
        var iat = (issuedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        MsgmcpException.Require(iat >= 0);
        var header = Segment(CrmJson.Write(new Dictionary<string, object?> { ["alg"] = "HS256", ["kid"] = kid }));
        var claims = Segment(CrmJson.Write(new Dictionary<string, object?>
        {
            ["wid"] = workspaceId, ["sub"] = externalId, ["iat"] = iat, ["exp"] = iat + (long)ttl.TotalSeconds,
        }));
        var signing = header + "." + claims;
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret!), Encoding.ASCII.GetBytes(signing));
        return signing + "." + Base64Url(signature);
    }

    private static string Segment(string json) => Base64Url(Encoding.UTF8.GetBytes(json));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
