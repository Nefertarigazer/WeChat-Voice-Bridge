using System.Net;
using System.Text;
using System.Text.Json;
using VoiceBridge.Core;
using VoiceBridge.FishAudio;

namespace VoiceBridge.Tests;

public sealed class FishModelSourceTests
{
    [Fact]
    public void OpenApiEnumIsTheMachineReadableAcceptList()
    {
        var json = """{"paths":{"/v1/tts":{"post":{"parameters":[{"name":"model","schema":{"enum":["s3-pro","s2.1-pro","s1","s2.1-pro"]}},{"name":"other","schema":{"enum":["nope"]}}]}}}}""";
        Assert.Equal(new[] { "s3-pro", "s2.1-pro", "s1" }, FishModelSource.ParseOpenApiModels(json));
        Assert.Empty(FishModelSource.ParseOpenApiModels(null));
        Assert.Empty(FishModelSource.ParseOpenApiModels("{"));
        Assert.Empty(FishModelSource.ParseOpenApiModels("{}"));
    }

    [Fact]
    public void PricingTableListsTheModelsTheOfficialDocsOffer()
    {
        var markdown = string.Join("\n", new[]
        {
            "# Pricing",
            "### Text-to-Speech (TTS) Models",
            "",
            "| Model Name | Price |",
            "| --- | --- |",
            "| `s3-pro` | $15.00 |",
            "| `s3-pro-free` | Free |",
            "| `drama-3` | $15.00 |",
            "",
            "### Speech-to-Text (STT) Models",
            "",
            "| `asr-only` |",
        });
        Assert.Equal(new[] { "s3-pro", "s3-pro-free", "drama-3" }, FishModelSource.ParsePricingModels(markdown));
    }

    [Fact]
    public void DeprecationPageHidesTheRetiredModels()
    {
        var markdown = string.Join("\n", new[]
        {
            "# Models",
            "## Deprecated Models",
            "",
            "* **s1** - retires on 2026-12-31.",
            "* **s2.1-pro-free** - is replaced by `s3-pro-free`.",
            "",
            "## Other Notes",
            "`keep-me` is fine.",
        });
        Assert.Equal(new[] { "s1", "s2.1-pro-free" }, FishModelSource.ParseDeprecatedModels(markdown));
    }

    [Fact]
    public void DeprecationBulletsHideTheRetiredModelButNotItsReplacement()
    {
        var markdown = string.Join("\n", new[]
        {
            "## Deprecated Models",
            "",
            "* **s1** - S1 is deprecated; requests that specify `s1` are served by `s3-pro`.",
            "* **s2.1-pro-free** - The free `s2.1-pro-free` model is replaced by `s3-pro-free`.",
            "",
            "> [!NOTE]",
            "> We recommend using **`s3-pro`** for new projects.",
            "",
            "## Other Notes",
            "`keep-me` is fine.",
        });
        var retired = FishModelSource.ParseDeprecatedModels(markdown);
        Assert.Equal(new[] { "s1", "s2.1-pro-free" }, retired);
        Assert.DoesNotContain("s3-pro", retired);
        Assert.DoesNotContain("s3-pro-free", retired);
    }

    [Fact]
    public void MergeOffersPricingAndHidesRetiredButKeepsOldSettingsReadable()
    {
        var snapshot = FishModelSource.Merge(
            ["s3-pro", "s2.1-pro", "s2.1-pro-free"],
            ["s3-pro-free", "s3-pro", "drama-3"],
            ["s2.1-pro-free", "s1"],
            null,
            DateTimeOffset.UtcNow)!;
        Assert.Equal(new[] { "s3-pro-free", "s3-pro", "drama-3" }, snapshot.Offered.Select(model => model.Id));
        Assert.Contains("s2.1-pro", snapshot.Accepted);
        Assert.Contains("s3-pro-free", snapshot.Accepted);
        Assert.Contains("s1", snapshot.Retired);
        Assert.Contains("s2.1-pro-free", snapshot.Retired);
        Assert.DoesNotContain("s2.1-pro-free", snapshot.Offered.Select(model => model.Id));
    }

