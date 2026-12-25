using Orbit.Domain.Common;

namespace Orbit.Infrastructure.AI;

public sealed class AiBudgetExceededException() : Exception(Error.Message)
{
    public static AppError Error { get; } = new("AI_DAILY_BUDGET_EXCEEDED", "You reached the AI limit of your plan. It renews with your plan.");
}
