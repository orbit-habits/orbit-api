#pragma warning disable OPENAI001

using System.ClientModel.Primitives;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.Extensions.Configuration;
using Orbit.Domain.Enums;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.Tokenizers;
using OpenAI.Responses;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.AI;

public partial class AiInputBudgetTests
{
    private static readonly JsonSerializerOptions TokenJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly TiktokenTokenizer CacheTokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");

    [Fact]
    public async Task CacheRequests_KeepFullStaticPrefixAcrossUsersMessagesAndRounds()
    {
        var bodies = new List<string>();
        foreach (var language in new[] { "en", "pt-BR" })
        {
            var user = User.Create("Cache person", $"cache-{language}@example.com").Value;
            user.SetLanguage(language);
            bodies.AddRange(await LoopBodiesAsync(user, "Create a habit to stretch.", CreateCall, ResponsesTestData.Text("Ready for your review.")));
            bodies.AddRange(await LoopBodiesAsync(user, "Show my progress", ResponsesTestData.Text("Here it is.")));
        }

        bodies.Should().HaveCount(6);
        bodies.Select(StaticPrefix).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task CacheRequests_ToolLoopOnlyAppendsInput()
    {
        var user = User.Create("Cache person", "cache@example.com").Value;

        var loop = await LoopBodiesAsync(user, "Create a habit to stretch.", CreateCall, CreateCall, ResponsesTestData.Text("Ready for your review."));

        loop.Should().HaveCount(3);
        for (var index = 1; index < loop.Count; index++)
        {
            var previous = InputItems(loop[index - 1]);
            var current = InputItems(loop[index]);
            current.Length.Should().BeGreaterThan(previous.Length);
            current.Take(previous.Length).Should().Equal(previous);
        }
    }

    [Fact]
    public async Task CacheRequests_HistoryGrowsAfterTheSamePrefix()
    {
        var user = User.Create("History person", "history@example.com").Value;
        ChatHistoryMessage[] history = [new("user", "Show my progress"), new("assistant", "Here is your progress.")];
        var transport = new SequenceHandler(ResponsesTestData.Text("Done"));
        var handler = BuildHandler(BuildService(transport), RegisteredTools(), user, [], new DateOnly(2026, 1, 1));
        await handler.Handle(new(user.Id, "And my goals?", History: [.. history]), default);
        await handler.Handle(new(user.Id, "Thanks", History: [.. history, new("user", "And my goals?"), new("assistant", "Here are your goals.")]), default);

        var first = InputItems(transport.Bodies[0]);
        var next = InputItems(transport.Bodies[1]);
        next[..4].Should().Equal(first[..4]);
        next[4].Should().Contain("And my goals?");
        next[5].Should().Contain("Here are your goals.").And.Contain("\"role\":\"assistant\"");
    }

    [Fact]
    public async Task CacheRequests_TheNextMessageRepeatsTheWholeEarlierRequest()
    {
        var transport = new SequenceHandler(ResponsesTestData.Text("Done"));
        var service = BuildService(transport);

        await service.SendWithToolsAsync(new("I went for a run", "system", []) { AccountContext = "The account", DynamicContext = "It is 9:00." });
        await service.SendWithToolsAsync(new("And the plants?", "system", [],
            History: [new("user", "I went for a run") { Order = 1, News = "It is 9:00." }, new("assistant", "Saved.") { Order = 1 }])
        { AccountContext = "The account", DynamicContext = "Changed: Run is done. It is 9:05." });

        var first = InputItems(transport.Bodies[0]).Select(Words).ToArray();
        var next = InputItems(transport.Bodies[1]).Select(Words).ToArray();
        next.Take(first.Length).Should().Equal(first);
        next.Skip(first.Length).Should().Equal("assistant: Saved.", "system: Changed: Run is done. It is 9:05.", "user: And the plants?");
    }

    private static string CreateCall
    {
        get
        {
            var response = ResponsesTestData.Response();
            response.OutputItems.Add(ResponseItem.CreateFunctionCallItem("create", "bulk_create_habits", BinaryData.FromString("""{"habits":[{"title":"Stretch"}]}""")));
            return ModelReaderWriter.Write(response).ToString();
        }
    }

    /// <summary>The body of each request that one chat turn sends to the provider.</summary>
    private static async Task<List<string>> LoopBodiesAsync(User user, string message, params string[] responses)
    {
        var transport = new SequenceHandler(responses);
        var habits = new[] { "Stretch", "Read" }.Select(title =>
            Habit.Create(new(HabitSchedule.Recurring, user.Id, title, FrequencyUnit.Day, 1, new DateOnly(2026, 1, 1))).Value).ToArray();
        var handler = BuildHandler(BuildService(transport), RegisteredTools(), user, habits, new DateOnly(2026, 1, 1));
        (await handler.Handle(new(user.Id, message), default)).IsSuccess.Should().BeTrue();
        return transport.Bodies;
    }

    private static string[] InputItems(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("input").EnumerateArray().Select(item => item.GetRawText()).ToArray();
    }

    /// <summary>What the model reads of one item. The mark of a kept text is not a word.</summary>
    private static string Words(string item)
    {
        using var document = JsonDocument.Parse(item);
        var content = document.RootElement.GetProperty("content");
        var text = content.ValueKind == JsonValueKind.String ? content.GetString()
            : string.Concat(content.EnumerateArray().Select(part => part.GetProperty("text").GetString()));
        return $"{document.RootElement.GetProperty("role").GetString()}: {text}";
    }

    private static string StaticPrefix(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("tools").GetRawText() + InputItems(body)[0];
    }

    private static string Canonical(JsonElement value) => JsonSerializer.Serialize(value, TokenJson);

    private static string ModelInput(string body)
    {
        using var document = JsonDocument.Parse(body);
        return Canonical(document.RootElement.GetProperty("tools")) + string.Concat(document.RootElement.GetProperty("input").EnumerateArray().Select(Canonical));
    }

    private static IReadOnlyList<(string Prefix, bool Explicit)> LookupPrefixes(string body)
    {
        using var document = JsonDocument.Parse(body);
        var prefix = new StringBuilder(Canonical(document.RootElement.GetProperty("tools")));
        var prefixes = new List<(string, bool)>();
        foreach (var item in document.RootElement.GetProperty("input").EnumerateArray())
        {
            prefix.Append(Canonical(item));
            var explicitBoundary = item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                && content.EnumerateArray().Any(part => part.TryGetProperty("prompt_cache_breakpoint", out _));
            var eligible = item.TryGetProperty("role", out var role) && role.GetString() == "user"
                || item.TryGetProperty("type", out var type) && type.GetString() == "function_call_output";
            if (explicitBoundary || eligible) prefixes.Add((prefix.ToString(), explicitBoundary));
        }
        return prefixes;
    }

    private static IEnumerable<string> WrittenPrefixes(string body)
    {
        var prefixes = LookupPrefixes(body);
        return prefixes.Where((prefix, index) => prefix.Explicit || index == prefixes.Count - 1).Select(prefix => prefix.Prefix);
    }

    private static int CachedPrefixTokens(IReadOnlyCollection<string> written, string body) => LookupPrefixes(body)
        .Where(candidate => written.Contains(candidate.Prefix, StringComparer.Ordinal))
        .Select(candidate => Count(candidate.Prefix)).DefaultIfEmpty().Max();

    private static int Count(string value) => CacheTokenizer.CountTokens(value);
}
