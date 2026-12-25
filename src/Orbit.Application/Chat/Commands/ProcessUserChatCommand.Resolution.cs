using static Orbit.Application.Chat.Tools.ToolArgumentNames;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Orbit.Domain.Entities;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private static bool IsExplicitHabitCreate(string message) => Regex.IsMatch(message,
        @"\b(crie|cria|criar|create|add|adicione)\s+(?:(?:um|uma|o|a|os|as|new|one|novo|nova)\s+)?(?:h[aá]bitos?|habits?|rotina)\b",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsTagOnlyIntent(string message) =>
        Regex.IsMatch(message, @"\b(tags?|etiquetas?)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
        && !IsExplicitHabitCreate(message);

    private static bool RequestsExistingParent(string message, IReadOnlyList<Habit> habits)
    {
        var normalized = HabitNameMatcher.Normalize(message);
        if (Regex.IsMatch(normalized, @"\b(divida|dividir|split|break down)\b", RegexOptions.None, TimeSpan.FromSeconds(1)))
            return true;
        var asksForChildren = Regex.IsMatch(normalized, @"\b(sub habitos?|subhabitos?|children|child)\b",
            RegexOptions.None, TimeSpan.FromSeconds(1));
        return habits.Any(habit =>
            HabitNameMatcher.NamesTitleAfter(message, @"\b(under|dentro d[oa]|sob [oa]|n[oa] habito|ao habito)\s+", habit.Title)
            || asksForChildren && HabitNameMatcher.NamesTitleAfter(message, @"\b(no|na|ao|do|da|of|em)\s+(?:habito\s+)?", habit.Title));
    }

    private async Task SeedProposedHabitNamesAsync(ProcessUserChatCommand request, ToolExecutionAccumulator results, CancellationToken ct)
    {
        if (request.History is not { Count: > 0 }) return;
        var proposals = await execution.PendingOperationStore.GetPendingHabitCreationsAsync(request.UserId, ct);
        var normalizedMessage = HabitNameMatcher.Normalize(request.Message);
        var asksForReplacement = Regex.IsMatch(normalizedMessage,
            @"\b(nova|new|outra|another)\s+(previa|preview)\b|\b(prepare|preparar|make)\s+(?:(?:um|uma|a)\s+)?(?:nova|new|outra|another)(?: one)?$|\b(again|de novo|reprepare)\b",
            RegexOptions.None, TimeSpan.FromSeconds(1));
        foreach (var name in proposals)
        {
            var named = HabitNameMatcher.Matches(request.Message, name.Title);
            if (asksForReplacement && (named || proposals.Count == 1))
            {
                if (await execution.PendingOperationStore.FindHabitCreationReplacementAsync(request.UserId, name.Title, name.ParentHabitId, ct)
                    is { Count: > 0 } replaced)
                {
                    ReplaceWithTheTurn(request.UserId, replaced, results);
                    continue;
                }
                results.BlockedReplacementNames.Add(name.Title);
                results.PendingDuplicateNames.Add(name.Title);
            }
            var key = (name.ParentHabitId, HabitNameMatcher.TitleKey(name.Title));
            results.ProposedHabitNames.Add(key);
            results.PendingHabitNames[key] = name.Title;
        }
    }

    /// <summary>
    /// The earlier creation previews that a new preview of the turn replaces close when the turn ends with its answer,
    /// or when a failed answer turn replays its checkpoint, so a withdrawn turn replaces nothing.
    /// </summary>
    private void ReplaceWithTheTurn(Guid userId, IEnumerable<Guid> replaced, ToolExecutionAccumulator results)
    {
        foreach (var id in replaced)
            results.Previews.Replace(id, async _ =>
                await execution.PendingOperationStore.GetExecutionAsync(userId, id, CancellationToken.None) is { } stored
                && await execution.PendingOperationStore.CancelAsync(userId, id,
                    AgentOperationFingerprint.Compute(stored.OperationId, stored.Arguments.GetRawText())));
    }

    private static bool HasResolutionQuestion(ToolExecutionAccumulator results) =>
        results.MissingHabitNames.Count + results.ExistingDuplicateNames.Count
            + results.PendingDuplicateNames.Count + results.AmbiguousHabitNames.Count > 0;

    private static ResponseCards ApplyResolutionToCards(ResponseCards cards, ToolExecutionAccumulator results, string? language)
    {
        if (!HasResolutionQuestion(results))
            return cards;
        var message = AddResolutionQuestion(null, results, language)!;
        return cards with
        {
            AiMessage = message,
            ServerComposedText = true,
            Parts = cards.Parts is null ? null : new ChatResponsePart[] { new ChatTextPart(message) }
                .Concat(cards.Parts.Where(part => part is not ChatTextPart)).ToArray()
        };
    }

    private static AiToolCall? ResolveHabitCall(AiToolCall call, ToolExecutionAccumulator results)
    {
        if (JsonNode.Parse(call.Args.GetRawText()) is not JsonObject arguments
            || new[] { HabitId, ParentHabitId }.Any(key => arguments[key] is not null
                && (arguments[key] is not JsonValue value || !value.TryGetValue<string>(out _)))
            || arguments["habit_ids"] is { } ids && (ids is not JsonArray array
                || array.Any(item => item is not JsonValue value || !value.TryGetValue<string>(out _))))
        {
            results.InvalidCalls[call.Id] = "Tool arguments must be an object with string habit identifiers.";
            return null;
        }

        if (call.Name is "create_habit" or BulkCreateHabits or "create_sub_habit")
            return ResolveHabitCreation(call, arguments, results);

        if (!ResolveHabitIdentifiers(arguments, call, results)
            || !ResolveSearchFilter(call, arguments, results))
            return null;

        return call with { Args = JsonSerializer.SerializeToElement(arguments) };
    }

    private static bool ResolveSearchFilter(AiToolCall call, JsonObject arguments, ToolExecutionAccumulator results)
    {
        if (!BulkNoChangesOutcome.Supports(call.Name) || BulkItemsArgument.Get(call.Name, arguments) is not null
            || arguments["filter"] is not JsonObject)
            return true;
        var (filter, error) = BulkHabitToolArguments.ParseRequiredFilter(JsonSerializer.SerializeToElement(arguments));
        if (error is not null || string.IsNullOrWhiteSpace(filter?.Search)
            || results.AllHabits.Any(habit => HabitNameMatcher.Matches(habit.Title, filter.Search)))
            return true;
        RecordUnresolved(results, call.Id, "filter.search", filter.Search, matches: null);
        return false;
    }

    private static bool ResolveHabitIdentifiers(JsonObject arguments, AiToolCall call, ToolExecutionAccumulator results)
    {
        foreach (var key in new[] { HabitId, ParentHabitId })
        {
            if (arguments[key] is not JsonValue value || !value.TryGetValue<string>(out var name)
                || Guid.TryParse(name, out _))
                continue;
            var habit = ResolveHabitName(results, call.Id, key, name);
            if (habit is null)
                return false;
            arguments[key] = habit.Id.ToString();
        }

        if (arguments["habit_ids"] is JsonArray names)
        {
            var ids = new HashSet<Guid>();
            foreach (var value in names)
            {
                if (value is not JsonValue nameValue || !nameValue.TryGetValue<string>(out var name))
                    return true;
                if (Guid.TryParse(name, out var id))
                    ids.Add(id);
                else if (ResolveHabitName(results, call.Id, "habit_ids", name) is { } habit)
                    ids.Add(habit.Id);
            }
            if (ids.Count == 0 && names.Count == 0 && call.Name == "create_goal")
                return true;
            if (ids.Count == 0)
            {
                if (names.Count == 0)
                    RecordUnresolved(results, call.Id, "habit_ids", string.Empty, matches: null, isEmpty: true);
                return false;
            }
            if (call.Name == "create_goal" && ids.Count != names.Count)
                return false;
            arguments["habit_ids"] = new JsonArray(ids.Order().Select(id => (JsonNode?)JsonValue.Create(id.ToString())).ToArray());
        }

        return true;
    }

    private static AiToolCall? ResolveHabitCreation(AiToolCall call, JsonObject arguments, ToolExecutionAccumulator results)
    {
        var validation = new Validators.HabitProposalValidator().Validate(new Validators.HabitProposal(string.Empty, call.Args));
        if (!validation.IsValid)
        {
            results.InvalidCalls[call.Id] = string.Join(" ", validation.Errors.Select(error => error.ErrorMessage).Distinct());
            return null;
        }
        var items = call.Name == BulkCreateHabits ? arguments[ToolArgumentNames.Habits] as JsonArray : new JsonArray(arguments.DeepClone());
        if (items is null || items.Any(item => item is not JsonObject))
        {
            results.InvalidCalls[call.Id] = "Habits must be an array of objects.";
            return null;
        }
        items = HabitHeadingParents.UnwrapExistingParents(items, results.ParentHeadings);
        var allHaveHeadings = items.Count > 0 && items.OfType<JsonObject>()
            .All(item => HabitHeadingParents.ForItem(item, results.ParentHeadings) is not null);
        if (allHaveHeadings)
            arguments.Remove(ParentHabitId);
        else if (!ResolveHabitIdentifiers(arguments, call, results))
            return null;
        if (!BindHeadingItems(call, items, results))
            return null;
        if (results.RequiresExistingParent && items.Count == 1 && items[0] is JsonObject root
            && root["title"] is JsonValue titleValue && titleValue.TryGetValue<string>(out var title)
            && root[SubHabits] is JsonArray children
            && ResolveHabitName(results, call.Id, "title", title) is { } parent)
        {
            arguments = new JsonObject { [ParentHabitId] = parent.Id.ToString(), [ToolArgumentNames.Habits] = children.DeepClone() };
            call = call with { Name = BulkCreateHabits };
            items = arguments[ToolArgumentNames.Habits]!.AsArray();
        }
        else if (arguments[ParentHabitId] is null && results.RequiresExistingParent && !allHaveHeadings)
        {
            var name = (items.FirstOrDefault() as JsonObject)?["title"]?.ToString() ?? string.Empty;
            if (!results.AmbiguousHabitNames.ContainsKey(name))
                RecordUnresolved(results, call.Id, ParentHabitId, name, matches: null);
            return null;
        }
        var proposed = NewHabitItems(items, arguments, results);
        if (proposed is null)
        {
            results.InvalidCalls[call.Id] = "Every habit must have a non-empty string title.";
            return null;
        }
        if (proposed.Count == 0)
        {
            results.RepeatedTitleCallIds.Add(call.Id);
            return null;
        }
        return BindCreationOperation(call, arguments, proposed, allHaveHeadings);
    }

    private static bool BindHeadingItems(AiToolCall call, JsonArray items, ToolExecutionAccumulator results)
    {
        foreach (var item in items.OfType<JsonObject>())
        {
            if (HabitHeadingParents.ForItem(item, results.ParentHeadings) is { } heading)
                HabitHeadingParents.Bind(item, heading, removeInventedDescription: true);
            else if (item[ParentHabitId] is not null)
            {
                if (!results.RequiresExistingParent)
                    item[HabitHeadingParents.SuggestedParentField] = true;
                if (!ResolveHabitIdentifiers(item, call, results)) return false;
            }
        }
        return true;
    }

    private static AiToolCall BindCreationOperation(AiToolCall call, JsonObject arguments, JsonArray proposed, bool hasHeadings)
    {
        if (call.Name != BulkCreateHabits && proposed.Count > 1)
        {
            call = call with { Name = BulkCreateHabits };
            arguments = new JsonObject();
        }
        if (call.Name == BulkCreateHabits)
            arguments[ToolArgumentNames.Habits] = proposed;
        else
        {
            arguments = proposed[0]!.AsObject();
            if (arguments[ParentHabitId] is not null)
            {
                if (Guid.TryParse(arguments[ParentHabitId]!.ToString(), out _))
                    call = call with { Name = "create_sub_habit" };
                else
                {
                    arguments = new JsonObject { [ToolArgumentNames.Habits] = proposed };
                    call = call with { Name = BulkCreateHabits };
                }
            }
            else if (hasHeadings)
            {
                arguments = new JsonObject { [ToolArgumentNames.Habits] = proposed };
                call = call with { Name = BulkCreateHabits };
            }
        }
        if (proposed.OfType<JsonObject>().Any(item => item[HabitId] is not null || item[HabitHeadingParents.SuggestedParentField] is not null))
        {
            call = call with { Name = BulkCreateHabits };
            arguments = new JsonObject { [ToolArgumentNames.Habits] = proposed.DeepClone() };
        }
        return call with { Args = JsonSerializer.SerializeToElement(arguments) };
    }

    private static JsonArray? NewHabitItems(JsonArray items, JsonObject arguments, ToolExecutionAccumulator results)
    {
        if (items.Any(item => !HasHabitTitle(item))) return null;
        Guid? parentId = Guid.TryParse(arguments[ParentHabitId]?.ToString(), out var parsed) ? parsed : null;
        var proposed = new JsonArray();
        foreach (var item in items.OfType<JsonObject>())
        {
            if (results.IsTaggingIntent) continue;
            var name = item["title"]!.GetValue<string>();
            var itemParentId = Guid.TryParse(item[ParentHabitId]?.ToString(), out var itemParent) ? itemParent : parentId;
            BindExistingHabit(item, name, itemParentId, results);
            var key = (itemParentId, HabitNameMatcher.TitleKey(name));
            if (!results.ProposedHabitNames.Add(key))
            {
                if (!results.Policy.ChangePlan || results.PendingHabitNames.ContainsKey(key))
                    results.PendingDuplicateNames.Add(results.PendingHabitNames.GetValueOrDefault(key, name));
                continue;
            }
            proposed.Add(item.DeepClone());
        }
        return proposed;
    }

    private static bool HasHabitTitle(JsonNode? item) => item is JsonObject habit
        && habit["title"] is JsonValue value && value.TryGetValue<string>(out var title) && !string.IsNullOrWhiteSpace(title);

    private static void BindExistingHabit(JsonObject item, string name, Guid? parentId, ToolExecutionAccumulator results)
    {
        if (Guid.TryParse(item[HabitId]?.ToString(), out var suppliedId))
        {
            if (results.AllHabits.FirstOrDefault(habit => habit.Id == suppliedId) is { } target)
                item["title"] = target.Title;
            return;
        }
        var matches = results.Habits.Where(habit => HabitNameMatcher.TitleKey(habit.Title) == HabitNameMatcher.TitleKey(name)
            && (parentId is null || habit.ParentHabitId == parentId)).ToArray();
        if (matches.Length > 1)
        {
            item[HabitId] = name;
            item[HabitHeadingParents.ExistingCandidatesField] = new JsonArray(matches.Select(habit => (JsonNode?)JsonValue.Create(habit.Id.ToString())).ToArray());
        }
        if (matches.Length != 1) return;
        var existing = matches[0];
        item[HabitId] = existing.Id.ToString();
        item["title"] = existing.Title;
        if (item[ParentHabitId] is null && existing.ParentHabitId is { } existingParent)
            item[ParentHabitId] = existingParent.ToString();
    }

    private async Task CoalesceLogCallsAsync(IReadOnlyList<AiToolCall> calls,
        Dictionary<string, AiToolCall?> resolvedCalls, Guid userId, ToolExecutionAccumulator results, CancellationToken ct)
    {
        var logs = calls.Select(call => resolvedCalls[call.Id]).OfType<AiToolCall>()
            .Where(call => call.Name == "bulk_log_habits").ToList();
        if (logs.Count == 0)
            return;
        var entries = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var matchedCalls = new List<AiToolCall>();
        foreach (var call in logs)
        {
            var expanded = await BulkHabitLogArguments.ExpandAsync(call.Args, data.HabitRepository,
                execution.UserDateService, userId, ct, results.AllHabits);
            if (expanded.IsFailure)
            {
                results.InvalidCalls[call.Id] = expanded.Error!;
                resolvedCalls[call.Id] = null;
                continue;
            }
            if (expanded.Value is not { } expandedArguments)
                continue;
            matchedCalls.Add(call);
            foreach (var item in expandedArguments.GetProperty("revised_items").EnumerateArray())
                entries.TryAdd(Orbit.Domain.Common.AgentOperationFingerprint.Compute("log", item.GetRawText()), item.Clone());
        }
        if (entries.Count == 0)
            return;
        var first = matchedCalls[0];
        resolvedCalls[first.Id] = first with
        {
            Args = JsonSerializer.SerializeToElement(new { revised_items = entries.Values.ToArray() })
        };
        foreach (var call in matchedCalls.Where(call => call.Id != first.Id))
        {
            if (resolvedCalls[call.Id] is not null)
                results.MergedCallIds.Add(call.Id);
            resolvedCalls[call.Id] = null;
        }
    }

    private static Habit? ResolveHabitName(ToolExecutionAccumulator results, string callId, string path, string name)
    {
        var resolved = HabitNameMatcher.Resolve(results.Habits, name);
        if (resolved is not null)
            return resolved;
        var matches = results.Habits.Where(habit => HabitNameMatcher.Matches(habit.Title, name)).ToArray();
        if (matches.Length > 1)
            results.AmbiguousHabitNames[name] = matches.Select(habit => habit.Title).ToArray();
        RecordUnresolved(results, callId, path, name, matches.Length > 1 ? results.AmbiguousHabitNames[name] : null);
        return null;
    }

    /// <summary>
    /// Records why a call resolved to no write, per call id as <see cref="ToolExecutionAccumulator.InvalidCalls"/> does, beside the
    /// name sets of the whole turn that the person's question reads: a name that no habit matches, or one that several match.
    /// </summary>
    private static void RecordUnresolved(ToolExecutionAccumulator results, string callId, string path, string name,
        string[]? matches, bool isEmpty = false)
    {
        if (matches is null && !isEmpty)
            results.MissingHabitNames.Add(name);
        var error = isEmpty
            ? new ChangeError(callId, path, ChangeListCompiler.InvalidArguments, $"{path} is empty. Name at least one habit.")
            : matches is null
                ? new ChangeError(callId, path, ChangeListCompiler.RecordNotFound,
                    $"No habit matches \"{name}\". Read the habits to find the one that the person means, or ask the person which habit to use.")
                : new ChangeError(callId, path, ChangeListCompiler.RecordAmbiguous,
                    $"\"{name}\" matches more than one habit: {string.Join(", ", matches)}. Use the ID of the habit that the person means, or ask the person which one.",
                    Candidates: matches);
        if (!results.UnresolvedCalls.TryGetValue(callId, out var errors))
            results.UnresolvedCalls[callId] = errors = [];
        errors.Add(error);
    }

    /// <summary>One typed error for a call that named several names that resolved to nothing: the first error, with every message and candidate.</summary>
    private static ChangeError UnresolvedError(IReadOnlyList<ChangeError> errors) => errors.Count == 1 ? errors[0] : errors[0] with
    {
        Message = string.Join(" ", errors.Select(error => error.Message)),
        Candidates = errors.SelectMany(error => error.Candidates ?? []).ToArray() is { Length: > 0 } candidates ? candidates : null
    };

    private static ToolCallOutcome ResolvedWithoutWrite(AiToolCall call, ToolExecutionAccumulator results, string? language)
    {
        var merged = results.MergedCallIds.Contains(call.Id);
        var alreadyLogged = results.AlreadyLoggedCallIds.Contains(call.Id);
        var error = results.InvalidCalls.GetValueOrDefault(call.Id);
        var unresolved = results.UnresolvedCalls.TryGetValue(call.Id, out var reasons) ? UnresolvedError(reasons) : null;
        var meaning = error is null && (merged || alreadyLogged || results.RepeatedTitleCallIds.Contains(call.Id) && unresolved is null)
            ? ChangeMeaning.NeedsNoChange : ChangeMeaning.IsError;
        return new ToolCallOutcome(new AiToolCallResult(call.Name, call.Id, error is null, null, null,
            error, new
            {
                status = alreadyLogged ? "already_logged" : merged ? "merged_into_preview" : "no_new_preview",
                unresolved_names = results.MissingHabitNames.ToArray(),
                ambiguous_names = results.AmbiguousHabitNames,
                existing_duplicates = results.ExistingDuplicateNames.ToArray(),
                pending_duplicates = results.PendingDuplicateNames.ToArray(),
                instruction = results.Policy.Instruction(alreadyLogged
                    ? "These habits are already logged on that date, so this call changes nothing and holds no preview. Do not log them again."
                    : merged
                    ? "This call was merged into the held preview for this intent. Do not repeat the call or prepare another preview. Nothing changes until approval."
                    : error is not null
                        ? "These arguments were rejected before dispatch and produced no preview. Correct the validation error using the person's request, preserve all other requested actions and fields, then call the write tool again. Do not claim anything was saved."
                        : "No new preview was prepared. Ask about the returned missing, ambiguous or duplicate names. Ignore unsolicited creates for a tag-only request.")
            }), error is null ? null : new ActionResult(ToolNameToPascalCase(call.Name), ActionStatus.Failed, Error: ToolFailureMessage(language))
                .WithToolResultMessage(call, key: "toolFailure"), null, null, null, meaning, TypedError: unresolved);
    }

    private static string? AddResolutionQuestion(string? message, ToolExecutionAccumulator results, string? language)
    {
        if (!HasResolutionQuestion(results))
            return message;
        var portuguese = Orbit.Application.Common.LocaleHelper.IsPortuguese(language);
        var questions = new List<string>();
        if (results.MissingHabitNames.Count > 0)
        {
            var names = string.Join(", ", results.MissingHabitNames);
            questions.Add(results.MissingHabitNames.Count == 1
                ? portuguese ? $"Não encontrei este hábito: {names}. Qual hábito você quer usar?"
                    : $"I couldn't find this habit: {names}. Which habit would you like to use?"
                : portuguese ? $"Não encontrei estes hábitos: {names}. Quais hábitos você quer usar?"
                    : $"I couldn't find these habits: {names}. Which habits would you like to use?");
        }
        foreach (var (name, matches) in results.AmbiguousHabitNames)
            questions.Add(portuguese ? $"Para {name}, encontrei: {string.Join(", ", matches)}. Qual hábito você quer usar?"
                : $"For {name}, I found: {string.Join(", ", matches)}. Which habit would you like to use?");
        foreach (var name in results.ExistingDuplicateNames)
            questions.Add(portuguese ? $"O hábito {name} já existe. Você quer usar esse hábito ou criar outro com um nome diferente?"
                : $"The habit {name} already exists. Would you like to use it or create another with a different name?");
        foreach (var name in results.PendingDuplicateNames)
            questions.Add(results.BlockedReplacementNames.Contains(name)
                ? portuguese ? $"A prévia para criar {name} também inclui outros hábitos. Quais itens você quer manter na prévia?"
                    : $"The preview to create {name} also includes other habits. Which items would you like to keep in the preview?"
                : portuguese ? $"Você já tem uma prévia aguardando para criar {name}. Aprove a prévia ou me peça para preparar uma nova."
                    : $"You already have a preview waiting to create {name}. Approve it, or ask me to prepare a new one.");
        if (results.PendingOperations.Count > 0)
            questions.Insert(0, portuguese ? "Revise a prévia antes de aprovar." : "Review the preview before approving.");
        return string.Join("\n\n", questions);
    }
}
