using System.Text.Json.Serialization;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public sealed record OneSmallStepAction(string Id, string Label, string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StartingStep? PreviousStep = null);

public sealed record OneSmallStepCard(StartingStep Suggestion, IReadOnlyList<OneSmallStepAction> Actions)
{
    internal static string Readable(OneSmallStepCard card) => card.Suggestion.Step;

    internal OneSmallStepCard ForClient(bool supportsContext) => this with
    {
        Actions = Actions.Select(action => action with
        {
            PreviousStep = supportsContext && action.Id == "smaller" ? Suggestion : null
        }).ToArray()
    };
}
