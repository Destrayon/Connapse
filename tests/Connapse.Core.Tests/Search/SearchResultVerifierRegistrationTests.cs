using Connapse.Core.Interfaces;
using Connapse.Search;
using Connapse.Search.Extensions;
using Connapse.Storage.CloudScope;
using Connapse.Storage.Data;
using Connapse.Storage.Extensions;
using Connapse.Storage.Vectors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Connapse.Core.Tests.Search;

/// <summary>
/// The search layer brings a pass-through default for the check on each result, and the storage layer's
/// real check replaces it whichever layer is registered first. If the default won, search would return
/// hits the searcher may not read.
/// </summary>
[Trait("Category", "Unit")]
public class SearchResultVerifierRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddConnapseStorage_WithSearchInEitherOrder_StorageCheckWins(bool storageFirst)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // The storage check also reads what the identity layer and the web host supply.
        services.AddSingleton(Substitute.For<IDataProtectionProvider>());
        services.AddSingleton(Substitute.For<IAzureIdentityLinkReader>());
        services.AddSingleton(Substitute.For<IAtlassianIdentityLinkReader>());
        if (storageFirst)
        {
            AddStorage(services);
            services.AddKnowledgeSearch();
        }
        else
        {
            services.AddKnowledgeSearch();
            AddStorage(services);
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<ISearchResultVerifier>()
            .Should().BeOfType<CompositeSearchResultVerifier>();
    }

    [Fact]
    public async Task SearchAsync_WithoutStorageLayer_ReturnsHitsThroughTheDefaultCheck()
    {
        var store = Substitute.For<IVectorStore>();
        store.SearchAsync(default!, default, default, default!, default).ReturnsForAnyArgs(
        [
            new VectorSearchResult("best", 0.9f, []),
            new VectorSearchResult("second", 0.5f, []),
        ]);
        var embedder = Substitute.For<IEmbeddingProvider>();
        embedder.EmbedAsync(default!, default, default).ReturnsForAnyArgs([1f, 0f]);

        // Only what the search services themselves read is supplied; AddConnapseStorage is never called.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<EmbeddingSettings>(s => s.Model = "text-embedding-3-small");
        services.AddDbContext<KnowledgeDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddSingleton(store);
        services.AddSingleton(embedder);
        services.AddSingleton(Substitute.For<VectorModelDiscovery>(
            Substitute.For<IDbContextFactory<KnowledgeDbContext>>(), NullLogger<VectorModelDiscovery>.Instance));
        services.AddKnowledgeSearch();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        SearchResult result = await scope.ServiceProvider.GetRequiredService<IKnowledgeSearch>()
            .SearchAsync("question", new SearchOptions(Mode: SearchMode.Semantic));

        scope.ServiceProvider.GetRequiredService<ISearchResultVerifier>().Should().BeOfType<NoOpSearchResultVerifier>();
        result.Hits.Select(h => h.ChunkId).Should().Equal("best", "second");
    }

    private static void AddStorage(IServiceCollection services) =>
        services.AddConnapseStorage(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=unused;Username=u;Password=p",
            })
            .Build());
}
