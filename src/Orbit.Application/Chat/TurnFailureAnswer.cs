using System.Globalization;
using Orbit.Application.Common;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat;

/// <summary>
/// What the person reads when a turn holds nothing: what they must change, or that the fault is ours. The same message
/// gives the same result, so no answer asks the person to send it again.
/// </summary>
internal static class TurnFailureAnswer
{
    /// <summary>The limits that only the person can settle, each with the values that its copy takes.</summary>
    private static readonly Dictionary<string, object?[]> PersonLimits = new(StringComparer.Ordinal)
    {
        [DomainErrors.EndTimeBeforeStartTime.Code] = [],
        [DomainErrors.EndDateBeforeStartDate.Code] = [],
        [DomainErrors.IntervalWeeksInvalid.Code] = [],
        [DomainErrors.ChecklistItemTooLong.Code] = [],
        [DomainErrors.ChecklistFull.Code] = [],
        [DomainErrors.MaxScheduledReminders.Code] = [DomainConstants.MaxScheduledReminders],
        [DomainErrors.MaxReminderTimes.Code] = [DomainConstants.MaxReminderTimes],
        [DomainErrors.ReminderTimeOutOfRange.Code] = [DomainConstants.MaxReminderMinutesBefore],
        [ErrorCodes.MaxTagsPerHabit] = [AppConstants.MaxTagsPerHabit],
        [ValidationErrorCodes.ChecklistItemLength] = [],
        [ValidationErrorCodes.ChecklistItemLimit] = [],
        [ValidationErrorCodes.ScheduledReminderLimit] = [],
        [ValidationErrorCodes.ReminderTimeLimit] = [],
        [ValidationErrorCodes.HabitTagLimit] = []
    };

    /// <summary>The codes of <see cref="PersonLimits"/>.</summary>
    internal static IReadOnlyCollection<string> PersonCodes => PersonLimits.Keys;

    /// <summary>
    /// The answer of a turn that holds nothing. It says what to change when every failure is a limit that the person
    /// must settle. Otherwise it says that the fault is ours, except when the model's change lists were refused
    /// (<paramref name="refusedByRules"/>): a refused call is no fault of the server, so the answer is the one question that
    /// moves the request on.
    /// </summary>
    internal static string Answer(IReadOnlyCollection<string?> codes, bool keepsEarlier, bool isPortuguese, bool refusedByRules = false)
    {
        var changes = codes.Select(code => code is not null && PersonLimits.TryGetValue(code, out var values)
            && ErrorCopy.TryResolve(code, isPortuguese, values, out var copy) ? EndSentence(copy) : null).Distinct().ToArray();
        var suffix = keepsEarlier ? "EarlierKept" : string.Empty;
        if (IsRefusedSelection(codes))
            return ErrorCopy.Resolve("chat.answer.refusedSelection" + suffix, isPortuguese);
        return changes.Length > 0 && changes.All(change => change is not null)
            ? string.Format(CultureInfo.InvariantCulture, ErrorCopy.Resolve("chat.answer.changeNeeded" + suffix, isPortuguese),
                string.Join(' ', changes))
            : ErrorCopy.Resolve((refusedByRules ? "chat.answer.askWhichChange" : "chat.answer.serverError") + suffix, isPortuguese);
    }

    /// <summary>
    /// The lists of the model named no record, so the call was refused and the server did not fail. Only a refusal for the
    /// missing record, with at most the missing action that comes with it, is this case.
    /// </summary>
    private static bool IsRefusedSelection(IReadOnlyCollection<string?> codes) =>
        codes.Contains(ChangeListCompiler.NoRecordSelected)
        && codes.All(code => code is ChangeListCompiler.NoRecordSelected or ChangeListCompiler.ActionMissing);

    /// <summary>The copy as a sentence: some validation copy has no final period, and the answer goes on after it.</summary>
    private static string EndSentence(string copy) => copy.EndsWith('.') || copy.EndsWith('!') || copy.EndsWith('?') ? copy : copy + ".";
}
