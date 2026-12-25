using System.Text.Json;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Loop;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

internal static class ChatResponseNegotiation
{
    public static async Task<ChatResponse> RecoverEmptyAnswerAsync(ProcessUserChatCommand request,
        string? language, ChatResponse? response, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var message = ErrorCopy.Resolve("chat.answer.empty", LocaleHelper.IsPortuguese(ChatLocale.Resolve(request.ClientContext, language)));
        if (request.StreamSink is not null)
        {
            await request.StreamSink(ChatStreamEvent.Reset());
            await request.StreamSink(ChatStreamEvent.Delta(message));
        }
        return (response ?? new ChatResponse(null, [], CorrelationId: request.CorrelationId)) with
        {
            AiMessage = message,
            FollowUps = null,
            Parts = request.ClientContext?.SupportsParts == true ? [new ChatTextPart(message)] : null
        };
    }

    public static ChatResponse ForAllowance(ChatResponse response, AgentClientContext? client, bool consumed)
    {
        bool? allowance = client?.SupportsMessageAllowance == true ? consumed : null;
        return response.MessageAllowanceConsumed == allowance ? response : response with { MessageAllowanceConsumed = allowance };
    }

    public static ChatResponse ForPendingPreview(ChatResponse response, bool supportsParts, string? language = null)
    {
        if (supportsParts || response.PendingOperations is not { Count: > 0 } previews
            || !string.IsNullOrWhiteSpace(response.AiMessage)) return response;
        var names = previews.SelectMany(preview => preview.Items?.Select(item => item.EntityName)
                ?? preview.Changes?.Select(change => change.EntityName) ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal)
            .Select(name => "- " + name.ReplaceLineEndings(" "));
        var instruction = ErrorCopy.Resolve(previews.All(preview => preview.CapabilityId == AgentCapabilityIds.ApiKeysRead
                && preview.ConfirmationRequirement == AgentConfirmationRequirement.StepUp)
            ? ErrorCodes.ApiKeyCreationChallengeRequired : "chat.answer.pendingPreview", LocaleHelper.IsPortuguese(language));
        return response with { AiMessage = string.Join("\n", new[] { instruction }.Concat(names)), Parts = null };
    }

    public static ChatResponse ForClient(ChatResponse response, AgentClientContext? client, IReadOnlyList<string> flags,
        string? language = null, string? timeZone = null, DateOnly? userToday = null)
    {
        language = ChatLocale.Resolve(client, language);
        response = ForAllowance(response, client, response.MessageAllowanceConsumed ?? false);
        var supportsParts = client?.SupportsParts == true && !flags.Contains(FeatureFlagKeys.AiPartsDisabled);
        if (response.Parts is null) return ForPendingPreview(response, supportsParts, language);
        var negotiated = new List<ChatResponsePart>();
        var downgraded = false;
        foreach (var part in response.Parts)
        {
            if (client?.SupportsParts != true && part is ChatBlockPart field && WithCardField(response, field, client, flags) is { } filled)
            {
                (response, downgraded) = (filled, true);
                continue;
            }
            var shown = part is ChatBlockPart block ? BlockForClient(block, client, flags) : part;
            downgraded |= shown is null;
            negotiated.Add(shown ?? new ChatTextPart(Fallback(Decode((ChatBlockPart)part), language, timeZone, userToday)));
        }
        var text = string.Join("\n\n", negotiated.OfType<ChatTextPart>().Select(part => part.Text));
        var followUps = client?.SupportsFollowUps == true && !flags.Contains(FeatureFlagKeys.AiFollowUpsDisabled);
        return ForPendingPreview(response with
        {
            Parts = supportsParts ? negotiated : null,
            AiMessage = downgraded ? text : response.AiMessage,
            FollowUps = followUps ? response.FollowUps : null,
            FollowUpContext = followUps && client?.SupportsFollowUpContext == true ? response.FollowUpContext : null
        }, supportsParts, language);
    }

    /// <summary>The block in the form that this app reads, or null when the app needs text in its place.</summary>
    internal static ChatBlockPart? BlockForClient(ChatBlockPart block, AgentClientContext? client, IReadOnlyList<string> flags)
    {
        var value = Decode(block);
        if (client?.SupportsParts != true || flags.Contains(FeatureFlagKeys.AiPartsDisabled) || !Supported(block.Kind, value, client, flags)) return null;
        return block with
        {
            Block = value is OneSmallStepCard step ? step.ForClient(client.SupportsStartingStepContext == true)
                : ProcessUserChatCommandHandler.ForClient(value!, client, flags)
        };
    }

