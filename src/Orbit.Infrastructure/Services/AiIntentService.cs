#pragma warning disable OPENAI001

using Microsoft.Extensions.Logging;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orbit.Application.Common;
using Microsoft.Extensions.Options;
using OpenAI.Responses;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Configuration;

namespace Orbit.Infrastructure.Services;

public sealed partial class AiIntentService(
    BudgetedAiCompletionClient aiClient,
    IAiUsageRecorder usageRecorder,
    ILogger<AiIntentService> logger,
    IOptions<AiSettings>? settings = null) : IAiIntentService
{
    private const int StoredHistoryMessages = 2;
    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<Result<AiResponse>> SendWithToolsAsync(
        AiToolRequest request,
        Func<AiStreamEvent, Task>? streamSink = null,
        CancellationToken cancellationToken = default)
    {
        var (userMessage, systemPrompt, toolDeclarations, userId, imageData, imageMimeType, history) = request;

        var currentImages = new List<CurrentTurnImage>();
        var messages = new List<ResponseItem>
        {
            CreatePrefixMessage(systemPrompt, request.Purpose)
        };

        if (!string.IsNullOrWhiteSpace(request.AccountContext))
            messages.Add(CreatePrefixMessage(request.AccountContext, request.Purpose));

        AppendHistory(messages, history ?? [], currentImages);

        if (!string.IsNullOrWhiteSpace(request.DynamicContext))
            messages.Add(ResponseItem.CreateSystemMessageItem(request.DynamicContext));

        if (imageData is not null && !string.IsNullOrWhiteSpace(imageMimeType))
        {
            var image = CurrentTurnImage.Create(imageData, imageMimeType);
            currentImages.Add(image);
            messages.Add(ResponseItem.CreateUserMessageItem(
                [ResponseContentPart.CreateInputTextPart(userMessage),
                ResponseContentPart.CreateInputImagePart(new Uri(image.Marker))]));
        }
        else
        {
            messages.Add(ResponseItem.CreateUserMessageItem(userMessage));
        }

        var usageUserId = userId == Guid.Empty ? (Guid?)null : userId;
        var options = aiClient.Inner.CreateOptions(maxOutputTokens: AiOutputTokenLimits.ForPurpose(request.Purpose), userId: usageUserId,
            chat: request.Purpose == "chat");

        AddTools(options, toolDeclarations);
        return await CallWithToolsAsync(messages, options, usageUserId, streamSink, cancellationToken,
            telemetry: request.Telemetry, purpose: request.Purpose, currentImages: currentImages, callerBudget: request.Timeout);
    }

    /// <summary>
    /// The conversation as the turns that it was, each message of the person with what the server told the model before it.
    /// The last two messages of the person end a text that the provider keeps, so the next message pays for the new words only.
    /// WHY: https://developers.openai.com/api/docs/guides/prompt-caching
    /// </summary>
    private void AppendHistory(List<ResponseItem> messages, IReadOnlyList<ChatHistoryMessage> history, List<CurrentTurnImage> images)
    {
        var stored = history.Where(entry => ChatHistoryMessage.NormalizeRole(entry.Role) != ChatHistoryMessage.AssistantRole
            && !string.IsNullOrWhiteSpace(entry.Content)).TakeLast(StoredHistoryMessages).ToArray();
        foreach (var entry in history)
        {
            if (string.IsNullOrWhiteSpace(entry.Content) && entry.ImageData is null) continue;
            if (ChatHistoryMessage.NormalizeRole(entry.Role) == ChatHistoryMessage.AssistantRole)
            {
                messages.Add(ResponseItem.CreateAssistantMessageItem(entry.Content));
                continue;
            }
            if (entry.News is { Length: > 0 } news) messages.Add(ResponseItem.CreateSystemMessageItem(news));
            var parts = new List<ResponseContentPart>();
            if (!string.IsNullOrWhiteSpace(entry.Content))
                parts.Add(stored.Contains(entry, ReferenceEqualityComparer.Instance) ? CreateStoredText(entry.Content) : ResponseContentPart.CreateInputTextPart(entry.Content));
            if (entry.ImageData is { } bytes && !string.IsNullOrWhiteSpace(entry.ImageMimeType))
            {
                var image = CurrentTurnImage.Create(bytes, entry.ImageMimeType);
                images.Add(image);
                parts.Add(ResponseContentPart.CreateInputImagePart(new Uri(image.Marker)));
            }
            messages.Add(ResponseItem.CreateUserMessageItem(parts));
        }
    }

    public async Task<Result<AiResponse>> ContinueAsync(AiConversationContext conversationContext, IReadOnlyList<AiToolOutput> outputs,
        string? note = null, bool answerNow = false, Func<AiStreamEvent, Task>? streamSink = null, CancellationToken cancellationToken = default)
    {
        if (conversationContext?.Messages is not List<ResponseItem> messages || conversationContext.Options is not CreateResponseOptions options)
            return Result.Failure<AiResponse>(ErrorMessages.AiNoActiveConversation);
        foreach (var output in outputs) messages.Add(ResponseItem.CreateFunctionCallOutputItem(output.CallId, output.Text));
        if (note is not null) messages.Add(ResponseItem.CreateSystemMessageItem(note));
        if (answerNow) options.ToolChoice = ResponseToolChoice.CreateNoneChoice();
        return await CallWithToolsAsync(messages, options, conversationContext.UserId, streamSink, cancellationToken,
            telemetry: conversationContext.Telemetry, purpose: conversationContext.Purpose,
            currentImages: conversationContext.ImageInputs as IReadOnlyList<CurrentTurnImage>);
    }

    private MessageResponseItem CreatePrefixMessage(string text, string purpose)
    {
        return purpose == "chat" ? ResponseItem.CreateSystemMessageItem([CreateStoredText(text)]) : ResponseItem.CreateSystemMessageItem(text);
    }

    /// <summary>A text that ends a part of the request that the provider keeps for the next request.</summary>
    private ResponseContentPart CreateStoredText(string text)
    {
        if (!aiClient.Inner.ChatModel.StartsWith("gpt-6", StringComparison.OrdinalIgnoreCase)) return ResponseContentPart.CreateInputTextPart(text);
        return ModelReaderWriter.Read<ResponseContentPart>(BinaryData.FromObjectAsJson(new
        {
            type = "input_text",
            text,
            prompt_cache_breakpoint = new { mode = "explicit" }
        })) ?? throw new InvalidOperationException("The provider content could not be serialized.");
    }

    private async Task<Result<AiResponse>> CallWithToolsAsync(
        List<ResponseItem> messages,
        CreateResponseOptions options,
        Guid? userId,
        Func<AiStreamEvent, Task>? streamSink,
        CancellationToken cancellationToken,
        AiTurnTelemetry? telemetry = null, string purpose = "chat", IReadOnlyList<CurrentTurnImage>? currentImages = null,
        TimeSpan? callerBudget = null)
    {
        using var completionCancellation = aiClient.CreateCompletionCancellation(cancellationToken,
            streaming: streamSink is not null, callerBudget);
        cancellationToken = completionCancellation.Token;
        telemetry ??= new AiTurnTelemetry();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (logger.IsEnabled(LogLevel.Debug))
                LogCallingAiWithTools(logger);
            SetInputItems(options, messages);
            options.StreamingEnabled = streamSink is not null;
            var round = await aiClient.RunAsync(userId, client => CompleteObservedRoundAsync(client,
                messages, options, userId, telemetry, streamSink, stopwatch, cancellationToken, purpose, currentImages),
                cancellationToken, ModelReaderWriter.Write(options).ToString());
            if (round.RetryableIncomplete)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    LogRetryIncomplete(logger, round.ResponseId, round.InputTokenCount, round.IncompleteReason);
                stopwatch.Restart();
                var retry = await aiClient.RunAsync(userId, client => CompleteObservedRoundAsync(client,
                    messages, options, userId, telemetry, streamSink, stopwatch, cancellationToken, purpose, currentImages),
                    cancellationToken, ModelReaderWriter.Write(options).ToString());
                round = retry with
                {
                    ReportedTokenCount = round.ReportedTokenCount + retry.ReportedTokenCount,
                    RequestBudgetTokenCount = round.RequestBudgetTokenCount + retry.RequestBudgetTokenCount
                };
            }

            stopwatch.Stop();
            if (logger.IsEnabled(LogLevel.Debug))
                LogAiApiResponded(logger, stopwatch.ElapsedMilliseconds);

            var convCtx = new AiConversationContext
            {
                Messages = messages,
                ImageInputs = currentImages,
                Options = options,
                UserId = userId,
                Purpose = purpose,
                Telemetry = telemetry
            };
            if (round.IsTruncated)
                return Result.Success(new AiResponse
                {
                    TextMessage = round.Text,
                    ConversationContext = convCtx,
                    ReportedTokenCount = round.ReportedTokenCount,
                    RequestBudgetTokenCount = round.RequestBudgetTokenCount,
                    IsTruncated = true
                });

            if (round.ToolCalls.Count > 0)
            {
                var toolCalls = ToAiToolCalls(round.ToolCalls);

                if (logger.IsEnabled(LogLevel.Debug))
                {
                    var toolNames = string.Join(", ", toolCalls.Select(tc => tc.Name));
                    LogAiReturnedToolCalls(logger, toolCalls.Count, toolNames);
                }

                return Result.Success(new AiResponse
                {
                    TextMessage = round.Text,
                    ToolCalls = toolCalls,
                    ConversationContext = convCtx,
                    ReportedTokenCount = round.ReportedTokenCount,
                    RequestBudgetTokenCount = round.RequestBudgetTokenCount,
                    IsTruncated = round.IsTruncated
                });
            }

            if (logger.IsEnabled(LogLevel.Debug))
                LogAiReturnedTextResponse(logger, round.Text?.Length ?? 0);
            return Result.Success(new AiResponse
            {
                TextMessage = round.Text,
                ConversationContext = convCtx,
                ReportedTokenCount = round.ReportedTokenCount,
                RequestBudgetTokenCount = round.RequestBudgetTokenCount,
                IsTruncated = round.IsTruncated
            });
        }
        catch (Exception exception) when (AiProviderErrors.IsQuotaExhausted(exception))
        {
            return Result.Failure<AiResponse>(ErrorMessages.AiProviderQuotaExhausted);
        }
        catch (AiBudgetExceededException)
        {
            return Result.Failure<AiResponse>(AiBudgetExceededException.Error);
        }
        catch (JsonException ex)
        {
            if (logger.IsEnabled(LogLevel.Error))
                LogAiDeserializationFailed(logger, ex);
            return Result.Failure<AiResponse>(ErrorMessages.AiUnavailable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Error))
                LogAiApiCallFailed(logger, ex);
            return Result.Failure<AiResponse>(ErrorMessages.AiUnavailable);
        }
    }

    private async Task<CompletedRound> CompleteObservedRoundAsync(
        AiCompletionClient client, List<ResponseItem> messages, CreateResponseOptions options, Guid? userId,
        AiTurnTelemetry telemetry,
        Func<AiStreamEvent, Task>? streamSink, System.Diagnostics.Stopwatch stopwatch,
        CancellationToken cancellationToken, string purpose, IReadOnlyList<CurrentTurnImage>? currentImages)
    {
        var observation = new ModelCallObservation();
        var cancelled = false;
        try
        {
            return streamSink is null
                ? await CompleteBufferedRoundAsync(client, messages, options, observation, cancellationToken, purpose, currentImages)
                : await CompleteStreamingRoundAsync(client, messages, options, observation, streamSink, stopwatch, cancellationToken, purpose, currentImages);
        }
        catch (OperationCanceledException) when (AiCompletionClient.CompletionCancellation.CurrentCallerCancelled)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            var declaredNames = DeclaredToolNames(options);
            var toolNames = observation.Response?.OutputItems.OfType<FunctionCallResponseItem>()
                .Select(call => call.FunctionName)
                .Where(declaredNames.Contains)
                .ToArray() ?? [];
            if (observation.Response is { } response && logger.IsEnabled(LogLevel.Warning)
                && !response.OutputItems.OfType<FunctionCallResponseItem>().Any()
                && string.IsNullOrWhiteSpace(AiCompletionClient.GetAssistantOutputText(response)))
                LogEmptyRound(response, messages, declaredNames, telemetry.RoundCount + 1);
            telemetry.RecordRound(toolNames.Length);
            await RecordChatUsageAsync(observation.Response?.Usage, streamSink is null ? "buffered" : "streaming",
                userId, new AiCallTelemetry(telemetry.TraceId, stopwatch.Elapsed.TotalSeconds,
                    !cancelled && (observation.Response is null
                        || observation.Response.Status is not (ResponseStatus.Completed or ResponseStatus.Incomplete)),
                    toolNames, telemetry.Plan, observation.Response?.Usage is not null, cancelled), cancellationToken, purpose);
        }
    }

    private void LogEmptyRound(ResponseResult response, IReadOnlyList<ResponseItem> messages,
        HashSet<string> declaredNames, int roundIndex)
    {
        var outputKinds = response.OutputItems.GroupBy(item => item.Kind.ToString())
            .ToDictionary(group => group.Key, group => group.Count());
        var contentKinds = response.OutputItems.OfType<MessageResponseItem>().SelectMany(item => item.Content)
            .GroupBy(part => part.Kind.ToString()).ToDictionary(group => group.Key, group => group.Count());
        var roles = response.OutputItems.OfType<MessageResponseItem>().GroupBy(item => item.Role.ToString())
            .ToDictionary(group => group.Key, group => group.Count());
        var earlierToolNames = messages.OfType<FunctionCallResponseItem>().Select(call => call.FunctionName)
            .Where(declaredNames.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        LogAiEmptyRound(logger, roundIndex, response.Status?.ToString() ?? "unknown",
            response.IncompleteStatusDetails?.Reason?.ToString() ?? "none", JsonSerializer.Serialize(outputKinds),
            JsonSerializer.Serialize(contentKinds), JsonSerializer.Serialize(roles), string.Join(",", earlierToolNames));
    }

    private sealed class ModelCallObservation
    {
        public ResponseResult? Response { get; set; }
    }

    private async Task<CompletedRound> CompleteBufferedRoundAsync(
        AiCompletionClient client,
        List<ResponseItem> messages,
        CreateResponseOptions options,
        ModelCallObservation observation,
        CancellationToken cancellationToken, string purpose, IReadOnlyList<CurrentTurnImage>? currentImages)
    {
        SetInputItems(options, messages);
        options.StreamingEnabled = false;
        var response = currentImages is not { Count: > 0 }
            ? (await client.GetResponsesClient().CreateResponseAsync(options, cancellationToken)).Value
            : await StreamingImageRequest.CompleteAsync(client.GetResponsesClient(), options, currentImages, cancellationToken);
        observation.Response = response;
        return FinishRound(response, messages, options, "buffered", purpose);
    }

    private async Task<CompletedRound> CompleteStreamingRoundAsync(
        AiCompletionClient client,
        List<ResponseItem> messages,
        CreateResponseOptions options,
        ModelCallObservation observation,
        Func<AiStreamEvent, Task> streamSink,
        System.Diagnostics.Stopwatch stopwatch,
        CancellationToken cancellationToken, string purpose, IReadOnlyList<CurrentTurnImage>? currentImages)
    {
        SetInputItems(options, messages);
        options.StreamingEnabled = true;
        var firstTokenLogged = false;
        var contentEmitted = false;
        int? lastTextOutputIndex = null;
        ResponseResult? response = null;
        var completedItems = new SortedDictionary<int, ResponseItem>();
        var argumentMonitor = new FunctionArgumentMonitor();
        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await foreach (var update in StreamingImageRequest.ReadUpdatesAsync(client.GetResponsesClient(streaming: true), options, currentImages, streamCancellation.Token))
        {
            if (argumentMonitor.Observe(update, observation) is { } toolName)
            {
                streamCancellation.Cancel();
                if (logger.IsEnabled(LogLevel.Warning))
                    LogArgumentWhitespace(logger, argumentMonitor.ResponseId, toolName);
                if (contentEmitted) await streamSink(AiStreamEvent.Reset());
                return new CompletedRound(null, [], 0, 0, true, true, argumentMonitor.ResponseId,
                    observation.Response?.Usage?.InputTokenCount, "function_argument_whitespace");
            }
            switch (update)
            {
                case StreamingResponseOutputItemDoneUpdate done:
                    completedItems[done.OutputIndex] = done.Item;
                    break;
                case StreamingResponseOutputTextDeltaUpdate delta when !string.IsNullOrEmpty(delta.Delta):
                    if (!firstTokenLogged)
                    {
                        firstTokenLogged = true;
                        if (logger.IsEnabled(LogLevel.Debug))
                            LogFirstContentToken(logger, stopwatch.ElapsedMilliseconds);
                    }
                    if (lastTextOutputIndex is not null && lastTextOutputIndex != delta.OutputIndex)
                        await streamSink(AiStreamEvent.Delta("\n\n"));
                    lastTextOutputIndex = delta.OutputIndex;
                    contentEmitted = true;
                    await streamSink(AiStreamEvent.Delta(delta.Delta));
                    break;
                case StreamingResponseCompletedUpdate completed:
                    response = completed.Response;
                    break;
                case StreamingResponseIncompleteUpdate incomplete:
                    response = incomplete.Response;
                    break;
                case StreamingResponseFailedUpdate failed:
                    response = failed.Response;
                    break;
                case StreamingResponseErrorUpdate:
                    throw new InvalidOperationException("AI response stream reported an error.");
            }
        }

        if (response is null)
            throw new IOException("AI response stream ended before a terminal event.");

        for (var index = 0; index < response.OutputItems.Count; index++)
            completedItems[index] = response.OutputItems[index];
        response.OutputItems.Clear();
        foreach (var item in completedItems.Values) response.OutputItems.Add(item);
        observation.Response = response;
        return FinishRound(response, messages, options, "streaming", purpose, contentEmitted);
    }

    private sealed class FunctionArgumentMonitor
    {
        private readonly Dictionary<int, FunctionArgumentStream> _streams = [];
        public string ResponseId { get; private set; } = "unknown";

        public string? Observe(StreamingResponseUpdate update, ModelCallObservation observation)
        {
            switch (update)
            {
                case StreamingResponseCreatedUpdate created:
                    ResponseId = created.Response.Id;
                    observation.Response = created.Response;
                    break;
                case StreamingResponseOutputItemAddedUpdate { Item: FunctionCallResponseItem call } added:
                    _streams[added.OutputIndex] = new FunctionArgumentStream(call.FunctionName);
                    break;
                case StreamingResponseFunctionCallArgumentsDeltaUpdate arguments:
                    if (!_streams.TryGetValue(arguments.OutputIndex, out var stream))
                        _streams[arguments.OutputIndex] = stream = new FunctionArgumentStream("unknown");
                    if (stream.HasDegenerated(arguments.Delta.ToString())) return stream.ToolName;
                    break;
            }
            return null;
        }
    }

    private static void SetInputItems(CreateResponseOptions options, List<ResponseItem> messages)
    {
        options.InputItems.Clear();
        foreach (var message in messages)
            options.InputItems.Add(message);
    }

    private CompletedRound FinishRound(
        ResponseResult response,
        List<ResponseItem> messages,
        CreateResponseOptions options,
        string phase, string purpose,
        bool assistantTextStreamed = false)
    {
        LogChatUsage(response.Usage, phase);
        AiCompletionClient.EnsureSuccessful(response);

        var truncated = response.IncompleteStatusDetails?.Reason == ResponseIncompleteStatusReason.MaxOutputTokens;
        if (!truncated)
            foreach (var item in response.OutputItems)
                if (item is not ReasoningResponseItem || AiCompletionClient.IsReasoningModel(aiClient.ChatModel))
                    messages.Add(item);
        if (truncated && logger.IsEnabled(LogLevel.Warning))
            LogResponseTruncated(logger, purpose, response.Usage?.OutputTokenCount,
                response.Usage?.OutputTokenDetails?.ReasoningTokenCount, options.MaxOutputTokenCount,
                options.Model, JsonSerializer.Serialize(response.OutputItems.Select(item => new
                {
                    kind = item.Kind.ToString(),
                    characterLength = ModelReaderWriter.Write(item).ToString().Length
                })));

        var toolCalls = response.OutputItems.OfType<FunctionCallResponseItem>().ToList();
        if (response.Status == ResponseStatus.Incomplete && !truncated && toolCalls.Count > 0)
            throw new InvalidOperationException("AI returned incomplete tool calls.");

        var text = AiCompletionClient.GetAssistantOutputText(response);
        return new CompletedRound(text, toolCalls,
            GetReportedTokenCount(response.Usage), GetRequestBudgetTokenCount(response.Usage), truncated,
            response.Status == ResponseStatus.Incomplete && truncated && response.Usage?.OutputTokenCount is null or 0
                && !assistantTextStreamed && string.IsNullOrWhiteSpace(text), response.Id,
            response.Usage?.InputTokenCount, response.IncompleteStatusDetails?.Reason?.ToString() ?? "none");
    }

    private static List<AiToolCall> ToAiToolCalls(IReadOnlyList<FunctionCallResponseItem> toolCalls) =>
        [.. toolCalls.Select(call => new AiToolCall(call.FunctionName, call.CallId, ReadArguments(call.FunctionArguments.ToString())))];

    /// <summary>Arguments that are no JSON object come back as a string with the raw text, so the caller can ask the model for a correct call.</summary>
    private static JsonElement ReadArguments(string text)
    {
        try
        {
            using var arguments = JsonDocument.Parse(text);
            if (arguments.RootElement.ValueKind == JsonValueKind.Object) return arguments.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(text);
        }
        return JsonSerializer.SerializeToElement(text);
    }

    private sealed record CompletedRound(
        string? Text,
        IReadOnlyList<FunctionCallResponseItem> ToolCalls,
        int ReportedTokenCount,
        int RequestBudgetTokenCount,
        bool IsTruncated,
        bool RetryableIncomplete,
        string ResponseId,
        int? InputTokenCount,
        string IncompleteReason);

    /// <summary>Adds the tools in the order of their names, so the provider reads the same prefix from its cache.</summary>
    private static void AddTools(CreateResponseOptions options, IReadOnlyList<object> declarations)
    {
        var tools = new SortedDictionary<string, ResponseTool>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
        {
            var root = JsonSerializer.SerializeToElement(declaration, SerializeOptions);
            var name = root.GetProperty("name").GetString()!;
            tools.Add(name, ResponseTool.CreateFunctionTool(name,
                root.TryGetProperty("parameters", out var parameters) ? BinaryData.FromString(parameters.GetRawText()) : null,
                strictModeEnabled: false,
                functionDescription: root.TryGetProperty("description", out var description) ? description.GetString() : null));
        }
        foreach (var tool in tools.Values) options.Tools.Add(tool);
    }

    /// <summary>The names of the functions that the request declares.</summary>
    internal static HashSet<string> DeclaredToolNames(CreateResponseOptions options) =>
        options.Tools.OfType<FunctionTool>().Select(tool => tool.FunctionName).ToHashSet(StringComparer.Ordinal);

    private void LogChatUsage(ResponseTokenUsage? usage, string phase)
    {
        if (usage is null)
            return;

        if (logger.IsEnabled(LogLevel.Debug))
            LogAiTokenUsage(
                logger,
                phase,
                usage.InputTokenDetails?.CachedTokenCount ?? 0,
                usage.InputTokenCount,
                usage.OutputTokenCount,
                usage.TotalTokenCount);
    }

    private static int GetReportedTokenCount(ResponseTokenUsage? usage) =>
        usage is null ? 0 : usage.InputTokenCount + usage.OutputTokenCount;

    private int GetRequestBudgetTokenCount(ResponseTokenUsage? usage)
    {
        var total = GetReportedTokenCount(usage);
        if (usage is null || settings is null || !settings.Value.Pricing.TryGetValue(aiClient.ChatModel, out var price)
            || price.InputPerMillionUsd <= 0 || price.CachedInputPerMillionUsd < 0)
            return total;
        var cached = Math.Clamp(usage.InputTokenDetails?.CachedTokenCount ?? 0, 0, usage.InputTokenCount);
        var cachedRate = Math.Min(1m, price.CachedInputPerMillionUsd / price.InputPerMillionUsd);
        return total - (int)decimal.Floor(cached * (1m - cachedRate));
    }

    private async Task RecordChatUsageAsync(
        ResponseTokenUsage? usage,
        string phase,
        Guid? userId,
        AiCallTelemetry telemetry,
        CancellationToken cancellationToken, string purpose)
    {
        if (usage is null && !telemetry.IsCancelled)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                LogChatUsageMissing(logger, phase);
        }

        try
        {
            await usageRecorder.RecordAsync(
                purpose,
                aiClient.ChatModel,
                usage?.InputTokenDetails?.CachedTokenCount ?? 0,
                usage?.InputTokenCount ?? 0,
                usage?.OutputTokenCount ?? 0,
                usage?.TotalTokenCount ?? 0,
                cancellationToken,
                userId,
                telemetry,
                cacheWriteTokens: usage?.InputTokenDetails?.CacheWriteTokenCount ?? 0,
                    reasoningTokens: usage?.OutputTokenDetails?.ReasoningTokenCount ?? 0);
        }
        catch (Exception ex) when (telemetry.IsError || telemetry.IsCancelled || ex is not OperationCanceledException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                LogChatUsageRecordFailed(logger, aiClient.ChatModel, phase, ex);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Calling AI API with tools...")]
    private static partial void LogCallingAiWithTools(ILogger logger);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "AI API responded in {ElapsedMs}ms")]
    private static partial void LogAiApiResponded(ILogger logger, long elapsedMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "AI returned {Count} tool call(s): {Names}")]
    private static partial void LogAiReturnedToolCalls(ILogger logger, int count, string names);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "AI returned text response (length: {Length} chars)")]
    private static partial void LogAiReturnedTextResponse(ILogger logger, int length);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "Failed to deserialize AI function-calling response")]
    private static partial void LogAiDeserializationFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 6, Level = LogLevel.Error, Message = "AI API call failed")]
    private static partial void LogAiApiCallFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 7, Level = LogLevel.Debug, Message = "First content token after {ElapsedMs}ms")]
    private static partial void LogFirstContentToken(ILogger logger, long elapsedMs);

    [LoggerMessage(EventId = 8, Level = LogLevel.Warning, Message = "AI response truncated (max_output_tokens); Purpose={Purpose} OutputTokens={OutputTokens} ReasoningTokens={ReasoningTokens} MaxOutputTokens={MaxOutputTokens} Model={Model} OutputItems={OutputItems}")]
    private static partial void LogResponseTruncated(ILogger logger, string purpose, int? outputTokens, int? reasoningTokens,
        int? maxOutputTokens, string model, string outputItems);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "AI token usage ({Phase}): cached={CachedTokens}, prompt={PromptTokens}, completion={CompletionTokens}, total={TotalTokens}")]
    private static partial void LogAiTokenUsage(ILogger logger, string phase, int cachedTokens, int promptTokens, int completionTokens, int totalTokens);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "AI token usage was missing from the {Phase} chat response")]
    private static partial void LogChatUsageMissing(ILogger logger, string phase);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "Failed to record chat usage for {Model} ({Phase})")]
    private static partial void LogChatUsageRecordFailed(ILogger logger, string model, string phase, Exception ex);

    [LoggerMessage(EventId = 14, Level = LogLevel.Warning, Message = "AI round returned no assistant text or function calls. RoundIndex={RoundIndex} ResponseStatus={ResponseStatus} IncompleteReason={IncompleteReason} OutputItemKinds={OutputItemKinds} ContentPartKinds={ContentPartKinds} MessageRoles={MessageRoles} EarlierToolNames={EarlierToolNames}")]
    private static partial void LogAiEmptyRound(ILogger logger, int roundIndex, string responseStatus,
        string incompleteReason, string outputItemKinds, string contentPartKinds, string messageRoles, string earlierToolNames);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning, Message = "Retrying incomplete AI round once. ResponseId={ResponseId} InputTokens={InputTokens} IncompleteReason={IncompleteReason}")]
    private static partial void LogRetryIncomplete(ILogger logger, string responseId, int? inputTokens, string incompleteReason);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "AI function argument whitespace limit exceeded. ResponseId={ResponseId} ToolName={ToolName}")]
    private static partial void LogArgumentWhitespace(ILogger logger, string responseId, string toolName);
}
