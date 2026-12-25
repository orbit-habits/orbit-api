using FluentValidation;
using Orbit.Application.Habits.Queries;

namespace Orbit.Application.Habits.Validators;

public class GetAllHabitLogsQueryValidator : AbstractValidator<GetAllHabitLogsQuery>
{
    public GetAllHabitLogsQueryValidator()
    {
        SharedHabitRules.AddReadRangeRules(this, q => q.DateFrom, q => q.DateTo);
    }
}
