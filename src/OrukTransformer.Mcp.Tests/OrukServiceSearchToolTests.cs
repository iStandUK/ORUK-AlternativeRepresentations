using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OrukApiClient;
using OrukTransformer.Mcp.Config;
using OrukTransformer.Mcp.Taxonomy;
using OrukTransformer.Mcp.Tools;

namespace OrukTransformer.Mcp.Tests;

public class OrukServiceSearchToolTests
{
    private const string OpenSessions = "https://opensessions.io/api/rpde/OpenReferralFeed/services";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchServices_OpenSessions_UsesDetailCostsOnlyForMatchingSummaries(bool freeOnly)
    {
        var handler = new FeedHandler("""
            [
              {"id":"skip","name":"Chess"},
              {"id":"paid","name":"Pregnancy Yoga"},
              {"id":"free","name":"Yoga"},
              {"id":"mixed","name":"Yoga","cost_options":[{"amount":0},{"amount":5}]},
              {"id":"unknown","name":"Yoga"},
              {"id":"missingAmount","name":"Yoga","cost_options":[{"amount":0},{}]}
            ]
            """);
        var tool = CreateTool(handler);

        using var doc = JsonDocument.Parse(await tool.SearchServices("yoga", freeOnly: freeOnly));
        var results = doc.RootElement.GetProperty("services").EnumerateArray()
            .ToDictionary(s => s.GetProperty("id").GetString()!);

        Assert.True(results["free"].GetProperty("free").GetBoolean());
        if (freeOnly)
        {
            Assert.Single(results);
        }
        else
        {
            Assert.False(results["paid"].GetProperty("free").GetBoolean());
            Assert.False(results["mixed"].GetProperty("free").GetBoolean());
            Assert.False(results["unknown"].TryGetProperty("free", out _));
            Assert.False(results["missingAmount"].TryGetProperty("free", out _));
        }
        Assert.Equal(["paid", "free", "unknown"], handler.Details);
    }

    [Fact]
    public async Task SearchServices_FreeOnly_BoundsDetailRequestsAndReusesDuplicateResults()
    {
        var handler = new FeedHandler("""
            [
              {"id":"paid","name":"Yoga"},
              {"id":"paid","name":"Yoga"},
              {"id":"unknown","name":"Yoga"},
              {"id":"free","name":"Yoga"}
            ]
            """);
        var tool = CreateTool(handler, limit: 2);

        using var doc = JsonDocument.Parse(await tool.SearchServices("yoga", freeOnly: true));

        Assert.Empty(doc.RootElement.GetProperty("services").EnumerateArray());
        Assert.Equal(["paid", "unknown"], handler.Details);
    }

    [Fact]
    public async Task SearchServices_DetailTimeout_KeepsResultsWithoutGuessingPrices()
    {
        var handler = new FeedHandler("""
            [{"id":"timeout","name":"Yoga"},{"id":"paid","name":"Yoga"}]
            """);
        var tool = CreateTool(handler);

        using var doc = JsonDocument.Parse(await tool.SearchServices("yoga"));
        var results = doc.RootElement.GetProperty("services");

        Assert.Equal(2, results.GetArrayLength());
        Assert.All(results.EnumerateArray(), s => Assert.False(s.TryGetProperty("free", out _)));
        Assert.Equal(["timeout"], handler.Details);
    }

    [Fact]
    public async Task SearchServices_OtherFeeds_UseInlineCostsWithoutRequestingDetails()
    {
        var handler = new FeedHandler("""
            [
              {"id":"unspecified","name":"Yoga"},
              {"id":"zero","name":"Yoga","cost_options":[{"amount":0}]},
              {"id":"paid","name":"Yoga","cost_options":[{"amount":1}]}
            ]
            """);
        var tool = CreateTool(handler, url: "https://example.org/services");

        using var doc = JsonDocument.Parse(await tool.SearchServices("yoga", freeOnly: true));
        var results = doc.RootElement.GetProperty("services").EnumerateArray();

        Assert.Equal(["unspecified", "zero"], results.Select(s => s.GetProperty("id").GetString()));
        Assert.Empty(handler.Details);
    }

    private static OrukServiceSearchTool CreateTool(FeedHandler handler, int limit = 20, string url = OpenSessions)
    {
        var client = new OrukServiceClient(new HttpClient(handler),
            NullLogger<OrukServiceClient>.Instance, Substitute.For<IPostcodeGeocoder>());
        var registry = Substitute.For<IFeedRegistry>();
        registry.Feeds.Returns([new FeedDefinition(new Uri(url))]);
        return new OrukServiceSearchTool(client, Substitute.For<ITaxonomyCache>(),
            Options.Create(new McpOptions { MaxResultsPerQuery = limit }), registry,
            NullLogger<OrukServiceSearchTool>.Instance);
    }

    private sealed class FeedHandler(string contents) : HttpMessageHandler
    {
        public List<string> Details { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var id = request.RequestUri!.Segments[^1];
            if (id != "services") Details.Add(id);
            var json = id switch
            {
                "services" => $$"""{"last_page":true,"contents":{{contents}}}""",
                "paid" => """{"id":"paid","cost_Options":[{"amount":12.30}]}""",
                "free" => """{"id":"free","cost_Options":[{"amount":0}]}""",
                "timeout" => throw new TaskCanceledException(),
                _ => null
            };
            return Task.FromResult(json is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
