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
    /// Registers the MediatR pipeline of the API: each handler, the three behaviors in production order and each
    /// validator. The unit of work and the two idempotency ports are substitutes. A registration that a test adds
    /// afterwards replaces them, and it replaces a handler.
    /// </summary>
    public static IServiceCollection AddRealMediator(this IServiceCollection services)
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
        services.TryAddSingleton(Substitute.For<IUnitOfWork>());
        services.TryAddSingleton(Substitute.For<IIdempotencyContext>());
        services.TryAddSingleton(Substitute.For<IIdempotencyStore>());
        return services;
    }

    /// <summary>Builds the pipeline and lets a test register the ports of the handlers that it dispatches.</summary>
    public static ServiceProvider Create(Action<IServiceCollection> ports)
    {
        var services = new ServiceCollection().AddRealMediator();
        ports(services);
        return services.BuildServiceProvider();
    }

    public static IMediator Of(ServiceProvider provider) => provider.GetRequiredService<IMediator>();
}
