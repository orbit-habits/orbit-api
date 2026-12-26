using System.Text.Json;
using System.Text.Json.Nodes;
using MediatR;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Queries;

public sealed record GetLatestConversationQuery(Guid UserId, Guid? ConversationId = null, long? BeforeOrder = null, int PageSize = 40,
    AgentClientContext? ClientContext = null) : IRequest<Result<ConversationPage>>;

public sealed class GetLatestConversationQueryHandler(IConversationTurnRecorder store, IFeatureFlagService flags,
    SameTitleDetailWriter sameTitleDetail,
    IGenericRepository<User> users, IIssuedAiBlockStore blocks) : IRequestHandler<GetLatestConversationQuery, Result<ConversationPage>>
{
    public async Task<Result<ConversationPage>> Handle(GetLatestConversationQuery request, CancellationToken cancellationToken)
    {
        if (!(await flags.GetEnabledKeysForUserAsync(request.UserId, cancellationToken)).Contains(FeatureFlagKeys.AiConversationRecording))
            return Result.Failure<ConversationPage>(ConversationErrors.NotFound);
        var conversation = await store.GetLatestAsync(request.UserId, request.ConversationId, request.BeforeOrder, request.PageSize, cancellationToken);
        if (conversation is null)
            return Result.Failure<ConversationPage>(ConversationErrors.NotFound);
        var cards = await ReadAnsweredQuestionsAsync(request.UserId, conversation.Turns, cancellationToken);
        var locale = cards.Count > 0 || conversation.Turns.Any(AiQuestionAnswerText.IsStoredAnswer)
            ? await ChatLocale.ResolveAsync(request.ClientContext,
                async () => (await users.GetByIdAsync(request.UserId, cancellationToken))?.Language)
            : null;
        var readable = conversation with
        {
            Turns = [.. conversation.Turns.Select(turn => turn.Role != "user" ? turn
                : AiQuestionAnswerText.IsStoredAnswer(turn) ? turn with { Content = AiQuestionAnswerText.ReadStored(turn.Content, locale) }
                : AiQuestionAnswerText.ReadAnswered(turn.Content, cards, locale) is { } words ? turn with { Content = words }
                : turn)]
        };
        return Result.Success(await sameTitleDetail.WriteAsync(request.UserId, readable, request.ClientContext, cancellationToken));
    }

    private async Task<IReadOnlyList<(AiBlockDefinition Definition, AiBlockAnswer Answer)>> ReadAnsweredQuestionsAsync(Guid userId,
        IReadOnlyList<ConversationDisplayTurn> turns, CancellationToken cancellationToken)
    {
        var ids = turns.Where(turn => turn.Role == "assistant").SelectMany(turn => QuestionBlockIds(turn.ResponseJson)).Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        return [.. (await blocks.GetAnsweredAsync(ids, userId, cancellationToken))
            .Select(block => (Definition: block.ReadDefinition(), Answer: JsonSerializer.Deserialize<AiBlockAnswer>(block.AnswerJson!)))
            .Where(card => card.Definition.Form == AiBlockKinds.Question && card.Answer is not null)
            .Select(card => (card.Definition, card.Answer!))];
    }

    private static IEnumerable<Guid> QuestionBlockIds(string? responseJson)
    {
        if (responseJson is null)
            return [];
        try
        {
            return JsonNode.Parse(responseJson)?["parts"] is JsonArray parts
                ? [.. parts.OfType<JsonObject>()
                    .Where(part => part["kind"] is JsonValue kind && kind.TryGetValue(out string? value) && value == AiBlockKinds.Question)
                    .Select(part => part["block"]?["blockId"])
                    .OfType<JsonValue>()
                    .Select(value => value.TryGetValue(out Guid id) ? id : Guid.Empty)
                    .Where(id => id != Guid.Empty)]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
