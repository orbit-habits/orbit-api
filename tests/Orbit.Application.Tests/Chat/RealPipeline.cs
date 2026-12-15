using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Application.Habits.Validators;

namespace Orbit.Application.Tests.Chat;

internal static class RealPipeline
{
    /// <summary>
    /// The MediatR handlers, behaviors and validators of the API. The two idempotency ports are substitutes, and
    /// the caller registers <c>IUnitOfWork</c> and the ports of the handlers that it dispatches.
    /// </summary>
    public static IServiceCollection AddRealPipeline(this IServiceCollection services)
    {
        services.AddLogging();
        services.AddMemoryCache();
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<CreateHabitCommandValidator>();
            configuration.AddOpenBehavior(typeof(ConcurrencyRetryBehavior<,>));
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            configuration.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
        });
        services.AddValidatorsFromAssemblyContaining<CreateHabitCommandValidator>();
        return services.AddSingleton(Substitute.For<IIdempotencyContext>())
            .AddSingleton(Substitute.For<IIdempotencyStore>());
    }
}
