using System.Net.Sockets;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orbit.Api.Middleware;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Middleware;

public class RequestLanguageResolverTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static DefaultHttpContext SignedInContext(string? acceptLanguage = null, CancellationToken aborted = default)
    {
        var context = new DefaultHttpContext
        {
            TraceIdentifier = "req-lang-test",
            RequestAborted = aborted,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "Test"))
        };
        if (acceptLanguage is not null)
            context.Request.Headers.AcceptLanguage = acceptLanguage;
        return context;
    }

    private static IGenericRepository<User> ThrowingRepository(Exception exception)
    {
        var repository = Substitute.For<IGenericRepository<User>>();
        repository.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).ThrowsAsync(exception);
        return repository;
    }

    private static RetryLimitExceededException RetryLimitTimeout() =>
        new("Maximum retries exceeded.", new NpgsqlException("Failed to connect", new TimeoutException("Timeout during connection attempt")));

    private static RequestLanguageResolver CreateResolver(IGenericRepository<User> repository, ILogger<RequestLanguageResolver>? logger = null) =>
        new(repository, logger ?? NullLogger<RequestLanguageResolver>.Instance);

    [Fact]
    public async Task TransientRetryLimitExceeded_WithPortugueseAcceptLanguage_ReturnsTrueAndLogsWarningOncePerRequest()
    {
        var failure = RetryLimitTimeout();
        var logger = new RecordingLogger<RequestLanguageResolver>();
        var resolver = CreateResolver(ThrowingRepository(failure), logger);
        var context = SignedInContext("pt-BR");

        (await resolver.IsPortugueseAsync(context, CancellationToken.None)).Should().BeTrue();
        (await resolver.IsPortugueseAsync(context, CancellationToken.None)).Should().BeTrue();

        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().BeSameAs(failure);
        entry.Message.Should().Contain(UserId.ToString()).And.Contain("req-lang-test");
    }

    [Fact]
    public async Task TransientRetryLimitExceeded_WithMissingAcceptLanguage_ReturnsFalse()
    {
        var failure = new RetryLimitExceededException("Maximum retries exceeded.", new NpgsqlException("Failed to connect", new SocketException()));
        var isPortuguese = await CreateResolver(ThrowingRepository(failure)).IsPortugueseAsync(SignedInContext(), CancellationToken.None);

        isPortuguese.Should().BeFalse();
    }

    [Theory]
    [InlineData("pt-BR", true)]
    [InlineData("en-US", false)]
    public async Task TransientNpgsqlTimeout_FallsBackToAcceptLanguage(string acceptLanguage, bool expected)
    {
        var failure = new NpgsqlException("Failed to connect", new TimeoutException("Timeout during connection attempt"));
        failure.IsTransient.Should().BeTrue();
        var logger = new RecordingLogger<RequestLanguageResolver>();

        var isPortuguese = await CreateResolver(ThrowingRepository(failure), logger)
            .IsPortugueseAsync(SignedInContext(acceptLanguage), CancellationToken.None);

        isPortuguese.Should().Be(expected);
        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task CancelledRequest_OperationCanceledExceptionPropagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var act = async () => await CreateResolver(ThrowingRepository(new OperationCanceledException(cts.Token)))
            .IsPortugueseAsync(SignedInContext("pt-BR", cts.Token), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task CancelledToken_WithTransientDatabaseException_StillPropagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var act = async () => await CreateResolver(ThrowingRepository(RetryLimitTimeout()))
            .IsPortugueseAsync(SignedInContext("pt-BR", cts.Token), cts.Token);

        await act.Should().ThrowAsync<RetryLimitExceededException>();
    }

    [Fact]
    public async Task NonTransientInvalidOperationException_Propagates()
    {
        var act = async () => await CreateResolver(ThrowingRepository(new InvalidOperationException("Unexpected failure")))
            .IsPortugueseAsync(SignedInContext("pt-BR"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task NonTransientNpgsqlException_Propagates()
    {
        var failure = new NpgsqlException("Password authentication failed");
        failure.IsTransient.Should().BeFalse();
        var act = async () => await CreateResolver(ThrowingRepository(failure))
            .IsPortugueseAsync(SignedInContext("pt-BR"), CancellationToken.None);

        await act.Should().ThrowAsync<NpgsqlException>();
    }

    [Fact]
    public async Task PreferredChatLocale_WinsWithoutReadingDatabase()
    {
        var repository = ThrowingRepository(new InvalidOperationException("Should not query"));
        var context = SignedInContext("en-US");
        ChatErrorLocalization.SetLocale(context, new AgentClientContext(Locale: "pt-BR"));

        (await CreateResolver(repository).IsPortugueseAsync(context, CancellationToken.None)).Should().BeTrue();
        await repository.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StoredProfileLanguage_StillWinsOverAcceptLanguage()
    {
        var user = User.Create("Reader", "reader@orbit.test").Value;
        user.SetLanguage("pt-BR");
        var repository = Substitute.For<IGenericRepository<User>>();
        repository.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(user);

        (await CreateResolver(repository).IsPortugueseAsync(SignedInContext("en-US"), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task ChatErrorLocalization_TransientStoredLanguageFailure_KeepsStatusAndCodeWithHeaderLanguage()
    {
        var context = SignedInContext("pt-BR");
        using var services = new ServiceCollection()
            .AddSingleton<IRequestLanguageResolver>(CreateResolver(ThrowingRepository(RetryLimitTimeout())))
            .BuildServiceProvider();
        context.RequestServices = services;

        var streamEvent = await ChatErrorLocalization.FailureAsync(
            context, StatusCodes.Status404NotFound, ConversationErrors.NotFoundCode, ConversationErrors.NotFound.Message);

        streamEvent.Status.Should().Be(StatusCodes.Status404NotFound);
        streamEvent.Code.Should().Be(ConversationErrors.NotFoundCode);
        streamEvent.Error.Should().Be("Esta conversa não está mais disponível.");
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
