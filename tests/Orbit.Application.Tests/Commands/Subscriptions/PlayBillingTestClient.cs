using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Apis.AndroidPublisher.v3;
using Google.Apis.AndroidPublisher.v3.Data;
using Google.Apis.Http;
using Google.Apis.Services;
using Microsoft.Extensions.Options;
using Orbit.Application.Common;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Subscriptions;

internal sealed class PlayBillingTestClient : IDisposable
{
    private readonly AndroidPublisherService _publisher;

    private readonly ResponseHandler _handler;

    public IPlayBillingService Billing { get; }

    /// <summary>The body of each acknowledgement that Google received.</summary>
    public IReadOnlyList<string> Acknowledgements => _handler.Acknowledgements;

    public PlayBillingTestClient(string subscriptionState, DateTime expiresAt, Guid? userId,
        IOptions<GooglePlaySettings> settings, bool isTestPurchase = false, bool isAcknowledged = true,
        Guid? expiredUserId = null, string? expiredPurchaseToken = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            subscriptionState,
            acknowledgementState = isAcknowledged ? "ACKNOWLEDGEMENT_STATE_ACKNOWLEDGED" : "ACKNOWLEDGEMENT_STATE_PENDING",
            testPurchase = isTestPurchase ? new { } : null,
            externalAccountIdentifiers = userId is null ? null : new { obfuscatedExternalAccountId = userId.ToString() },
            outOfAppPurchaseContext = expiredUserId is null && expiredPurchaseToken is null
                ? null
                : new
                {
                    expiredExternalAccountIdentifiers = expiredUserId is null
                        ? null
                        : new { obfuscatedExternalAccountId = expiredUserId.ToString() },
                    expiredPurchaseToken,
                },
            lineItems = new[]
            {
                new
                {
                    productId = "orbit_pro",
                    expiryTime = new SubscriptionPurchaseLineItem { ExpiryTimeDateTimeOffset = expiresAt }.ExpiryTimeRaw,
                    offerDetails = new { basePlanId = "monthly" },
                },
            },
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        _handler = new ResponseHandler(json);
        _publisher = new AndroidPublisherService(new BaseClientService.Initializer
        {
            HttpClientFactory = new ResponseFactory(_handler),
            ApplicationName = "Orbit.Tests",
            GZipEnabled = false,
        });
        Billing = new GooglePlayBillingService(_publisher, settings);
    }

    public void Dispose() => _publisher.Dispose();

    private sealed class ResponseFactory(ResponseHandler handler) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => handler;
    }

    private sealed class ResponseHandler(string json) : HttpMessageHandler
    {
        public List<string> Acknowledgements { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(":acknowledge", StringComparison.Ordinal))
            {
                Acknowledgements.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }
}
