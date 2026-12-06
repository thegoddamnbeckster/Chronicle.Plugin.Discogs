using System.Net;
using Chronicle.Plugin.Discogs;
using Chronicle.Plugins;

namespace Chronicle.Plugin.Discogs.Tests;

public class ClientTests
{
    [Fact]
    public async Task AKeyAndSecret_AreSentInTheAuthorizationHeader_NeverInTheAddress()
    {
        var fake = FakeDiscogs.Catalogue();
        await fake.Client(FakeDiscogs.KeyAndSecret).GetArtistAsync(166483, default);

        Assert.Equal("Discogs key=test-key, secret=test-secret", fake.Authorizations.Single());
        Assert.DoesNotContain("test-key", fake.Urls.Single());
        Assert.DoesNotContain("test-secret", fake.Urls.Single());
    }

    [Fact]
    public async Task APersonalToken_IsUsedInPreferenceToAKeyAndSecret()
    {
        var fake = FakeDiscogs.Catalogue();
        var both = new Credentials("k", "s", "tok");
        await fake.Client(both).GetArtistAsync(166483, default);

        Assert.Equal("Discogs token=tok", fake.Authorizations.Single());
    }

    [Fact]
    public async Task WithNoCredentials_NothingIsSent_AndTheOwnerIsToldWhatToEnter()
    {
        var fake = FakeDiscogs.Catalogue();
        var ex = await Assert.ThrowsAsync<PluginAuthException>(() => fake.Client(Credentials.None).GetArtistAsync(1, default));

        Assert.Equal(0, fake.Requests);
        Assert.Contains("Consumer Key", ex.Message);
        Assert.Equal("chronicle.plugin.discogs", ex.PluginId);
    }

    [Fact]
    public async Task ARejectedCredential_IsAnAuthFailure_ThatCostsOneRequestNotOnePerItem()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.Unauthorized };
        var client = fake.Client();

        await Assert.ThrowsAsync<PluginAuthException>(() => client.GetArtistAsync(1, default));
        await Assert.ThrowsAsync<PluginAuthException>(() => client.GetArtistAsync(2, default));
        await Assert.ThrowsAsync<PluginAuthException>(() => client.GetMasterAsync(3, default));

        Assert.Equal(1, fake.Requests);
    }

    [Fact]
    public async Task NewCredentials_ClearTheLatch()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.Unauthorized, FailTimes = 1 };
        var client = fake.Client();
        await Assert.ThrowsAsync<PluginAuthException>(() => client.GetArtistAsync(1, default));

        client.SetCredentials(FakeDiscogs.Token);
        Assert.Null(await client.GetArtistAsync(1, default));   // answered 404 by the stand-in: not an auth failure

        Assert.Equal(2, fake.Requests);
    }

    [Fact]
    public async Task TheSecret_IsNeverInAFailureMessage()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.Unauthorized };
        var ex = await Assert.ThrowsAsync<PluginAuthException>(() => fake.Client(new Credentials("my-key", "my-secret", "my-token")).GetArtistAsync(1, default));

        Assert.DoesNotContain("my-key", ex.Message);
        Assert.DoesNotContain("my-secret", ex.Message);
        Assert.DoesNotContain("my-token", ex.Message);
    }

    [Fact]
    public async Task ARecordThatIsNotThere_IsNull()
    {
        var fake = new FakeDiscogs();
        Assert.Null(await fake.Client().GetReleaseAsync(1, default));
    }

    [Fact]
    public async Task ARateLimit_IsThrownAsAPause_WithTheWaitDiscogsImplies()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.TooManyRequests };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => fake.Client().GetArtistAsync(1, default));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), ex.Data["RetryAfter"]);
    }

    [Fact]
    public async Task AfterARateLimit_NoFurtherRequestIsSentUntilTheWaitIsOver()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.TooManyRequests, FailTimes = 1 };
        var client = fake.Client();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetArtistAsync(1, default));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetArtistAsync(2, default));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(1, fake.Requests);

        fake.Now = fake.Now.AddSeconds(61);
        Assert.Null(await client.GetArtistAsync(2, default));
        Assert.Equal(2, fake.Requests);
    }

    [Fact]
    public async Task AServerError_IsAPause_WithItsStatus()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.BadGateway };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => fake.Client().GetArtistAsync(1, default));
        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
    }

    [Fact]
    public async Task AForbiddenRecord_IsNotACredentialFailure()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.Forbidden };
        var client = fake.Client();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetArtistAsync(1, default));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);

        fake.FailWith = null;
        Assert.Null(await client.GetArtistAsync(2, default));   // not latched
    }

    [Fact]
    public async Task AWebPageInsteadOfData_IsAPause_NotAParseCrash()
    {
        var fake = new FakeDiscogs { Body200 = "<html><body>Just a moment...</body></html>" };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => fake.Client().GetArtistAsync(1, default));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
    }

    [Fact]
    public async Task AnUnreadableAnswer_IsAPause()
    {
        var fake = new FakeDiscogs { Body200 = "{not json" };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => fake.Client().GetArtistAsync(1, default));
        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
    }

    [Fact]
    public async Task Requests_AreSpacedByTheInterval()
    {
        var fake = FakeDiscogs.Catalogue();
        var client = fake.Client(interval: TimeSpan.FromMilliseconds(1100));

        await client.GetArtistAsync(166483, default);
        await client.GetArtistAsync(166483, default);
        await client.GetArtistAsync(166483, default);

        Assert.Equal(2, fake.Delays.Count);
        Assert.All(fake.Delays, d => Assert.Equal(TimeSpan.FromMilliseconds(1100), d));
    }

    [Fact]
    public async Task ACallThatWouldHaveToWaitTooLong_IsRefusedAsARateLimit_NotSleptOn()
    {
        var fake = FakeDiscogs.Catalogue();
        var client = fake.Client(interval: TimeSpan.FromSeconds(7));

        await client.GetArtistAsync(166483, default);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetArtistAsync(166483, default));   // would wait 7 s

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.NotNull(ex.Data["RetryAfter"]);
    }

    [Fact]
    public async Task WhenDiscogsSaysTheMinuteIsAlmostUsed_TheNextRequestWaits()
    {
        var fake = FakeDiscogs.Catalogue();
        fake.Headers["X-Discogs-Ratelimit-Remaining"] = "1";
        var client = fake.Client();

        await client.GetArtistAsync(166483, default);
        await client.GetArtistAsync(166483, default);

        Assert.Single(fake.Delays);
        Assert.True(fake.Delays[0] >= TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task ASearch_EscapesWhatWasTyped()
    {
        var fake = FakeDiscogs.Catalogue();
        await fake.Client().SearchAsync("master", "AC/DC & co", "Beyoncé", "Lemonade", 5, default);

        var url = fake.Urls.Single();
        Assert.StartsWith("/database/search?type=master", url);
        Assert.Contains("q=AC/DC & co", url);
        Assert.Contains("artist=Beyoncé", url);
        Assert.Contains("release_title=Lemonade", url);
    }

    [Fact]
    public void TheFingerprint_DoesNotRevealTheSecret()
    {
        var c = new Credentials("key", "secret-value", "token-value");
        Assert.DoesNotContain("secret-value", c.Fingerprint);
        Assert.DoesNotContain("token-value", c.Fingerprint);
        Assert.NotEqual(c.Fingerprint, new Credentials("key", "other", "token-value").Fingerprint);
    }
}
