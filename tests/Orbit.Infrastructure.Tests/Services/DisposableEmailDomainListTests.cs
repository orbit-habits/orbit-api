using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

public class DisposableEmailDomainListTests
{
    [Theory]
    [InlineData("bwmyga.com"), InlineData("euploading.com"), InlineData("gmeenramy.com")]
    [InlineData("guerrillamailblock.com"), InlineData("olipii.com"), InlineData("ooynib.com")]
    [InlineData("ripelane.com"), InlineData("ruutukf.com"), InlineData("tanpony.com")]
    [InlineData("mailinator.com"), InlineData("x.mailinator.com"), InlineData("X.Mailinator.COM.")]
    public void EmbeddedList_RefusesListedDomainsAndTheirSubdomains(string domain) =>
        List().Contains($"person@{domain}").Should().BeTrue();

    [Theory]
    [InlineData("gmail.com"), InlineData("googlemail.com"), InlineData("outlook.com"), InlineData("hotmail.com")]
    [InlineData("live.com"), InlineData("yahoo.com"), InlineData("icloud.com"), InlineData("me.com")]
    [InlineData("proton.me"), InlineData("uol.com.br"), InlineData("bol.com.br"), InlineData("terra.com.br")]
    [InlineData("privaterelay.appleid.com"), InlineData("useorbit.org")]
    public void EmbeddedList_AcceptsProtectedDomains(string domain) =>
        List().Contains($"person@{domain}").Should().BeFalse();

    [Theory]
    [InlineData(HttpStatusCode.OK, 0, "")]
    [InlineData(HttpStatusCode.InternalServerError, 10_000, "mailinator.com")]
    [InlineData(HttpStatusCode.OK, 9_998, "mailinator.com")]
    [InlineData(HttpStatusCode.OK, 10_000, "mailinator.com\ngmail.com")]
    [InlineData(HttpStatusCode.OK, 10_000, "")]
    public async Task RefusedRefresh_KeepsTheListInUse(HttpStatusCode status, int filler, string extra)
    {
        var list = List(status, Body(filler, extra));

        await list.RefreshAsync(CancellationToken.None);

        list.Contains("person@bwmyga.com").Should().BeTrue();
        list.Contains("person@filler1.test").Should().BeFalse();
        list.Contains("person@gmail.com").Should().BeFalse();
    }

    [Fact]
    public async Task AcceptedRefresh_ReplacesTheListInUse()
    {
        var list = List(HttpStatusCode.OK, Body(9_999, "mailinator.com"));

        await list.RefreshAsync(CancellationToken.None);

        list.Contains("person@filler1.test").Should().BeTrue();
        list.Contains("person@bwmyga.com").Should().BeFalse();
    }

    private static string Body(int filler, string extra) =>
        string.Join('\n', Enumerable.Range(0, filler).Select(index => $"filler{index}.test").Append(extra));

    private static DisposableEmailDomainList List(HttpStatusCode status = HttpStatusCode.OK, string body = "")
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(DisposableEmailDomainList.HttpClientName)
            .Returns(_ => new HttpClient(new FixedResponse(status, body)));
        return new DisposableEmailDomainList(factory, NullLogger<DisposableEmailDomainList>.Instance);
    }

    private sealed class FixedResponse(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }
}
