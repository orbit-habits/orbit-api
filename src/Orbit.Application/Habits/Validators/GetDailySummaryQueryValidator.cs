using FluentValidation;
using Orbit.Application.Habits.Queries;

namespace Orbit.Application.Habits.Validators;

public class GetDailySummaryQueryValidator : AbstractValidator<GetDailySummaryQuery>
{
    public GetDailySummaryQueryValidator()
    {
        SharedHabitRules.AddReadRangeRules(this, q => q.DateFrom, q => q.DateTo);
    }
}
