using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using FluentValidation;
using Hangfire.Common;
using Hangfire.States;
using MediatR;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.ApiKeys.Queries;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Jobs;
using Orbit.Application.Auth.Services;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.ChecklistTemplates.Queries;
using Orbit.Application.Common;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Models;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Referrals.Queries;
using Orbit.Application.Profile.Commands;
using Orbit.Application.Subscriptions;
using Orbit.Application.Subscriptions.Commands;
using Orbit.Application.Subscriptions.Queries;
using Orbit.Application.Support.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Common;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class ChecklistPlatformToolTests : IDisposable
{
    private readonly ChatToolPipeline app = new();
    private Guid UserId => app.User.Id;

    public void Dispose() => app.Dispose();

    private ChecklistTemplate Seed(string name, params string[] items)
    {
        var template = ChecklistTemplate.Create(UserId, name, items).Value;
        app.ChecklistTemplates.Add(template);
        return template;
    }

    [Fact]
    public void ToolMetadata_ExposesNamesAndSchemas()
    {
        var mediator = app.Mediator;
        var checklistTemplatesTool = new GetChecklistTemplatesTool(mediator);
        var createChecklistTemplateTool = new CreateChecklistTemplateTool(mediator);
        var deleteChecklistTemplateTool = new DeleteChecklistTemplateTool(mediator);
        var gamificationTool = new GetGamificationOverviewTool(mediator);
        var referralTool = new GetReferralOverviewTool(mediator);
        var subscriptionOverviewTool = new GetSubscriptionOverviewTool(mediator);
        var manageSubscriptionTool = new ManageSubscriptionTool(mediator);
        var apiKeysTool = new GetApiKeysTool(mediator);
        var manageApiKeysTool = new ManageApiKeysTool(mediator);
        var supportTool = new SendSupportRequestTool(mediator, SupportRateLimit.Create());
        var accountTool = new ManageAccountTool(mediator);

        checklistTemplatesTool.Name.Should().Be("get_checklist_templates");
        checklistTemplatesTool.IsReadOnly.Should().BeTrue();
        JsonSerializer.Serialize(checklistTemplatesTool.GetParameterSchema()).Should().Contain("properties");

        createChecklistTemplateTool.Name.Should().Be("create_checklist_template");
        JsonSerializer.Serialize(createChecklistTemplateTool.GetParameterSchema()).Should().Contain("items");

        deleteChecklistTemplateTool.Name.Should().Be("delete_checklist_template");
        JsonSerializer.Serialize(deleteChecklistTemplateTool.GetParameterSchema()).Should().Contain("template_id");



        gamificationTool.Name.Should().Be("get_gamification_overview");
        gamificationTool.IsReadOnly.Should().BeTrue();
        JsonSerializer.Serialize(gamificationTool.GetParameterSchema()).Should().Contain("include_achievements");

        referralTool.Name.Should().Be("get_referral_overview");
        referralTool.IsReadOnly.Should().BeTrue();

        subscriptionOverviewTool.Name.Should().Be("get_subscription_overview");
        subscriptionOverviewTool.IsReadOnly.Should().BeTrue();
        JsonSerializer.Serialize(subscriptionOverviewTool.GetParameterSchema()).Should().Contain("include_plans");

        manageSubscriptionTool.Name.Should().Be("manage_subscription");
        JsonSerializer.Serialize(manageSubscriptionTool.GetParameterSchema()).Should().Contain("create_portal");
        JsonSerializer.Serialize(manageSubscriptionTool.GetParameterSchema()).Should().NotContain("claim_ad_reward");
        manageSubscriptionTool.Description.ToLowerInvariant().Should().NotContain("ad reward");

        apiKeysTool.Name.Should().Be("get_api_keys");
        apiKeysTool.IsReadOnly.Should().BeTrue();

        manageApiKeysTool.Name.Should().Be("manage_api_keys");
        JsonSerializer.Serialize(manageApiKeysTool.GetParameterSchema()).Should().Contain("expires_at_utc");

        supportTool.Name.Should().Be("send_support_request");
        JsonSerializer.Serialize(supportTool.GetParameterSchema()).Should().Contain("message");

        accountTool.Name.Should().Be("manage_account");
        JsonSerializer.Serialize(accountTool.GetParameterSchema()).Should().Contain("confirm_deletion");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"template_id\":null}")]
    public async Task GetChecklistTemplatesTool_ReturnsSuccess(string args)
    {
        var template = Seed("Morning", "Water", "Read");
        Seed("Evening", "Sleep");
        var tool = new GetChecklistTemplatesTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse(args), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Payload.Should().BeAssignableTo<IReadOnlyList<ChecklistTemplateResponse>>().Which
            .Should().HaveCount(2).And.ContainSingle(row => row.Id == template.Id && row.Name == "Morning"
                && row.Items.SequenceEqual(new[] { "Water", "Read" }));
    }

    [Theory]
    [InlineData("\"invalid\"")]
    [InlineData("\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("42")]
    [InlineData("[]")]
    public async Task GetChecklistTemplatesTool_RejectsInvalidLookupWithoutReading(string value)
    {
        Seed("Morning", "Water");
        var result = await new GetChecklistTemplatesTool(app.Mediator).ExecuteAsync(
            Parse("{\"template_id\":" + value + "}"), UserId, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("template_id must be a valid non-empty GUID.");
        result.Payload.Should().BeNull();
        await app.ChecklistTemplateRepository.DidNotReceiveWithAnyArgs().FindAsync(default!, default);
    }

    [Fact]
    public async Task GetChecklistTemplatesTool_RejectsAnEmptyUserThroughValidation()
    {
        var tool = new GetChecklistTemplatesTool(app.Mediator);

        var act = () => tool.ExecuteAsync(Parse("{}"), Guid.Empty, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task CreateChecklistTemplateTool_RequiresNameAndItems()
    {
        var tool = new CreateChecklistTemplateTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"name":"Morning"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("name and at least one item are required.");
        app.ChecklistTemplates.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateChecklistTemplateTool_ReturnsCreatedTemplate()
    {
        var tool = new CreateChecklistTemplateTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"name":"Morning","items":["Water","Read"]}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var saved = app.ChecklistTemplates.Should().ContainSingle().Subject;
        saved.UserId.Should().Be(UserId);
        saved.Name.Should().Be("Morning");
        saved.Items.Should().Equal("Water", "Read");
        result.EntityId.Should().Be(saved.Id.ToString());
        result.EntityName.Should().Be("Morning");
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateChecklistTemplateTool_RejectsAnOverlongNameThroughValidation()
    {
        var tool = new CreateChecklistTemplateTool(app.Mediator);
        var args = Parse(JsonSerializer.Serialize(new { name = new string('n', 101), items = new[] { "Water" } }));

        var act = () => tool.ExecuteAsync(args, UserId, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        app.ChecklistTemplates.Should().BeEmpty();
        await app.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteChecklistTemplateTool_RejectsInvalidGuid()
    {
        var tool = new DeleteChecklistTemplateTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"template_id":"bad"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("template_id must be a valid GUID.");
    }

    [Fact]
    public async Task DeleteChecklistTemplateTool_ReturnsFailure()
    {
        var kept = Seed("Morning", "Water");
        var tool = new DeleteChecklistTemplateTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse($$"""{"template_id":"{{Guid.NewGuid()}}"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.TemplateNotFound.Message);
        kept.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteChecklistTemplateTool_ReturnsSuccess()
    {
        var template = Seed("Morning", "Water");
        var tool = new DeleteChecklistTemplateTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse($$"""{"template_id":"{{template.Id}}"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        template.IsDeleted.Should().BeTrue();
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        result.EntityId.Should().Be(template.Id.ToString());
        result.EntityName.Should().Be("Deleted checklist template");
    }

    [Fact]
    public async Task GetGamificationOverviewTool_SkipsQueriesWhenAllFlagsAreFalse()
    {
        app.User.GrantLifetimePro();
        var tool = new GetGamificationOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"include_profile":false,"include_achievements":false,"include_streak":false}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        var payload = result.Payload.Should().BeOfType<GamificationOverviewPayload>().Subject;
        payload.Profile.Should().BeNull();
        payload.Achievements.Should().BeNull();
        payload.Streak.Should().BeNull();
        await app.Users.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
    }

    [Fact]
    public async Task GetGamificationOverviewTool_KeepsFullyEarnedProPayloadWithinLimit()
    {
        app.User.GrantLifetimePro();
        app.User.AddXp(10000);
        app.User.SetStreakState(1000, 1000, new DateOnly(2026, 4, 14));
        foreach (var def in AchievementDefinitions.Active)
            app.UserAchievements.Add(UserAchievement.Create(UserId, def.Id));
        var achievements = AchievementDefinitions.Active.Select(def =>
        {
            var (current, target) = AchievementProgressCalculator.Compute(def, AchievementProgressMetrics.Empty, true);
            var earnedAt = app.UserAchievements.Single(row => row.AchievementId == def.Id).EarnedAtUtc;
            return new AchievementDto(def.Id, def.Name, def.Description, def.Category.ToString(),
                def.Rarity.ToString(), def.XpReward, def.IconKey, true, earnedAt, current, target);
        }).ToList();
        var tool = new GetGamificationOverviewTool(app.Mediator);
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        string[] calls =
        [
            "{}",
            """{"include_profile":true,"include_achievements":false,"include_streak":false}""",
            """{"include_profile":false,"include_achievements":true,"include_streak":false}""",
            """{"include_profile":false,"include_achievements":false,"include_streak":true}""",
            """{"include_profile":true,"include_achievements":true,"include_streak":false}""",
            """{"include_profile":true,"include_achievements":false,"include_streak":true}""",
            """{"include_profile":false,"include_achievements":true,"include_streak":true}"""
        ];

        foreach (var call in calls)
        {
            var args = Parse(call);
            var result = await tool.ExecuteAsync(args, UserId, CancellationToken.None);

            result.Success.Should().BeTrue();
            var json = JsonSerializer.Serialize(result.Payload, options);
            json.Length.Should().BeLessThanOrEqualTo(AppConstants.MaxAiToolPayloadJsonLength, "arguments were {0}", call);
            var payload = result.Payload.Should().BeOfType<GamificationOverviewPayload>().Subject;
            var includesProfile = !args.TryGetProperty("include_profile", out var p) || p.GetBoolean();
            var includesAchievements = !args.TryGetProperty("include_achievements", out var a) || a.GetBoolean();
            var includesStreak = !args.TryGetProperty("include_streak", out var s) || s.GetBoolean();
            (payload.Profile is not null).Should().Be(includesProfile);
            (payload.Achievements is not null).Should().Be(includesAchievements);
            (payload.Streak is not null).Should().Be(includesStreak);
            payload.Streak?.CurrentStreak.Should().Be(1000);
            var catalogue = (payload.Profile?.Achievements ?? []).Concat(payload.Achievements?.Achievements ?? []);
            catalogue.Should().BeEquivalentTo(includesProfile || includesAchievements ? achievements : [],
                config => config.WithStrictOrdering());
            if (payload.Profile is not null)
            {
                payload.Profile.TotalXp.Should().Be(10000);
                payload.Profile.AchievementsEarned.Should().Be(achievements.Count);
                payload.Profile.CurrentStreak.Should().Be(1000);
            }
        }
    }

    [Fact]
    public void GetGamificationOverviewTool_DescribesFlagsAndStreakOnlyArguments()
    {
        var tool = new GetGamificationOverviewTool(app.Mediator);
        using var schema = JsonDocument.Parse(JsonSerializer.Serialize(tool.GetParameterSchema()));
        var properties = schema.RootElement.GetProperty("properties");

        foreach (var flag in new[] { "include_profile", "include_achievements", "include_streak" })
        {
            var property = properties.GetProperty(flag);
            property.TryGetProperty("description", out var description).Should().BeTrue("{0} needs a description", flag);
            description.GetString().Should().NotBeNullOrWhiteSpace();
        }
        properties.GetProperty("include_streak").GetProperty("description").GetString()
            .Should().ContainAll("include_profile=true", "include_achievements=false");
    }

    [Fact]
    public async Task GetGamificationOverviewTool_ReturnsFailureWhenProfileFails()
    {
        var tool = new GetGamificationOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"include_achievements":false,"include_streak":false}"""), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }

    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(GetGamificationOverviewTool), "", MemberType = typeof(OptionalParameterCases))]
    public async Task GetGamificationOverviewTool_ReturnsSuccessForAllSections(string field)
    {
        app.User.GrantLifetimePro();
        var tool = new GetGamificationOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var payload = result.Payload.Should().BeOfType<GamificationOverviewPayload>().Subject;
        payload.Profile.Should().NotBeNull();
        payload.Achievements.Should().NotBeNull();
        payload.Streak.Should().NotBeNull();
        var explicitNull = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { [field] = null }), UserId, default);
        explicitNull.Should().BeEquivalentTo(result);
    }

    [Fact]
    public async Task GetGamificationOverviewTool_ReturnsFailureWhenAchievementsFail()
    {
        app.User.StartTrial(DateTime.UtcNow.AddDays(-1));
        var tool = new GetGamificationOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"include_profile":false,"include_streak":false}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Gamification is a Pro feature. Upgrade to unlock!");
    }

    [Fact]
    public async Task GetGamificationOverviewTool_ReturnsFailureWhenStreakFails()
    {
        app.User.StartTrial(DateTime.UtcNow.AddDays(-1));
        var tool = new GetGamificationOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"include_profile":false,"include_achievements":false}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Streak insights are a Pro feature. Upgrade to unlock!");
    }

    [Fact]
    public async Task GetReferralOverviewTool_ReturnsFailure()
    {
        var tool = new GetReferralOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }

    [Fact]
    public async Task GetReferralOverviewTool_ReturnsSuccess()
    {
        app.User.SetReferralCode("ORBIT");
        app.Referrals.Add(Referral.Create(UserId, Guid.NewGuid()));
        var tool = new GetReferralOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var dashboard = result.Payload.Should().BeOfType<ReferralDashboardResponse>().Subject;
        dashboard.Code.Should().Be("ORBIT");
        dashboard.Link.Should().Be("https://useorbit.org/r/ORBIT");
        dashboard.Stats.PendingReferrals.Should().Be(1);
        dashboard.Stats.SuccessfulReferrals.Should().Be(0);
    }

    private static readonly DateTime PeriodEnd = new(2099, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    private void SeedStripeSubscription()
    {
        app.User.SetStripeCustomerId("cus_1");
        app.User.SetStripeSubscription("sub_1", PeriodEnd, SubscriptionInterval.Monthly);
        app.Billing.GetSubscriptionDetailsAsync("sub_1", Arg.Any<CancellationToken>())
            .Returns(new BillingSubscriptionDetails("active", PeriodEnd, false, SubscriptionInterval.Monthly, 999, "usd", null));
        app.Billing.ListInvoicesAsync("cus_1", 12, Arg.Any<CancellationToken>()).Returns(new List<BillingInvoice>());
        app.Billing.TryGetRecurringAmountPerPeriodAsync("sub_1", "usd", Arg.Any<CancellationToken>()).Returns((long?)999);
        app.Billing.GetPriceUnitAmountAsync("price_monthly_usd", Arg.Any<CancellationToken>()).Returns(999L);
        app.Billing.GetPriceUnitAmountAsync("price_yearly_usd", Arg.Any<CancellationToken>()).Returns(9999L);
    }

    [Fact]
    public async Task GetSubscriptionOverviewTool_SkipsQueriesWhenAllFlagsAreFalse()
    {
        SeedStripeSubscription();
        var tool = new GetSubscriptionOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"include_status":false,"include_billing":false,"include_plans":false}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        var payload = result.Payload.Should().BeOfType<SubscriptionOverviewPayload>().Subject;
        payload.Status.Should().BeNull();
        payload.Billing.Should().BeNull();
        payload.Plans.Should().BeNull();
        await app.Users.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
        app.Billing.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(GetSubscriptionOverviewTool), "", MemberType = typeof(OptionalParameterCases))]
    public async Task GetSubscriptionOverviewTool_ReturnsFullSuccessPayload(string field)
    {
        SeedStripeSubscription();
        var tool = new GetSubscriptionOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var payload = result.Payload.Should().BeOfType<SubscriptionOverviewPayload>().Subject;
        payload.Status!.Plan.Should().Be("pro");
        var billing = payload.Billing.Should().BeOfType<BillingDetailsResponse>().Subject;
        billing.Status.Should().Be("active");
        billing.CurrentPeriodEnd.Should().Be(PeriodEnd);
        var plans = payload.Plans.Should().BeOfType<PlansResponse>().Subject;
        plans.Monthly.Should().Be(new PlanPriceDto(999, "usd"));
        plans.Yearly.Should().Be(new PlanPriceDto(9999, "usd"));
        var explicitNull = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { [field] = null }), UserId, default);
        explicitNull.Should().BeEquivalentTo(result);
    }

    [Fact]
    public async Task GetSubscriptionOverviewTool_ReturnsFailureWhenStatusFails()
    {
        var tool = new GetSubscriptionOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"include_billing":false,"include_plans":false}"""), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }

    [Fact]
    public async Task GetSubscriptionOverviewTool_ReturnsFailureWhenBillingFails()
    {
        SeedStripeSubscription();
        app.Billing.GetSubscriptionDetailsAsync("sub_1", Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingProviderException("stripe down"));
        var tool = new GetSubscriptionOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.BillingDetailsUnavailable.Message);
    }

    [Fact]
    public async Task GetSubscriptionOverviewTool_ReturnsNoBillingForAFreeUser()
    {
        app.User.StartTrial(DateTime.UtcNow.AddDays(-1));
        app.Billing.GetPriceUnitAmountAsync("price_monthly_usd", Arg.Any<CancellationToken>()).Returns(999L);
        app.Billing.GetPriceUnitAmountAsync("price_yearly_usd", Arg.Any<CancellationToken>()).Returns(9999L);
        var tool = new GetSubscriptionOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var payload = result.Payload.Should().BeOfType<SubscriptionOverviewPayload>().Subject;
        payload.Status!.Plan.Should().Be("free");
        payload.Billing.Should().BeNull();
        payload.Plans.Should().BeOfType<PlansResponse>();
    }

    [Fact]
    public async Task GetSubscriptionOverviewTool_ReturnsFailureWhenPlansFail()
    {
        SeedStripeSubscription();
        app.Billing.GetPriceUnitAmountAsync("price_monthly_usd", Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingProviderException("stripe down"));
        var tool = new GetSubscriptionOverviewTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.PaymentServiceUnavailable.Message);
    }

    [Fact]
    public async Task ManageSubscriptionTool_RequiresAction()
    {
        var tool = new ManageSubscriptionTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("action is required.");
        app.Billing.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ManageSubscriptionTool_RequiresIntervalForCheckout()
    {
        var tool = new ManageSubscriptionTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"create_checkout"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("interval is required.");
        app.Billing.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ManageSubscriptionTool_CreatesCheckout()
    {
        app.Billing.CreateCustomerAsync("alex@example.com", "Alex", UserId, Arg.Any<CancellationToken>(), Arg.Any<int>())
            .Returns("cus_new");
        app.Billing.CreateCheckoutSessionAsync("cus_new", "price_monthly_usd", app.Stripe.SuccessUrl, app.Stripe.CancelUrl,
            UserId, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns("https://checkout");
        var tool = new ManageSubscriptionTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"create_checkout","interval":"monthly"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Created checkout session");
        result.Payload.Should().Be(new CheckoutResponse("https://checkout"));
        app.User.StripeCustomerId.Should().Be("cus_new");
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ManageSubscriptionTool_HandlesCheckoutFailure()
    {
        app.User.SetStripeCustomerId("cus_1");
        app.Billing.CreateCheckoutSessionAsync(default!, default!, default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(new BillingProviderException("stripe down"));
        var tool = new ManageSubscriptionTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"create_checkout","interval":"monthly"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.PaymentServiceUnavailable.Message);
    }

    [Fact]
    public async Task ManageSubscriptionTool_HandlesPortalFailure()
    {
        app.User.SetStripeCustomerId("cus_1");
        app.Billing.CreatePortalSessionAsync(default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingProviderException("stripe down"));
        var tool = new ManageSubscriptionTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"create_portal"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.PaymentServiceUnavailable.Message);
    }

    [Fact]
    public async Task ManageSubscriptionTool_CreatesPortal()
    {
        app.User.SetStripeCustomerId("cus_1");
        app.Billing.CreatePortalSessionAsync("cus_1", "https://useorbit.org/billing", Arg.Any<CancellationToken>())
            .Returns("https://portal");
        var tool = new ManageSubscriptionTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"create_portal"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Created billing portal session");
        result.Payload.Should().Be(new PortalResponse("https://portal"));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("claim_ad_reward")]
    public async Task ManageSubscriptionTool_RejectsUnsupportedAction(string action)
    {
        var tool = new ManageSubscriptionTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse($$"""{"action":"{{action}}"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be($"Unsupported action '{action}'.");
        app.Billing.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task GetApiKeysTool_ReturnsSuccess()
    {
        var key = ApiKey.Create(UserId, "Claude", ["read_habits"], true).Value.Entity;
        app.ApiKeys.Add(key);
        var tool = new GetApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Payload.Should().BeAssignableTo<IReadOnlyList<ApiKeyResponse>>().Which.Should().ContainSingle()
            .Which.Should().Match<ApiKeyResponse>(row => row.Id == key.Id && row.Name == "Claude" && row.IsReadOnly);
    }

    [Fact]
    public async Task GetApiKeysTool_ReturnsFailure()
    {
        var tool = new GetApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }

    [Fact]
    public async Task ManageApiKeysTool_RequiresAction()
    {
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("action is required.");
    }

    [Fact]
    public async Task ManageApiKeysTool_RequiresNameForCreate()
    {
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"create"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("name is required.");
    }

    [Fact]
    public async Task ManageApiKeysTool_RejectsInvalidExpiration()
    {
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"action":"create","name":"Claude","expires_at_utc":"not-a-date"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("expires_at_utc must be a valid ISO-8601 UTC timestamp.");
    }

    [Fact]
    public async Task ManageApiKeysTool_CreatesKey()
    {
        var expiresAt = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse(JsonSerializer.Serialize(new
            {
                action = "create",
                name = "Claude",
                scopes = new[] { "read_habits" },
                is_read_only = true,
                expires_at_utc = expiresAt
            })),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        var saved = app.ApiKeys.Should().ContainSingle().Subject;
        saved.UserId.Should().Be(UserId);
        saved.Name.Should().Be("Claude");
        saved.IsReadOnly.Should().BeTrue();
        saved.Scopes.Should().Equal("read_habits");
        saved.ExpiresAtUtc.Should().Be(expiresAt);
        result.EntityId.Should().Be(saved.Id.ToString());
        result.EntityName.Should().Be("Claude");
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ManageApiKeysTool_PropagatesCreateFailure()
    {
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"create","name":"Claude"}"""), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
        app.ApiKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task ManageApiKeysTool_RejectsInvalidKeyIdForRevoke()
    {
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"revoke","key_id":"bad"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("key_id must be a valid GUID.");
    }

    [Fact]
    public async Task ManageApiKeysTool_RevokesKey()
    {
        var key = ApiKey.Create(UserId, "Claude").Value.Entity;
        app.ApiKeys.Add(key);
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse($$"""{"action":"revoke","key_id":"{{key.Id}}"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        key.IsRevoked.Should().BeTrue();
        result.EntityId.Should().Be(key.Id.ToString());
        result.EntityName.Should().Be("Revoked API key");
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ManageApiKeysTool_PropagatesRevokeFailure()
    {
        var key = ApiKey.Create(UserId, "Claude").Value.Entity;
        app.ApiKeys.Add(key);
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse($$"""{"action":"revoke","key_id":"{{Guid.NewGuid()}}"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.ApiKeyNotFound.Message);
        key.IsRevoked.Should().BeFalse();
    }

    [Fact]
    public async Task ManageApiKeysTool_RejectsUnsupportedAction()
    {
        var tool = new ManageApiKeysTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"unknown"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Unsupported action 'unknown'.");
    }

    [Fact]
    public async Task SendSupportRequestTool_RequiresSubjectAndMessage()
    {
        var tool = new SendSupportRequestTool(app.Mediator, SupportRateLimit.Create());

        var result = await tool.ExecuteAsync(Parse("""{"subject":"Help"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("subject and message are required.");
        await app.Email.DidNotReceiveWithAnyArgs().SendSupportEmailAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task SendSupportRequestTool_ReturnsFailure()
    {
        var tool = new SendSupportRequestTool(app.Mediator, SupportRateLimit.Create());

        var result = await tool.ExecuteAsync(
            Parse("""{"subject":"Help","message":"Need support"}"""),
            Guid.NewGuid(),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
        await app.Email.DidNotReceiveWithAnyArgs().SendSupportEmailAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task SendSupportRequestTool_ReturnsSuccess()
    {
        var tool = new SendSupportRequestTool(app.Mediator, SupportRateLimit.Create());

        var result = await tool.ExecuteAsync(
            Parse("""{"subject":"Help","message":"Need support"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Support request sent");
        await app.Email.Received(1).SendSupportEmailAsync(
            "Alex", "alex@example.com", "Help", Arg.Is<string>(body => body.EndsWith("Need support")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendSupportRequestTool_FourthRequestInAnHour_IsRefusedLikeTheHttpRoute()
    {
        var tool = new SendSupportRequestTool(app.Mediator, SupportRateLimit.Create());
        var arguments = Parse("""{"subject":"Help","message":"Need support"}""");

        for (var attempt = 0; attempt < 3; attempt++)
            (await tool.ExecuteAsync(arguments, UserId, CancellationToken.None)).Success.Should().BeTrue();
        var fourth = await tool.ExecuteAsync(arguments, UserId, CancellationToken.None);

        fourth.Success.Should().BeFalse();
        fourth.ErrorCode.Should().Be(ErrorCodes.RateLimited);
        await app.Email.Received(3).SendSupportEmailAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SendSupportRequestTool_ArgumentChecksDoNotSpendAPermit()
    {
        var tool = new SendSupportRequestTool(app.Mediator, SupportRateLimit.Create());
        var arguments = Parse("""{"subject":"Help","message":"Need support"}""");

        for (var attempt = 0; attempt < 5; attempt++)
            (await tool.CheckArgumentsAsync(arguments, UserId, CancellationToken.None)).IsSuccess.Should().BeTrue();

        (await tool.ExecuteAsync(arguments, UserId, CancellationToken.None)).Success.Should().BeTrue();
    }

    [Fact]
    public async Task ManageAccountTool_RequiresAction()
    {
        var tool = new ManageAccountTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("action is required.");
        await app.AccountReset.DidNotReceiveWithAnyArgs().DeleteAllUserDataAsync(default, default);
        await app.ChallengeStore.DidNotReceiveWithAnyArgs().IssueAsync(default, default!);
    }

    [Fact]
    public async Task ManageAccountTool_ResetsAccount()
    {
        app.User.CompleteOnboarding();
        var tool = new ManageAccountTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"reset_account"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Account reset completed");
        app.User.HasCompletedOnboarding.Should().BeFalse();
        await app.AccountReset.Received(1).DeleteAllUserDataAsync(UserId, Arg.Any<CancellationToken>());
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ManageAccountTool_RequestsDeletion()
    {
        app.ChallengeStore.IssueAsync(EmailChallengeOperation.AccountDeletion, app.User.Email, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Result.Success("123456"));
        var tool = new ManageAccountTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"request_deletion"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Deletion code requested");
        app.BackgroundJobs.Received(1).Create(
            Arg.Is<Job>(job => job.Type == typeof(SendAccountDeletionCodeEmailJob)
                && job.Args.SequenceEqual(new object[] { app.User.Email, "123456", "en" })),
            Arg.Any<IState>());
    }

    [Fact]
    public async Task ManageAccountTool_PropagatesRequestDeletionFailure()
    {
        app.ChallengeStore.IssueAsync(EmailChallengeOperation.AccountDeletion, app.User.Email, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Result.Failure<string>("request_failed"));
        var tool = new ManageAccountTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"request_deletion"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("request_failed");
        app.BackgroundJobs.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task ManageAccountTool_RequiresCodeForDeletionConfirmation()
    {
        var tool = new ManageAccountTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"confirm_deletion"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("code is required.");
        await app.ChallengeStore.DidNotReceiveWithAnyArgs().ConfirmAsync(default, default!, default!);
        app.User.IsDeactivated.Should().BeFalse();
    }

    [Fact]
    public async Task ManageAccountTool_ConfirmsDeletion()
    {
        var key = ApiKey.Create(UserId, "Automation").Value.Entity;
        app.ApiKeys.Add(key);
        app.ChallengeStore.ConfirmAsync(EmailChallengeOperation.AccountDeletion, app.User.Email, "123456", cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Result.Success(new EmailChallengeConfirmation(TimeSpan.FromMinutes(5))));
        app.Sessions.RevokeAllSessionsAsync(UserId, Arg.Any<CancellationToken>()).Returns(Result.Success());
        var tool = new ManageAccountTool(app.Mediator);
        var earliestScheduledDeletionAtUtc = DateTime.UtcNow.AddDays(7);

        var result = await tool.ExecuteAsync(
            Parse("""{"action":"confirm_deletion","code":"123456"}"""),
            UserId,
            CancellationToken.None);

        var latestScheduledDeletionAtUtc = DateTime.UtcNow.AddDays(7);
        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Account deletion confirmed");
        app.User.IsDeactivated.Should().BeTrue();
        app.User.ScheduledDeletionAt.Should().BeOnOrAfter(earliestScheduledDeletionAtUtc)
            .And.BeOnOrBefore(latestScheduledDeletionAtUtc);
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("scheduledDeletionAt").GetDateTime()
            .Should().Be(app.User.ScheduledDeletionAt!.Value);
        key.IsRevoked.Should().BeTrue();
    }

    [Fact]
    public async Task ManageAccountTool_PropagatesConfirmDeletionFailure()
    {
        app.ChallengeStore.ConfirmAsync(EmailChallengeOperation.AccountDeletion, app.User.Email, "123456", cancellationToken: Arg.Any<CancellationToken>())
            .Returns(Result.Failure<EmailChallengeConfirmation>("confirm_failed"));
        var tool = new ManageAccountTool(app.Mediator);

        var result = await tool.ExecuteAsync(
            Parse("""{"action":"confirm_deletion","code":"123456"}"""),
            UserId,
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("confirm_failed");
        app.User.IsDeactivated.Should().BeFalse();
        await app.Sessions.DidNotReceiveWithAnyArgs().RevokeAllSessionsAsync(default, default);
    }

    [Fact]
    public async Task ManageAccountTool_RejectsUnsupportedAction()
    {
        var tool = new ManageAccountTool(app.Mediator);

        var result = await tool.ExecuteAsync(Parse("""{"action":"unknown"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Unsupported action 'unknown'.");
    }

    private static JsonElement Parse(string json)
    {
        return JsonDocument.Parse(json).RootElement.Clone();
    }
}
