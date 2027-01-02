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
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Connapse.Integration.Tests.Memory;

/// <summary>
/// CON-373's speed bar (<c>eval/pass-bars.md</c>): on a space of 5,000 facts that cite 500 documents, a recall by words
/// takes under 150 ms at p95, for a caller who sees every fact and for one who sees half.
/// </summary>
[Trait("Category", "Gate")]
[Collection("Integration Tests")]
public class MemoryWordsGateTests(SharedWebAppFixture fixture, ITestOutputHelper output)
{
    private const int Facts = 5_000;
    private const int Documents = 500;
    private const int Recalls = 20;
    private static readonly TimeSpan P95Limit = TimeSpan.FromMilliseconds(150);
    private static readonly string[] Attributes =
        ["status", "owner", "database", "deploy target", "tech lead", "runtime", "repo", "on-call rotation", "region", "kind"];

    private sealed class Access(HashSet<string> readable) : IDocumentAccess
    {
        public Task<IReadOnlySet<string>> ReadableAsync(Guid? userId, IReadOnlyCollection<string> documentIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<string>>(documentIds.Where(readable.Contains).ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Recall_ByWordsOnFiveThousandFacts_AnswersWithinTheBar()
    {
        await using AsyncServiceScope scope = fixture.Factory.Services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<KnowledgeDbContext>>();
        string[] documents = [.. Enumerable.Range(0, Documents).Select(_ => Guid.NewGuid().ToString())];
        Guid space = Guid.NewGuid(), second = Guid.NewGuid(), third = Guid.NewGuid();
        await using (KnowledgeDbContext db = await factory.CreateDbContextAsync())
        {
            foreach ((Guid id, int facts) in new[] { (space, Facts), (second, Facts / 10), (third, Facts / 10) })
            {
                db.Containers.Add(new ContainerEntity { Id = id, Name = $"words-gate-{id:N}", Kind = ContainerKind.Memory });
                db.MemoryFacts.AddRange(Enumerable.Range(0, facts).Select(i => Fact(id, i, documents[i % Documents])));
            }
            await db.SaveChangesAsync();
            // Autovacuum does this within a minute or so; done here, each run measures the same query plans.
            await db.Database.ExecuteSqlRawAsync("ANALYZE memory_facts; ANALYZE memory_fact_sources");
        }

        List<string> late = [];
        MemoryCaller caller = new(Guid.NewGuid(), null, null);
        foreach ((string who, IEnumerable<string> readable) in new[] { ("all", documents), ("half", documents.Where((_, i) => i % 2 == 0)) })
        {
            var service = new MemoryService(new PostgresMemoryStore(factory, TimeProvider.System), new Access([.. readable]),
                Substitute.For<ILinkIndex>(), Substitute.For<IAuditLogger>(), NullLogger<MemoryService>.Instance);
            foreach (bool match in new[] { true, false })
            {
                string Ask(int i) => match ? $"who owns the {Attributes[i % Attributes.Length]} of service {i * 3}?" : $"servize regiom zzyzx{i}";
                await TimeAsync($"one space, sees {who}, words match: {match}", async i =>
                    (await service.ListAsync(space, new MemoryFactFilter(Text: Ask(i)), MemoryFactSort.Relevance, null, 10, caller)).Facts.Count);
                await TimeAsync($"one space at a date, sees {who}, words match: {match}", async i =>
                    (await service.RecallAsync(new MemoryQuery(space, Ask(i), AsOf: DateTimeOffset.UtcNow), caller)).Facts.Count, finds: match);
                await TimeAsync($"three spaces, sees {who}, words match: {match}", async i =>
                    (await service.RecallAsync(new MemoryQuery(Guid.Empty, Ask(i), ContainerIds: [space, second, third]), caller)).Facts.Count, finds: match);
            }
        }
        late.Should().BeEmpty();

        async Task TimeAsync(string name, Func<int, Task<int>> recall, bool finds = true)
        {
            for (int i = 0; i < 2; i++)
                await recall(i);
            List<TimeSpan> times = [];
            for (int i = 0; i < Recalls; i++)
            {
                var timer = Stopwatch.StartNew();
                int found = await recall(i);
                times.Add(timer.Elapsed);
                (found > 0).Should().Be(finds, name);
            }
            times.Sort();
            TimeSpan p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
            output.WriteLine($"{name}: p95 {p95.TotalMilliseconds:F1} ms, median {times[times.Count / 2].TotalMilliseconds:F1} ms");
            if (p95 >= P95Limit)
                late.Add($"{name}: p95 {p95.TotalMilliseconds:F1} ms");
        }
    }

    private static MemoryFactEntity Fact(Guid space, int i, string document)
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
            Sources = [new MemoryFactSourceEntity { FactId = id, Ordinal = 0, Kind = (short)MemorySourceKind.Document, Ref = document }],
        };
    }
}
