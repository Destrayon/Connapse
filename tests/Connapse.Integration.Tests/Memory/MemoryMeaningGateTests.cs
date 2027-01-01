using System.Diagnostics;
using Connapse.Core;
using Connapse.Core.Interfaces;
using Connapse.Storage.Data;
using Connapse.Storage.Data.Entities;
using Connapse.Storage.Memory;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Connapse.Integration.Tests.Memory;

/// <summary>
/// CON-372's speed bar (<c>eval/pass-bars.md</c>): on a space of 5,000 facts with 768-dimension vectors, a recall by
/// meaning takes under 300 ms at p95, not counting the time the model takes to embed the question.
/// </summary>
[Trait("Category", "Gate")]
[Collection("Integration Tests")]
public class MemoryMeaningGateTests(SharedWebAppFixture fixture, ITestOutputHelper output)
{
    private const int Facts = 5_000;
    private const int Recalls = 100;
    private const int Dimensions = 768;
    private static readonly TimeSpan P95Limit = TimeSpan.FromMilliseconds(300);
    private static readonly string[] Attributes =
        ["status", "owner", "database", "deploy target", "tech lead", "runtime", "repo", "on-call rotation", "region", "kind"];

    private sealed class RandomProvider : IEmbeddingProvider
    {
        private readonly Random random = new(372);
        public int Dimensions => MemoryMeaningGateTests.Dimensions;
        public string ModelId => "random";

        public Task<float[]> EmbedAsync(string text, EmbeddingInputType inputType, CancellationToken ct = default) => Task.FromResult(Next());

        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IEnumerable<string> texts, EmbeddingInputType inputType, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<float[]>>([.. texts.Select(_ => Next())]);

        private float[] Next() => [.. Enumerable.Range(0, Dimensions).Select(_ => (float)random.NextDouble() - 0.5f)];
    }

    [Fact]
    public async Task Recall_ByMeaningOnFiveThousandFacts_AnswersWithinTheBar()
    {
        await using AsyncServiceScope scope = fixture.Factory.Services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<KnowledgeDbContext>>();
        IOptionsMonitor<EmbeddingSettings> settings = Substitute.For<IOptionsMonitor<EmbeddingSettings>>();
        settings.CurrentValue.Returns(new EmbeddingSettings { Model = "random" });
        RandomProvider provider = new();
        IDocumentAccess access = Substitute.For<IDocumentAccess>();
        access.ReadableAsync(default, default!, default).ReturnsForAnyArgs(new HashSet<string>());
        var service = new MemoryService(new PostgresMemoryStore(factory, TimeProvider.System), access, Substitute.For<ILinkIndex>(),
            Substitute.For<IAuditLogger>(), NullLogger<MemoryService>.Instance,
            new MemoryEmbedder(() => provider, settings, NullLogger<MemoryEmbedder>.Instance));
        MemoryCaller caller = new(Guid.NewGuid(), null, null);
        Guid space = Guid.NewGuid();
        await using (KnowledgeDbContext db = await factory.CreateDbContextAsync())
        {
            db.Containers.Add(new ContainerEntity { Id = space, Name = $"meaning-gate-{space:N}", Kind = ContainerKind.Memory });
            db.MemoryFacts.AddRange(Enumerable.Range(0, Facts).Select(i =>
            {
                Guid id = Guid.CreateVersion7();
                return new MemoryFactEntity
                {
                    Id = id,
                    ChainId = id,
                    ContainerId = space,
                    Subject = $"Service {i / Attributes.Length}",
                    Attribute = Attributes[i % Attributes.Length],
                    Value = $"value {i}",
                    Scope = (short)MemoryScope.Team,
                    RecordedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
                };
            }));
            await db.SaveChangesAsync();
        }

        // Each of the first recalls embeds the next facts; the last of them finds none left.
        MemoryRecall warm = new([]);
        for (int i = 0; i <= Facts / MemoryEmbedder.MaxFactsPerRecall; i++)
            warm = await service.RecallAsync(Ask(space, i), caller);
        warm.Uncompared.Should().Be(0);

        List<TimeSpan> times = [];
        for (int i = 0; i < Recalls; i++)
        {
            var timer = Stopwatch.StartNew();
            MemoryRecall recall = await service.RecallAsync(Ask(space, i), caller);
            times.Add(timer.Elapsed);
            recall.Facts.Should().HaveCount(10);
        }

        times.Sort();
        TimeSpan p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        output.WriteLine($"{Facts} facts, {Recalls} recalls by meaning: p95 {p95.TotalMilliseconds:F1} ms, median {times[times.Count / 2].TotalMilliseconds:F1} ms");
        p95.Should().BeLessThan(P95Limit);
    }

    private static MemoryQuery Ask(Guid space, int i) =>
        new(space, Text: $"who owns the {Attributes[i % Attributes.Length]} of service {i * 3}?", Mode: MemoryRecallMode.Meaning);
}