    /// <summary>
    /// An app from before the parts reads each card in a field of its own. Returns null when this app does not read the card,
    /// or when the field already holds another one, so the card comes as text.
    /// </summary>
    private static ChatResponse? WithCardField(ChatResponse response, ChatBlockPart part, AgentClientContext? client, IReadOnlyList<string> flags)
    {
        if (Decode(part) is not { } value || !Supported(part.Kind, value, client, flags)) return null;
        return ProcessUserChatCommandHandler.ForClient(value, client, flags) switch
        {
            HabitListCard card when response.HabitList is null => response with { HabitList = card },
            GoalListCard card when response.GoalList is null => response with { GoalList = card },
            MetricsCard card when response.MetricsCard is null => response with { MetricsCard = card },
            PeriodInsightCard card when response.PeriodInsight is null => response with { PeriodInsight = card },
            DaySummaryCard card when response.DaySummary is null => response with { DaySummary = card },
            StreakCard card when response.Streak is null => response with { Streak = card },
            CalendarCard card when response.Calendar is null => response with { Calendar = card },
            RecordListCard card => response with { RecordLists = [.. response.RecordLists ?? [], card] },
            AccountRowsCard card when response.AccountRows is null => response with { AccountRows = card },
            _ => null
        };
    }

    private static bool Supported(string kind, object? value, AgentClientContext? client, IReadOnlyList<string> flags) =>
        value is not null && (client?.SupportsParts != true || client.PartKinds?.Contains(kind, StringComparer.Ordinal) == true)
        && ProcessUserChatCommandHandler.ReadSubtypeEnabled(value, client, flags.Contains(FeatureFlagKeys.AiBlockFirst))
        && (kind switch
        {
            "choice" or "pickList" or "question" => !flags.Contains(FeatureFlagKeys.AiAskBlocksDisabled),
            "oneSmallStep" or ChartCard.BlockKind => true,
            "habitRanking" => !flags.Contains(FeatureFlagKeys.AiPeriodBlocksDisabled),
            _ => ProcessUserChatCommandHandler.ReadKindEnabled(kind, client, flags)
        });

    private static object? Decode(ChatBlockPart part)
    {
        if (part.Block is not JsonElement element) return part.Block;
        Type? type = part.Kind switch
        {
            "habitList" => typeof(HabitListCard),
            "goalList" => typeof(GoalListCard),
            "metrics" => typeof(MetricsCard),
            "daySummary" => typeof(DaySummaryCard),
            "streak" => typeof(StreakCard),
            "gamification" => typeof(GamificationCard),
            "calendar" => typeof(CalendarCard),
            "habitMonth" => typeof(HabitMonthCard),
            "habitSuggestions" => typeof(HabitSuggestionsCard),
            "oneSmallStep" => typeof(OneSmallStepCard),
            "recordList" => typeof(RecordListCard),
            "accountRows" => typeof(AccountRowsCard),
            "periodInsight" => typeof(PeriodInsightCard),
            "periodTotal" => typeof(PeriodTotalCard),
            "periodComparison" => typeof(PeriodComparisonCard),
            "habitRanking" => typeof(HabitRankingCard),
            "choice" => typeof(AiChoiceBlock),
            "pickList" => typeof(AiPickListBlock),
            "question" => typeof(AiQuestionBlock),
            ChartCard.BlockKind => typeof(ChartCard),
            _ => null
        };
        try
        {
            return type is null ? null : element.Deserialize(type, ChatStreamEvent.SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The words that stand for a block in an app that cannot show it, and in the conversation that the model reads later.</summary>
    public static string Readable(ChatBlockPart part, string? language, string? timeZone, DateOnly? userToday) =>
        Fallback(Decode(part), language, timeZone, userToday);

    private static string Fallback(object? value, string? language, string? timeZone, DateOnly? userToday)
    {
        var text = value switch
        {
            HabitRankingCard card => HabitRankingCardBuilder.Readable(card.Ranking, language),
            HabitSuggestionsCard card => HabitSuggestionsPresentation.Readable(card),
            OneSmallStepCard card => OneSmallStepCard.Readable(card),
            AiChoiceBlock block => block.Question,
            AiPickListBlock block => block.Title,
            ChartCard chart => chart.Table(language),
            AiQuestionBlock block => string.Join("\n\n", new[] { block.Title, block.Intro }
                .Where(text => !string.IsNullOrWhiteSpace(text)).Concat(block.Questions.Select(question =>
                    question.Prompt + (question.Options is { Count: > 0 } options
                        ? "\n" + string.Join("\n", options.Select(option => "- " + option.Label))
                        : question.Type == "scale" ? $"\n1: {question.LowLabel}; 5: {question.HighLabel}"
                        : question.Type == "slider" ? FormattableString.Invariant($"\n{question.Min}..{question.Max} ({question.Step} {question.Unit})") : string.Empty)))),
            null => null,
            _ => ProcessUserChatCommandHandler.ReadFallback(value, language, timeZone, userToday)
        };
        return string.IsNullOrWhiteSpace(text) ? ErrorCopy.Resolve("chat.read.clientUnavailable", LocaleHelper.IsPortuguese(language)) : text;
    }
}
