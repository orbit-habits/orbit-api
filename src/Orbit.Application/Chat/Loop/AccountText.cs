using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace Orbit.Application.Chat.Loop;

/// <summary>One part of the account text. A block is one line, or an item with the lines of its sub-habits.</summary>
internal sealed record AccountSection(string Title, IReadOnlyList<string> Blocks);

/// <summary>One line about a change that the model prepared earlier, and if it still waits for the person.</summary>
internal sealed record PreparedChange(string Line, bool Waits);

/// <summary>The message that the model answers now: its conversation, its place there, and the places of the messages that the model reads before it.</summary>
internal sealed record AccountTalk(Guid ConversationId, int Order, IReadOnlySet<int> Earlier);

/// <summary>What the model reads about the account: the text that stays the same, what it was told before each earlier message, and what is new for this message.</summary>
internal sealed record AccountWords(string Text, IReadOnlyDictionary<int, string> Told, string News);

/// <summary>
/// Keeps the account text and the news of each message, so a conversation only grows at its end. The provider bills the
/// words that it read before at 5% of the price, and each word after a change at the full price.
/// WHY: https://developers.openai.com/api/docs/guides/prompt-caching
/// </summary>
internal static class AccountText
{
    private const int NameCharacters = 80, FullChangeCharacters = 3000, ShortChangeCharacters = 200;
    private static readonly TimeSpan ProviderLifetime = TimeSpan.FromMinutes(30);

    /// <summary>The account as the model knew it after one message, with the text that told it.</summary>
    private sealed record Page(int Order, IReadOnlyList<AccountSection> Account, IReadOnlyList<PreparedChange> Prepared, string Text);

    private sealed record Conversation(IReadOnlyList<AccountSection> Start, IReadOnlyList<Page> Pages);

    /// <param name="prepared">The changes that the model prepared earlier in this conversation, each with its outcome.</param>
    /// <param name="notes">What is true for this message only, such as the time.</param>
    public static AccountWords Write(Guid userId, AccountTalk? talk, IReadOnlyList<AccountSection> account, IReadOnlyList<PreparedChange> prepared,
        IReadOnlyList<string> notes, IMemoryCache? cache)
    {
        if (cache is null) return new(Join(account), new Dictionary<int, string>(), Together(null, prepared, notes));
        string startKey = $"account-text:{userId}", talkKey = $"account-talk:{userId}:{talk?.ConversationId}";
        var known = Known(talk, talk is null ? null : cache.Get<Conversation>(talkKey), cache.Get<IReadOnlyList<AccountSection>>(startKey));
        var last = known?.Pages.LastOrDefault();
        var news = string.Empty;
        if (known is not null)
        {
            var changes = Changes(last?.Account ?? known.Start, account);
            news = Together(changes, [.. prepared.Except(last?.Prepared ?? [])], notes);
            if (changes is null || known.Pages.Sum(page => page.Text.Length) + changes.Length >= Join(account).Length) known = null;
        }
        if (known is null)
        {
            known = new(account, []);
            news = Together(null, prepared, notes);
        }
        var options = new MemoryCacheEntryOptions { SlidingExpiration = ProviderLifetime };
        cache.Set(startKey, known.Start, options);
        if (talk is not null) cache.Set(talkKey, known with { Pages = [.. known.Pages, new(talk.Order, account, prepared, news)] }, options);
        return new(Join(known.Start), known.Pages.ToDictionary(page => page.Order, page => page.Text), news);
    }

    /// <summary>What the model still reads. A message that left the conversation took its news with it, so the account starts again.</summary>
    private static Conversation? Known(AccountTalk? talk, Conversation? stored, IReadOnlyList<AccountSection>? start)
    {
        if (talk is null || stored is null) return start is null ? null : new(start, []);
        var pages = stored.Pages.Where(page => page.Order < talk.Order).ToArray();
        return pages.All(page => talk.Earlier.Contains(page.Order)) ? stored with { Pages = pages } : null;
    }

