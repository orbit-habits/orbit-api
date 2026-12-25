using System.Net;
using NSubstitute;
using Stripe;
using Stripe.Checkout;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>
/// The checkout pages of Stripe with the three rules that Orbit depends on: a repeated key answers with the first saved page,
/// only an open page can expire, and the list by status shows the state of now.
/// https://docs.stripe.com/api/idempotent_requests and https://docs.stripe.com/api/checkout/sessions/expire
/// </summary>
internal sealed class StripeCheckoutPages
{
    private readonly Dictionary<string, Session> _savedAnswers = [];
    private readonly Dictionary<string, Session> _pages = [];
    private readonly Lock _gate = new();

    public StripeCheckoutPages(Func<DateTime> now)
    {
        Service = Substitute.For<SessionService>();
        Service.CreateAsync(Arg.Any<SessionCreateOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => Create(call.ArgAt<SessionCreateOptions>(0), call.ArgAt<RequestOptions>(1), now()));
        Service.ListAsync(Arg.Any<SessionListOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => List(call.Arg<SessionListOptions>()));
        Service.GetAsync(Arg.Any<string>(), Arg.Any<SessionGetOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => _pages[call.ArgAt<string>(0)]);
        Service.ExpireAsync(Arg.Any<string>(), Arg.Any<SessionExpireOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => Expire(call.ArgAt<string>(0)));
    }

    public SessionService Service { get; }
    public List<(SessionCreateOptions Options, RequestOptions Request)> Requests { get; } = [];
    public Action<string>? BeforeExpire { get; set; }
    public IEnumerable<string> OpenUrls => _pages.Values.Where(page => page.Status == "open").Select(page => page.Url);

    public void Pay(string url) => Copy(_pages.Values.Single(page => page.Url == url), "complete");

    private Session Create(SessionCreateOptions options, RequestOptions request, DateTime createdAtUtc)
    {
        lock (_gate)
        {
            Requests.Add((options, request));
            if (_savedAnswers.TryGetValue(request.IdempotencyKey, out var saved))
                return saved;
            var id = $"cs_{_pages.Count + 1:D4}";
            var page = new Session
            {
                Id = id,
                Status = "open",
                Mode = options.Mode,
                CustomerId = options.Customer,
                Created = createdAtUtc,
                Url = $"https://checkout.stripe.com/{id}",
                Metadata = options.Metadata
            };
            _pages[id] = page;
            return _savedAnswers[request.IdempotencyKey] = page;
        }
    }

    private StripeList<Session> List(SessionListOptions options)
    {
        lock (_gate)
            return new StripeList<Session>
            {
                Data = [.. _pages.Values.Where(page => page.CustomerId == options.Customer && page.Status == options.Status)
                    .OrderByDescending(page => page.Created).Take((int)(options.Limit ?? 10))]
            };
    }

    private Session Expire(string id)
    {
        BeforeExpire?.Invoke(id);
        lock (_gate)
        {
            if (_pages[id].Status != "open")
                throw new StripeException(HttpStatusCode.BadRequest, new StripeError { Type = "invalid_request_error" },
                    "Only Checkout Sessions with a status in [\"open\"] can be expired.");
            return Copy(_pages[id], "expired");
        }
    }

    private Session Copy(Session page, string status) => _pages[page.Id] = new Session
    {
        Id = page.Id,
        Status = status,
        Mode = page.Mode,
        CustomerId = page.CustomerId,
        Created = page.Created,
        Url = page.Url,
        Metadata = page.Metadata
    };
}
