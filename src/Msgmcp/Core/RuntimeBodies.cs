using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Msgmcp.Core;

/// <summary>The non-JSON request bodies of a generated operation.</summary>
public sealed partial class Runtime
{
    private static (string, byte[]) Binary(object body)
    {
        MsgmcpException.Require(body is IReadOnlyList<Part> { Count: 1 } parts && parts[0] is { Data.Length: > 0 }
            && Regex.IsMatch(parts[0].ContentType, "^[a-z]+/[A-Za-z0-9.+-]{1,64}(?:; ?[A-Za-z0-9_.-]{1,32}=[A-Za-z0-9_.-]{1,64}){0,4}$"));
        var part = ((IReadOnlyList<Part>)body)[0];
        return (part.ContentType, part.Data);
    }

    private static (string, byte[]) Multipart(object body)
    {
        MsgmcpException.Require(body is IReadOnlyList<Part> { Count: > 0 } parts
            && parts.All(p => p is not null && p.Data is { Length: > 0 } && Regex.IsMatch(p.Name, "^[A-Za-z0-9_.-]{1,64}$")
                && Regex.IsMatch(p.ContentType, "^[a-z]+/[A-Za-z0-9.+-]{1,64}$")));
        var list = (IReadOnlyList<Part>)body;
        var joined = Encoding.Latin1.GetString(list.SelectMany(p => p.Data).ToArray());
        string boundary;
        do boundary = "msgmcp-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        while (joined.Contains(boundary, StringComparison.Ordinal));
        using var buffer = new MemoryStream();
        foreach (var part in list)
        {
            buffer.Write(Encoding.ASCII.GetBytes("--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + part.Name
                + "\"\r\nContent-Type: " + part.ContentType + "\r\n\r\n"));
            buffer.Write(part.Data);
            buffer.Write("\r\n"u8);
        }
        buffer.Write(Encoding.ASCII.GetBytes("--" + boundary + "--\r\n"));
        return ("multipart/form-data; boundary=" + boundary, buffer.ToArray());
    }
}