    [Fact]
    public void MergeFallsBackToTheOpenApiAndDefaultsWhenPricingIsEmpty()
    {
        var snapshot = FishModelSource.Merge(
            ["s2.1-pro"],
            [],
            ["s2.1-pro-free", "s3-pro-free"],
            null,
            DateTimeOffset.UtcNow)!;
        Assert.Contains("s2.1-pro", snapshot.Offered.Select(model => model.Id));
        Assert.DoesNotContain("s2.1-pro-free", snapshot.Offered.Select(model => model.Id));
        Assert.DoesNotContain("s3-pro-free", snapshot.Offered.Select(model => model.Id));
    }

    [Fact]
    public void RetiredSpeechToTextModelsNeverBecomeTtsCandidates()
    {
        var snapshot = FishModelSource.Merge(
            ["s3-pro-free"], ["s3-pro-free"], ["s1", "transcribe-1"], null, DateTimeOffset.UtcNow)!;
        Assert.Contains("s1", snapshot.Accepted);
        Assert.DoesNotContain("transcribe-1", snapshot.Accepted);
        Assert.Contains("transcribe-1", snapshot.Retired);
        Assert.Equal(new[] { "s3-pro-free" }, snapshot.Offered.Select(model => model.Id));
    }

    [Fact]
    public async Task FetchMergesTheThreeOfficialDocuments()
    {
        var requests = new List<string>();
        static HttpResponseMessage Ok(string body, string type) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };
        using var http = new HttpClient(new FakeHandler(request =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return request.RequestUri.AbsoluteUri switch
            {
                FishModelSource.OpenApiUrl => Ok("""{"paths":{"/v1/tts":{"post":{"parameters":[{"name":"model","schema":{"enum":["s3-pro","s2.1-pro"]}}]}}}}""", "application/json"),
                FishModelSource.PricingUrl => Ok(string.Join("\n", new[]
                {
                    "### Text-to-Speech (TTS) Models",
                    "| Model Name |",
                    "| --- |",
                    "| `s3-pro-free` |",
                    "| `s3-pro` |",
                    "| `drama-3` |",
                }), "text/markdown"),
                FishModelSource.DeprecationsUrl => Ok(string.Join("\n", new[]
                {
                    "## Deprecated Models",
                    "`s1`",
                }), "text/markdown"),
                _ => Ok("", "text/plain"),
            };
        }));
        var snapshot = await FishModelSource.FetchAsync(http, null, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(new[] { "s3-pro-free", "s3-pro", "drama-3" }, snapshot!.Offered.Select(model => model.Id));
        Assert.Contains("s2.1-pro", snapshot.Accepted);
        Assert.Contains("s1", snapshot.Retired);
        Assert.Equal(3, requests.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task FetchStaysUsableWhenTheNetworkFails()
    {
        using var http = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.Null(await FishModelSource.FetchAsync(http, null, CancellationToken.None));
    }

    [Fact]
    public void CacheRoundTripsAndIgnoresBrokenFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "voicebridge-fish-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "fish-models.json");
        try
        {
            var snapshot = FishModelCatalog.Build(
                ["s3-pro-free", "s3-pro"],
                ["s3-pro-free", "s3-pro", "s2.1-pro-free"],
                ["s2.1-pro-free"],
                DateTimeOffset.UtcNow)!;
            FishModelCache.Write(path, snapshot);
            var loaded = FishModelCache.TryRead(path);
            Assert.NotNull(loaded);
            Assert.Equal(snapshot.Offered.Select(model => model.Id), loaded!.Offered.Select(model => model.Id));
            Assert.Contains("s2.1-pro-free", loaded!.Accepted);

            File.WriteAllText(path, "not json");
            Assert.Null(FishModelCache.TryRead(path));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BuildSupportsFreeLegacyAndRetiredModels()
    {
        var snapshot = FishModelCatalog.Build(
            ["s2.1-pro-free", "s2.1-pro", "s3-pro-free"],
            ["s2.1-pro-free", "s2.1-pro", "s3-pro-free"],
            ["s2.1-pro"],
            DateTimeOffset.UtcNow)!;
        Assert.Equal(new[] { "s3-pro-free" }, snapshot.Offered.Select(model => model.Id));
        Assert.Contains("s2.1-pro", snapshot.Retired);
        Assert.True(FishModelCatalog.IsAccepted("s2.1-pro-free"));
        Assert.True(FishModelCatalog.IsFree("s2.1-pro-free"));
        Assert.True(FishModelCatalog.CheckedFor("s3-pro-free"));
        Assert.False(FishModelCatalog.IsFree("drama-3"));
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }
}
