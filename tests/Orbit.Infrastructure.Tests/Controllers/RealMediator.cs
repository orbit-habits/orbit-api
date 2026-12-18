using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

internal static class RealMediator
{
    /// <summary>
    /// Builds the MediatR pipeline of the API: each handler, the three behaviors in production order and each
    /// validator. A test registers the ports of the handlers that it dispatches in <paramref name="ports"/>. The
    /// unit of work and the two idempotency ports fall back to substitutes when the test registers none.
    /// </summary>
    public static ServiceProvider Create(Action<IServiceCollection> ports)
    {
        var services = new ServiceCollection();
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
        ports(services);
        services.TryAddSingleton(Substitute.For<IUnitOfWork>());
        services.TryAddSingleton(Substitute.For<IIdempotencyContext>());
        services.TryAddSingleton(Substitute.For<IIdempotencyStore>());
        return services.BuildServiceProvider();
    }

    public static IMediator Of(ServiceProvider provider) => provider.GetRequiredService<IMediator>();
}
