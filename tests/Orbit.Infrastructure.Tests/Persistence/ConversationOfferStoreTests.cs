using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class ConversationOfferStoreTests
{
    [PostgresFact]
    public Task DismissOffers_UnknownConversation_Returns204AndWritesNothing() => DismissWritesNothing(foreign: false);

    [PostgresFact]
    public Task DismissOffers_ForeignConversation_Returns204AndWritesNothing() => DismissWritesNothing(foreign: true);

    private static Task DismissWritesNothing(bool foreign) => PostgresTestDatabase.WithDatabase(async db =>
    {
        var encryption = PlainEncryption();
        var user = User.Create("Caller", "caller@example.com").Value;
        var other = User.Create("Other", "foreign@example.com").Value;
        db.Users.AddRange(user, other);
        var conversation = Guid.NewGuid();
        if (foreign)
        {
            db.ConversationOffers.Add(ConversationOffer.Create(other.Id, conversation, "foreign").Value);
            db.ConversationTurns.Add(ConversationTurn.Create(other.Id, Guid.NewGuid(), "user", DateTime.UtcNow,
                null, "Hello", "[]", conversationId: conversation, turnOrder: 1).Value);
        }
        await db.SaveChangesAsync();
        var store = new ConversationOfferStore(db, encryption);
        using var services = OfferServices(store);
        var controller = OfferController(services, user.Id);
        var response = await controller.DismissOffers(new(conversation, ["dismissed"]), default);
        response.Should().BeOfType<Microsoft.AspNetCore.Mvc.NoContentResult>();
        (await db.ConversationOffers.CountAsync()).Should().Be(foreign ? 1 : 0);
        (await db.ConversationOffers.AnyAsync(offer => offer.UserId == user.Id)).Should().BeFalse();
    });

    internal static Orbit.Infrastructure.Persistence.OrbitDbContext EncryptedContext(string? connectionString, IEncryptionService encryption) =>
        new(new DbContextOptionsBuilder<Orbit.Infrastructure.Persistence.OrbitDbContext>()
            .UseNpgsql(connectionString)
            .ReplaceService<IModelCacheKeyFactory, EncryptionAwareModelCacheKeyFactory>().Options, encryption);

    private sealed class EncryptionAwareModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), (context as Orbit.Infrastructure.Persistence.OrbitDbContext)?.HasEncryptionService == true, designTime);
    }

    internal static IEncryptionService PlainEncryption()
    {
        var encryption = Substitute.For<IEncryptionService>();
        encryption.IsConfigured.Returns(true);
        encryption.Encrypt(Arg.Any<string>()).Returns(call => "cipher:" + call.Arg<string>());
        encryption.Decrypt(Arg.Any<string>()).Returns(call => call.Arg<string>()[7..]);
        return encryption;
    }

    [PostgresFact]
    public Task DismissOffers_OneHundredKeysRunOneStatementLikeTen() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var user = User.Create("Caller", "caller-many@example.com").Value;
        db.Users.Add(user);
        var conversation = Guid.NewGuid();
        db.ConversationTurns.Add(ConversationTurn.Create(user.Id, Guid.NewGuid(), "user", DateTime.UtcNow,
            null, "Hello", "[]", conversationId: conversation, turnOrder: 1).Value);
        db.ConversationOffers.Add(ConversationOffer.Create(user.Id, conversation, "key-0").Value);
        await db.SaveChangesAsync();
        var counter = new CountingDbCommandInterceptor();
        await using var counted = new Orbit.Infrastructure.Persistence.OrbitDbContext(new DbContextOptionsBuilder<Orbit.Infrastructure.Persistence.OrbitDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(counter).Options);
        var store = new ConversationOfferStore(counted, PlainEncryption());

        await store.DismissAsync(user.Id, conversation, Enumerable.Range(0, 10).Select(i => $"key-{i}").ToList(), default);
        var small = counter.Commands.ToList();
        counter.Reset();
        await store.DismissAsync(user.Id, conversation, Enumerable.Range(0, 100).Select(i => $"key-{i}").Append("key-5").ToList(), default);

        small.Should().ContainSingle();
        counter.Commands.Should().ContainSingle().Which.Sql.Should().Contain("unnest");
        (await db.ConversationOffers.CountAsync(offer => offer.UserId == user.Id && offer.Dismissed)).Should().Be(100);
    });

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("bad\nkey")]
    public async Task DismissOffers_MalformedKey_Returns400WithoutWriting(string key)
    {
        var store = Substitute.For<IConversationOfferStore>();
        using var services = OfferServices(store);
        var controller = OfferController(services, Guid.NewGuid());
        var call = () => controller.DismissOffers(new(Guid.NewGuid(), [key]), default);
        var failure = (await call.Should().ThrowAsync<FluentValidation.ValidationException>()).Which;
        controller.Response.Body = new MemoryStream();
        await new Orbit.Api.Middleware.ValidationExceptionHandler(Microsoft.Extensions.Logging.Abstractions.NullLogger<Orbit.Api.Middleware.ValidationExceptionHandler>.Instance)
            .TryHandleAsync(controller.HttpContext, failure, default);
        controller.Response.StatusCode.Should().Be(400);
        await store.DidNotReceive().DismissAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    private static Microsoft.Extensions.DependencyInjection.ServiceProvider OfferServices(IConversationOfferStore store)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton<FluentValidation.IValidator<Orbit.Application.Chat.Commands.DismissConversationOffersCommand>, Orbit.Application.Chat.Commands.DismissConversationOffersCommandValidator>();
        services.AddSingleton<Orbit.Api.Middleware.IRequestLanguageResolver>(
            new Orbit.Api.Middleware.RequestLanguageResolver(
                Substitute.For<IGenericRepository<User>>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Orbit.Api.Middleware.RequestLanguageResolver>.Instance));
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssembly(typeof(Orbit.Application.Chat.Commands.DismissConversationOffersCommand).Assembly);
            configuration.AddOpenBehavior(typeof(Orbit.Application.Behaviors.ValidationBehavior<,>));
        });
        return services.BuildServiceProvider();
    }

    private static Orbit.Api.Controllers.ChatController OfferController(IServiceProvider services, Guid userId)
    {
        var controller = new Orbit.Api.Controllers.ChatController(services.GetRequiredService<MediatR.IMediator>(),
            Substitute.For<IImageValidationService>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Orbit.Api.Controllers.ChatController>.Instance);
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = services,
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
            }
        };
        return controller;
    }

    [PostgresFact]
    public Task PersistedDismissalsAreScopedDurableAndCannotBeReissued() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var encryption = PlainEncryption();
        await using var stored = EncryptedContext(db.Database.GetConnectionString(), encryption);
        var user = User.Create("Offer User", "offers@example.com").Value;
        var other = User.Create("Other User", "other-offers@example.com").Value;
        db.Users.AddRange(user, other);
        await db.SaveChangesAsync();
        var conversation = Guid.NewGuid();
        var key = "reminder:habit";
        var fact = new AiOfferFact(key, "reminder", "typed evidence", new(key, "preparePreview", "Add a reminder", Prompt: "Prepare a reminder."), Guid.NewGuid(), "revision", new(2026, 10, 30));
        var store = new ConversationOfferStore(stored, encryption);
        await store.IssueAsync(user.Id, conversation, fact, default);
        await store.IssueAsync(user.Id, conversation, fact, default);
        (await store.IssuedAsync(user.Id, conversation, default)).Should().ContainSingle()
            .Which.Action.OfferKey.Should().Be(key);
        (await store.FindIssuedAsync(user.Id, conversation, key, default)).Should().Be(fact);
        (await store.FindIssuedAsync(other.Id, conversation, key, default)).Should().BeNull();
        (await store.FindIssuedAsync(user.Id, Guid.NewGuid(), key, default)).Should().BeNull();
        (await store.FindIssuedAsync(user.Id, conversation, "unknown", default)).Should().BeNull();
        await store.DismissAsync(user.Id, conversation, [key], default);
        await store.IssueAsync(user.Id, conversation, fact, default);
        (await store.IssuedAsync(user.Id, conversation, default)).Should().BeEmpty();
        (await store.FindIssuedAsync(user.Id, conversation, key, default)).Should().BeNull();
        (await store.DismissedAsync(user.Id, conversation, default)).Should().ContainSingle().Which.Should().Be(key);
        (await store.DismissedAsync(other.Id, conversation, default)).Should().BeEmpty();
        (await store.DismissedAsync(user.Id, Guid.NewGuid(), default)).Should().BeEmpty();
        (await db.Database.SqlQueryRaw<string>("SELECT \"DefinitionJson\" AS \"Value\" FROM \"ConversationOffers\" WHERE \"OfferKey\" = {0}", key).SingleAsync()).Should().StartWith("cipher:");
    });
}
