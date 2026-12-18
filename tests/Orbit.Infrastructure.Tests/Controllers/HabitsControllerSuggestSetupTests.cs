using System.Linq.Expressions;
using System.Security.Claims;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class HabitsControllerSuggestSetupTests : IDisposable
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly IHabitSuggestionService _suggestions = Substitute.For<IHabitSuggestionService>();
    private readonly ServiceProvider _provider;
    private readonly HabitsController _controller;

    public HabitsControllerSuggestSetupTests()
    {
        var users = Substitute.For<IGenericRepository<User>>();
        users.FindOneTrackedAsync(
                Arg.Any<Expression<Func<User, bool>>>(),
                Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(User.Create("Alex", "alex@test.com").Value);
        var appConfig = Substitute.For<IAppConfigService>();
        appConfig.GetAsync(AppConfigKeys.ProAiMessagesPerWeek, AppConstants.DefaultProAiMessages, Arg.Any<CancellationToken>())
            .Returns(AppConstants.DefaultProAiMessages);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton(_suggestions);
        services.AddSingleton(users);
        services.AddSingleton(appConfig);
        services.AddSingleton(Substitute.For<IGenericRepository<Habit>>());
        services.AddSingleton(Substitute.For<IUnitOfWork>());
        services.AddSingleton(Substitute.For<IUserDateService>());
        services.AddSingleton(Substitute.For<IFeatureFlagService>());
        services.AddScoped<IPayGateService, PayGateService>();
        services.AddSingleton<IValidator<SuggestHabitSetupCommand>, SuggestHabitSetupCommandValidator>();
        services.AddMediatR(options =>
        {
            options.RegisterServicesFromAssemblyContaining<SuggestHabitSetupCommand>();
            options.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });
        _provider = services.BuildServiceProvider();

        _controller = new HabitsController(
            _provider.GetRequiredService<IMediator>(),
            NullLogger<HabitsController>.Instance,
            _provider.GetRequiredService<IUserDateService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "Test"))
                }
            }
        };
    }

    public void Dispose() => _provider.Dispose();

    [Fact]
    public async Task SuggestSetup_ScheduleStage_MakesTheShortModelCall()
    {
        _suggestions.SuggestScheduleAsync("Ler", "pt-BR", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new HabitSetupSuggestion(
                null, null, null, [], false, null, null, [], [], IsComplete: false)));

        var result = await _controller.SuggestSetup(new("Ler", "pt-BR", "schedule"), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<HabitSetupSuggestion>().Which.IsComplete.Should().BeFalse();
        await _suggestions.Received(1).SuggestScheduleAsync("Ler", "pt-BR", Arg.Any<CancellationToken>());
        await _suggestions.DidNotReceive()
            .SuggestSetupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SuggestSetup_UnknownStage_IsRefusedBeforeAnyModelCall()
    {
        var send = () => _controller.SuggestSetup(new("Ler", "pt-BR", "full"), CancellationToken.None);

        (await send.Should().ThrowAsync<ValidationException>())
            .Which.Errors.Should().ContainSingle(error => error.PropertyName == "Stage");
        _suggestions.ReceivedCalls().Should().BeEmpty();
    }
}
