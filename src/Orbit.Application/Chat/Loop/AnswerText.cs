using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orbit.Application.Chat.Loop;

/// <summary>One piece of an answer in its order: words, or the JSON of one block. A block that nobody can read has neither.</summary>
internal sealed record AnswerPiece(string? Words, JsonElement? Block);

/// <summary>Splits the answer of the model into words and blocks. A block is a fenced code block that holds a JSON object with a <c>block</c> field.</summary>
internal static partial class AnswerText
{
    public static IReadOnlyList<AnswerPiece> Split(string answer)
    {
        var pieces = new List<AnswerPiece>();
        var from = 0;
        foreach (Match fence in Fence().Matches(answer))
        {
            var block = ReadBlock(fence.Groups["body"].Value);
            if (block is null && !fence.Groups["ours"].Success) continue;
            AddWords(answer[from..fence.Index]);
            pieces.Add(new(null, block));
            from = fence.Index + fence.Length;
        }
        AddWords(answer[from..]);
        return pieces;

        void AddWords(string words)
        {
            if (!string.IsNullOrWhiteSpace(words)) pieces.Add(new(words.Trim(), null));
        }
    }

    private static JsonElement? ReadBlock(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowTrailingCommas = true });
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("block", out _)
                ? json.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex("^[ \\t]*```[ \\t]*(?:(?<ours>" + LoopInstructions.BlockFence + "\\b)(?<body>.*?)|[a-z]*[ \\t]*\\r?\\n(?<body>\\s*\\{.*?))(?:^[ \\t]*```[ \\t]*$|\\z)", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex Fence();
}

/// <summary>
/// Sends the words of the answer while the model writes them, and each block when its text is complete. When the model
/// starts a round again, the person sees the earlier rounds one time and nothing of the round that stopped.
/// </summary>
internal sealed class AnswerStream(Func<string, Task> send, Func<JsonElement, Task>? sendBlock = null, Func<Task>? clear = null)
{
    private const string Mark = "```" + LoopInstructions.BlockFence;
    private readonly StringBuilder _held = new();
    private readonly List<Func<Task>> _sent = [];
    private int _sentBeforeRound;
    private bool _startedBeforeRound;
    private bool _inBlock;

    public bool Started { get; private set; }

    public async Task WriteAsync(string text)
    {
        _held.Append(text);
        while (_held.Length > 0)
        {
            var held = _held.ToString();
            if (_inBlock)
            {
                var end = held.IndexOf("\n```", Mark.Length, StringComparison.Ordinal);
                if (end < 0) return;
                _held.Remove(0, end + 4);
                _inBlock = false;
                if (sendBlock is not null && AnswerText.Split(held[..(end + 4)]) is [{ Block: { } block }]) await ShowAsync(() => sendBlock(block));
                continue;
            }
            var start = held.IndexOf(Mark, StringComparison.Ordinal);
            var ready = start >= 0 ? start : held.Length - PartOfMark(held);
            if (ready > 0) await SendAsync(held[..ready]);
            _held.Remove(0, ready);
            if (start < 0) return;
            _inBlock = held.Length - start >= Mark.Length;
        }
    }

    /// <summary>Ends the words of one round. The next round starts a new paragraph.</summary>
    public async Task EndRoundAsync()
    {
        if (!_inBlock && _held.Length > 0) await SendAsync(_held.ToString());
        _held.Clear();
        _inBlock = false;
        if (Started) await ShowAsync(() => send("\n\n"));
        (_sentBeforeRound, _startedBeforeRound) = (_sent.Count, Started);
    }

    /// <summary>Takes back what this round showed, because the model starts the round again.</summary>
    public async Task RestartRoundAsync()
    {
        _held.Clear();
        _inBlock = false;
        if (clear is null || _sent.Count == _sentBeforeRound) return;
        _sent.RemoveRange(_sentBeforeRound, _sent.Count - _sentBeforeRound);
        Started = _startedBeforeRound;
        await clear();
        foreach (var show in _sent) await show();
    }

    private Task ShowAsync(Func<Task> show)
    {
        _sent.Add(show);
        return show();
    }

    private Task SendAsync(string text)
    {
        if (!string.IsNullOrWhiteSpace(text)) Started = true;
        return ShowAsync(() => send(text));
    }

    private static int PartOfMark(string text)
    {
        for (var length = Math.Min(Mark.Length - 1, text.Length); length > 0; length--)
            if (text.EndsWith(Mark[..length], StringComparison.Ordinal)) return length;
        return 0;
    }
}
