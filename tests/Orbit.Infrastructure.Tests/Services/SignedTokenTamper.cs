using System.Buffers.Text;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>
/// Tampers with a signed token by changing its decoded signature. A replacement of trailing characters can
/// decode to the same bytes, because the last character holds padding bits (RFC 4648 section 3.5).
/// </summary>
internal static class SignedTokenTamper
{
    public static string FlipSignatureBit(string token)
    {
        var signatureStart = token.IndexOf('.') + 1;
        var signature = Base64Url.DecodeFromChars(token.AsSpan(signatureStart));
        signature[0] ^= 1;
        return token[..signatureStart] + Base64Url.EncodeToString(signature);
    }
}