    private static string Together(string? changes, IReadOnlyList<PreparedChange> prepared, IReadOnlyList<string> notes)
    {
        string? list = prepared.Count == 0 ? null
            : "The changes that you prepared earlier in this conversation, with their outcome now, from the oldest to the newest:\n" + string.Join("\n", Shorten(prepared));
        return string.Join("\n\n", new[] { changes, list }.Concat(notes).Where(text => !string.IsNullOrEmpty(text)));
    }

    /// <summary>The newest changes and the ones that wait come in full. An older one comes short: the account text already holds its result.</summary>
    private static IEnumerable<string> Shorten(IReadOnlyList<PreparedChange> prepared)
    {
        var length = 0;
        return prepared.Reverse().Select((change, place) =>
        {
            length += change.Line.Length;
            return place == 0 || change.Waits || length <= FullChangeCharacters || change.Line.Length <= ShortChangeCharacters
                ? change.Line : change.Line[..ShortChangeCharacters] + "...";
        }).ToArray().Reverse();
    }

    public static string Join(IEnumerable<AccountSection> sections) => string.Join("\n\n",
        sections.Select(section => section.Title + "\n" + string.Join("\n", section.Blocks)));

    /// <summary>The changes in words, empty when nothing changed, or null when a list of changes cannot say it, such as a new order.</summary>
    internal static string? Changes(IReadOnlyList<AccountSection> before, IReadOnlyList<AccountSection> now)
    {
        if (!before.Select(section => section.Title).SequenceEqual(now.Select(section => section.Title), StringComparer.Ordinal)) return null;
        var output = new StringBuilder();
        for (var index = 0; index < now.Count; index++)
        {
            string[] old = [.. before[index].Blocks.Select(Name)], names = [.. now[index].Blocks.Select(Name)];
            if (old.Distinct().Count() != old.Length || names.Distinct().Count() != names.Length) return null;
            if (!old.Intersect(names).SequenceEqual(names.Intersect(old))) return null;
            var changed = now[index].Blocks.Except(before[index].Blocks).ToArray();
            var gone = before[index].Blocks.Where(block => !names.Contains(Name(block))).Select(Title).ToArray();
            if (changed.Length == 0 && gone.Length == 0) continue;
            output.Append("\n\n").Append(now[index].Title.Split([',', '.'], 2)[0]);
            if (gone.Length > 0) output.Append("\nNo longer here: ").AppendJoin(", ", gone);
            var older = before[index].Blocks.ToDictionary(Name, StringComparer.Ordinal);
            foreach (var block in changed) output.Append('\n').Append(older.TryGetValue(Name(block), out var was) ? NewLines(was, block) : block);
        }
        return output.Length == 0 ? string.Empty
            : "# What changed in the account\nA line here replaces the older line with the same ID or the same first words. An item shows only its sub-habits that changed: the others stay as they were." + output;
    }

    /// <summary>The first line of an item and each line under it that is new or different. An item that lost a line or has a new order comes whole.</summary>
    private static string NewLines(string was, string block)
    {
        string[] old = was.Split('\n'), lines = block.Split('\n'), names = [.. lines.Select(line => Name(line.TrimStart()))];
        string[] oldNames = [.. old.Select(line => Name(line.TrimStart()))];
        return names.Distinct().Count() == names.Length && names.Intersect(oldNames).SequenceEqual(oldNames)
            ? string.Join('\n', lines.Where((line, place) => place == 0 || !old.Contains(line))) : block;
    }

    /// <summary>What names a block: the ID of its item, or the words before the first colon.</summary>
    private static string Name(string block) => block.StartsWith('[') && block.IndexOf(']', StringComparison.Ordinal) is > 0 and var end
        ? block[..(end + 1)] : block.Split(':', 2)[0];

    /// <summary>The name of a block that is gone, with the words that a person knows it by.</summary>
    private static string Title(string block) => block.StartsWith('[') ? AccountPicture.Line(block.Split(['|', '\n'], 2)[0], NameCharacters) : Name(block);
}
