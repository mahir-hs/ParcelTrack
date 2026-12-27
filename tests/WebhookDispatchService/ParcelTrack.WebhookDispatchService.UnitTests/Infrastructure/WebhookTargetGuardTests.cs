using FluentAssertions;
using ParcelTrack.WebhookDispatchService.Worker.Infrastructure;

namespace ParcelTrack.WebhookDispatchService.UnitTests.Infrastructure;

public sealed class WebhookTargetGuardTests
{
    [Theory]
    [InlineData("https://example.com/hook", true)]
    [InlineData("http://8.8.8.8/hook", true)]
    [InlineData("http://localhost:5432", false)]
    [InlineData("http://127.0.0.1", false)]
    [InlineData("http://10.1.2.3", false)]
    [InlineData("http://172.20.0.5", false)]
    [InlineData("http://192.168.1.1", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("http://2130706433", false)]
    [InlineData("http://[::1]", false)]
    [InlineData("http://[::ffff:10.0.0.1]", false)]
    [InlineData("http://[fd00::1]", false)]
    [InlineData("ftp://example.com", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("not a url", false)]
    [InlineData(null, false)]
    public void IsAllowedUrl_ShouldOnlyAcceptPublicHttpTargets(string? url, bool expected) =>
        WebhookTargetGuard.IsAllowedUrl(url, allowPrivateNetworks: false).Should().Be(expected);

    [Fact]
    public async Task Handler_ShouldRefuseNamesResolvingToPrivateAddresses()
    {
        using var client = new HttpClient(WebhookTargetGuard.CreateHandler(allowPrivateNetworks: false));

        var act = () => client.GetAsync("http://localhost:1/");

        (await act.Should().ThrowAsync<HttpRequestException>()).WithMessage("*non-public*");
    }
}
