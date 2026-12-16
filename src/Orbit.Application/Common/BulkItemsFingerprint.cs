using System.Security.Cryptography;
using System.Text.Json;

namespace Orbit.Application.Common;

/// <summary>
/// The idempotency fingerprint of a bulk command: a hash of every field of every item, so a retry with the same items
/// replays and a call with other items under the same key runs.
/// </summary>
internal static class BulkItemsFingerprint
{
    public static string Of<TItem>(IReadOnlyList<TItem> items) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(items)));
}
