using Orbit.Application.Habits.Services;

namespace Orbit.Application.Chat;

/// <summary>
/// Near-word lookup of habit titles for a search the strict prefix match of <see cref="HabitNameMatcher.Matches"/>
/// does not find. A search word is near a title word when a typo of one or two letters separates them, or when both
/// belong to one concept group, so "hidratação" finds "Beber água". The group words are folded as
/// <see cref="HabitNameMatcher.Normalize"/> folds text; a word with a trailing "*" is a prefix, any other word is whole.
/// </summary>
public static class HabitNearWords
{
    private static readonly string[][] Concepts =
    [
        ["hidrat*", "hydrat*", "agua", "water", "beb*", "drink*", "copo*", "glass*", "litro*", "liter*"],
        ["exerc*", "treino*", "treinar", "academia", "gym", "workout*", "malhar", "muscul*", "train*", "fitness", "musculacao"],
        ["corr*", "run*", "jog*", "cooper"],
        ["caminh*", "walk*", "passeio", "passos", "steps"],
        ["ler", "leitura", "livro*", "book*", "read*", "leia"],
        ["medit*", "mindful*", "respir*", "breath*", "relax*"],
        ["dorm*", "sono", "sleep*", "deitar", "bedtime"],
        ["estud*", "study*", "curso*", "course*", "aprend*", "learn*", "licao", "lesson*"],
        ["aliment*", "comer", "comida", "dieta", "diet", "refeic*", "meal*", "eat*", "food", "lanche*", "snack*"],
        ["remedio*", "medic*", "vitamin*", "suplement*", "supplement*", "pilula*", "pill*"],
        ["dente*", "dental", "escov*", "teeth", "tooth", "brush*", "floss", "fio"],
        ["diario", "journal*", "escrev*", "writ*", "gratidao", "gratitude"],
        ["along*", "stretch*", "mobilidade", "mobility", "yoga"],
        ["limp*", "clean*", "arrum*", "organiz*", "tidy", "faxina", "lavar", "wash*"]
    ];

    public static bool Matches(string title, string search)
    {
        var searchWords = HabitNameMatcher.Normalize(search).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (searchWords.Length == 0)
            return false;
        var titleWords = HabitNameMatcher.Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return searchWords.All(word => titleWords.Any(candidate => Near(word, candidate)));
    }

    private static bool Near(string searchWord, string titleWord) =>
        titleWord.StartsWith(searchWord, StringComparison.Ordinal)
        || SameConcept(searchWord, titleWord)
        || Typo(searchWord, titleWord);

    private static bool Typo(string searchWord, string titleWord)
    {
        if (searchWord.Length < 5)
            return false;
        var allowed = searchWord.Length >= 8 ? 2 : 1;
        return Math.Abs(searchWord.Length - titleWord.Length) <= allowed
            && FuzzyMatcher.LevenshteinDistance(searchWord, titleWord) <= allowed;
    }

    private static bool SameConcept(string searchWord, string titleWord) =>
        Concepts.Any(group => group.Any(entry => Belongs(searchWord, entry)) && group.Any(entry => Belongs(titleWord, entry)));

    private static bool Belongs(string word, string entry) => entry.EndsWith('*')
        ? word.StartsWith(entry[..^1], StringComparison.Ordinal)
        : word == entry;
}
