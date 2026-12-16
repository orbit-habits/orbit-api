using Orbit.Domain.Common;

namespace Orbit.Domain.Entities;

/// <summary>
/// Pure validation guards for <see cref="Goal"/> invariants shared by the create and update paths.
/// Returns the matching <see cref="DomainErrors"/> entry on the first violation (title, then target
/// value, then unit, then the length limits), or null when the core fields are valid.
/// </summary>
internal static class GoalInvariants
{
    public const int MaxTitleLength = 200;
    public const int MaxUnitLength = 50;
    public const int MaxDescriptionLength = 500;

    public static AppError? ValidateCoreFields(string title, decimal targetValue, string unit, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(title))
            return DomainErrors.TitleRequired;

        if (targetValue <= 0)
            return DomainErrors.TargetValueInvalid;

        if (string.IsNullOrWhiteSpace(unit))
            return DomainErrors.UnitRequired;

        if (title.Length > MaxTitleLength)
            return DomainErrors.GoalTitleTooLong;

        if (unit.Length > MaxUnitLength)
            return DomainErrors.GoalUnitTooLong;

        if (description is { Length: > MaxDescriptionLength })
            return DomainErrors.GoalDescriptionTooLong;

        return null;
    }
}
