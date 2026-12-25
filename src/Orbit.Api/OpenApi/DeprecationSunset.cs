using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Orbit.Api.OpenApi;

/// <summary>
/// The sunset of every deprecated operation and response property. The OpenAPI gate refuses a deprecation without one, and it
/// refuses the removal of a deprecated element before this date. https://github.com/oasdiff/oasdiff/blob/main/docs/DEPRECATION.md
/// </summary>
public static class DeprecationSunset
{
    public const string Extension = "x-sunset";
    public const string Date = "2027-01-05";

    public static JsonNodeExtension Value() => new(JsonValue.Create(Date));
}
