using System.Net;
using System.Text.Json;

namespace EverDefault.Next.Tests;

public sealed class ReleaseCheckTests
{
    private sealed class Fake(Func<int, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.github.com/repos/bei-114/EverDefault-Next/releases?per_page=100&page=" + Calls,
                request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Content);
            Assert.NotEmpty(request.Headers.UserAgent);
            return Task.FromResult(reply(Calls));
        }
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    [Theory]
    [InlineData("3.0.0-preview.4", "v3.0.0-preview.10", true, true)]
    [InlineData("3.0.0-preview.10", "3.0.0-preview.9", false, true)]
    [InlineData("3.0.0-preview.4", "v3.0.0", true, false)]
    [InlineData("3.0.0", "3.0.0-rc.9", false, true)]
    [InlineData("3.0.0", "3.1.0-preview.1", true, true)]
    [InlineData("3.0.0-preview.4+abc", "v3.0.0-preview.4+def", false, true)]
    [InlineData("3.0.0-preview.4", "3.0.0-preview.4.1", true, true)]
    [InlineData("3.2.0", "3.10.0", true, false)]
    public async Task ComparesReleaseAndPrereleaseIdentifiers(string current, string published, bool update, bool preview)
    {
        using var fake = new Fake(_ => Json(JsonSerializer.Serialize(new[] { new { tag_name = published } })));
        var result = await ReleaseCheck.CheckAsync(current, handler: fake);
        Assert.Equal(update, result.UpdateAvailable);
        Assert.Equal(preview, result.IsPreview);
        Assert.Equal(1, fake.Calls);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"draft":true,"tag_name":"v4.0.0"}]""")]
    public async Task EmptyOrDraftOnlyListsAreNotTreatedAsUpToDate(string response)
    {
        using var fake = new Fake(_ => Json(response));
        var result = await ReleaseCheck.CheckAsync("3.0.0", handler: fake);
        Assert.Null(result.Latest);
        Assert.False(result.UpdateAvailable);
        Assert.Contains("尚无公开发行版", result.Message);
    }

    [Fact]
    public async Task ChoosesHighestPublishedTagAndNeverFollowsResponseUrls()
    {
        using var fake = new Fake(page =>
        {
            if (page == 2) return Json("""[{"tag_name":"v4.0.0","prerelease":true},{"tag_name":"v1.0.0"}]""");
            var response = Json("""
                [{"tag_name":"v3.1.0","html_url":"https://example.invalid/a"},
                 {"tag_name":"v9.0.0","draft":true},{"tag_name":"unknown"},
                 {"tag_name":"v8.0.0-preview.01"},{"tag_name":"v4.0.0-beta.1"}]
                """);
            response.Headers.Add("Link", "<https://example.invalid/b>; rel=\"next\"");
            return response;
        });
        var result = await ReleaseCheck.CheckAsync("3.0.0", handler: fake);
        Assert.Equal("4.0.0", result.Latest);
        Assert.True(result.IsPreview);
        Assert.True(result.UpdateAvailable);
        Assert.Equal(2, fake.Calls);
    }

    [Fact]
    public async Task InvalidLabelsAreNotReportedAsNoUpdates()
    {
        using var fake = new Fake(_ => Json("""[{"tag_name":"v3.2"},{"tag_name":"v1.0.0-\n"}]"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReleaseCheck.CheckAsync("3.0.0", handler: fake));
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task UnsuccessfulRequestsDoNotReissueOrOpenAnything(HttpStatusCode code)
    {
        using var fake = new Fake(_ => new HttpResponseMessage(code));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => ReleaseCheck.CheckAsync("3.0.0", handler: fake));
        Assert.Equal(code, error.StatusCode);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task CancellationDoesNotStartAnotherRequest()
    {
        using var fake = new Fake(_ => Json("[]"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReleaseCheck.CheckAsync("3.0.0", cancellation.Token, fake));
        Assert.Equal(0, fake.Calls);
    }
}
