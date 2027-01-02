using Connapse.Core;
using Connapse.Core.Interfaces;
using Connapse.Search.Code;
using Connapse.Search.Hybrid;
using Connapse.Search.Keyword;
using Connapse.Search.Links;
using Connapse.Search.Reranking;
using Connapse.Search.Vector;
using Connapse.Storage.Http;
using Connapse.Storage.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Connapse.Search.Extensions;

/// <summary>
/// Extension methods for registering search services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers all search-related services including vector search, keyword search,
    /// rerankers, and hybrid search.
    /// </summary>
    public static IServiceCollection AddKnowledgeSearch(this IServiceCollection services)
    {
        // Register individual search services
        services.AddScoped<VectorSearchService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<VectorModelCountCache>();
        services.AddScoped<KeywordSearchService>();

        // The default is no filtering, so registering the enforcement path changes nothing.
        // A deployment opts in by replacing this with a resolver that resolves something.
        services.TryAddScoped<ISearchScopeResolver, UnrestrictedScopeResolver>();

        // Register rerankers
        services.AddScoped<ISearchReranker, CrossEncoderReranker>();
        services.AddSingleton<RerankerAvailability>();

        // Named HttpClient for cross-encoder providers (TEI, Cohere, Jina)
        services.AddHttpClient("CrossEncoder").AddProviderResilience("cross-encoder");

        // Register hybrid search as the main IKnowledgeSearch implementation
        services.AddScoped<IKnowledgeSearch, HybridSearchService>();

        // Agent memory checks its sources with the same rule as search, so it is wired here, where that rule lives.
        services.AddScoped<UserDocumentAccess>();
        // The provider is made only when a recall by meaning needs it, so a bad embedding setting can't stop memory working.
        services.AddScoped(sp => new MemoryEmbedder(
            sp.GetRequiredService<IEmbeddingProvider>,
            sp.GetRequiredService<IOptionsMonitor<EmbeddingSettings>>(),
            sp.GetRequiredService<ILogger<MemoryEmbedder>>()));
        services.AddScoped<IMemoryService>(sp => ActivatorUtilities.CreateInstance<MemoryService>(
            sp, (IDocumentAccess)sp.GetRequiredService<UserDocumentAccess>()));
        services.AddScoped<IMemorySpaceStore>(sp => ActivatorUtilities.CreateInstance<PostgresMemorySpaceStore>(
            sp, (IDocumentAccess)sp.GetRequiredService<UserDocumentAccess>()));

        // Code tools check every file they show with search's rule, scoped to the one container or source asked about.
        services.AddScoped<ICodeTools, CodeTools>();

        // A file's links in the file browser, checked with the same rule, scoped to the file's container.
        services.AddScoped<IDocumentLinkReader, DocumentLinkReader>();

        return services;
    }
}
