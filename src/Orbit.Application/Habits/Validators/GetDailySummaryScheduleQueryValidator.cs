using FluentValidation;
using Orbit.Application.Habits.Queries;

namespace Orbit.Application.Habits.Validators;

public sealed class GetDailySummaryScheduleQueryValidator : AbstractValidator<GetDailySummaryScheduleQuery>
{
    public GetDailySummaryScheduleQueryValidator()
    {
        RuleFor(q => q.UserId).NotEmpty();
        SharedHabitRules.AddReadRangeRules(this, q => q.DateFrom, q => q.DateTo);
        RuleFor(q => q.Habits).Must((q, habits) => habits.All(h => h.UserId == q.UserId));
    }
}
