using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Orbit.Domain.Models;

namespace Orbit.Api.OpenApi;

/// <summary>
/// Keeps the previous component name of each type that a response references through a nullable <c>oneOf</c>. The OpenAPI gate
/// reads a new name there as an added <c>oneOf</c> member, which breaks an installed client, so these names change in the
/// contract stage. https://github.com/oasdiff/oasdiff/blob/main/docs/BREAKING-CHANGES-EXAMPLES.md
/// </summary>
internal static class PublishedSchemaNames
{
    private static readonly Dictionary<Type, string> Pinned = new()
    {
        [typeof(AiNextAction)] = "AstraNextAction",
        [typeof(AiPlan)] = "AstraPlan",
        [typeof(AiPlanStep)] = "AstraPlanStep",
    };

    public static string? ReferenceId(JsonTypeInfo typeInfo) =>
        Pinned.TryGetValue(typeInfo.Type, out var name) ? name : OpenApiOptions.CreateDefaultSchemaReferenceId(typeInfo);

    public static string ComponentName(Type type) => Pinned.GetValueOrDefault(type, type.Name);
}
