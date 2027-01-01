using System.Collections.Concurrent;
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

namespace Connapse.Integration.Tests.Memory;

/// <summary>
/// CON-372 against the real store, with an embedding provider that places texts by topic: a recall by meaning finds facts
/// that share no word with the question, and never returns, counts, embeds or keeps a fact its caller can't see.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Integration Tests")]
public sealed class MemoryMeaningTests(SharedWebAppFixture fixture) : IDisposable
{
    private readonly IServiceScope scope = fixture.Factory.Services.CreateScope();

    public void Dispose() => scope.Dispose();

    private const string Question = "what keeps our records?";

    private static readonly MemoryCaller Me = new(Guid.NewGuid(), null, null);

    /// <summary>Texts about storage point one way, everything else another, with the model's dimensions.</summary>
    private sealed class TopicProvider(int dimensions = 3) : IEmbeddingProvider
    {
        public ConcurrentBag<string> Documents { get; } = [];
        public bool Down { get; set; }
        public int Dimensions => dimensions;
        public string ModelId => "topics";

        public Task<float[]> EmbedAsync(string text, EmbeddingInputType inputType, CancellationToken ct = default) =>
            Down ? throw new HttpRequestException("down") : Task.FromResult(Place(text));

        public Task<IReadOnlyList<float[]>> EmbedBatchAsync(IEnumerable<string> texts, EmbeddingInputType inputType, CancellationToken ct = default)
        {
            List<string> all = [.. texts];
            all.ForEach(Documents.Add);
            return Task.FromResult<IReadOnlyList<float[]>>([.. all.Select(Place)]);
        }

        private float[] Place(string text)
        {
            float[] at = new float[dimensions];
            at[text.Contains("PostgreSQL", StringComparison.Ordinal) || text.Contains("records", StringComparison.Ordinal) ? 0 : 1] = 1;
            at[2] = text.Length / 1000f;
            return at;
        }
    }

    private sealed class Access(params string[] readable) : IDocumentAccess
    {
        public bool Fail { get; set; }

        public Task<IReadOnlySet<string>> ReadableAsync(Guid? userId, IReadOnlyCollection<string> documentIds, CancellationToken ct = default) =>
            Fail ? throw new InvalidOperationException("access check down")
            : Task.FromResult<IReadOnlySet<string>>(documentIds.Where(readable.Contains).ToHashSet(StringComparer.Ordinal));
    }

    private IDbContextFactory<KnowledgeDbContext> Factory => scope.ServiceProvider.GetRequiredService<IDbContextFactory<KnowledgeDbContext>>();

    private PostgresMemoryStore Store => new(Factory, TimeProvider.System);

    private MemoryService Service(IEmbeddingProvider provider, IDocumentAccess? access = null, string model = "topics")
    {
        IOptionsMonitor<EmbeddingSettings> settings = Substitute.For<IOptionsMonitor<EmbeddingSettings>>();
        settings.CurrentValue.Returns(new EmbeddingSettings { Model = model });
        return new MemoryService(Store, access ?? new Access(), Substitute.For<ILinkIndex>(), Substitute.For<IAuditLogger>(),
            NullLogger<MemoryService>.Instance, new MemoryEmbedder(() => provider, settings, NullLogger<MemoryEmbedder>.Instance));
    }

    private async Task<Guid> SpaceAsync()
    {
        Guid id = Guid.NewGuid();
        await using KnowledgeDbContext db = await Factory.CreateDbContextAsync();
        db.Containers.Add(new ContainerEntity { Id = id, Name = $"meaning-{id:N}", Kind = ContainerKind.Memory });
        await db.SaveChangesAsync();
        return id;
    }

    private Task<MemoryFact> AddAsync(Guid space, string subject, string attribute, string value, MemoryCaller? author = null,
        MemoryScope audience = MemoryScope.Team, string? source = null, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        Store.AddAsync(space, new NewMemoryFact(subject, attribute, value, from, to,
            source is null ? [] : [new MemorySource(MemorySourceKind.Document, source)], null, audience), author ?? Me);

    private async Task<List<Guid>> VectorsAsync(params Guid[] facts)
    {
        await using KnowledgeDbContext db = await Factory.CreateDbContextAsync();
        return await db.MemoryFactVectors.Where(v => facts.Contains(v.FactId)).Select(v => v.FactId).ToListAsync();
    }

    private static MemoryQuery Ask(Guid space) => new(space, Text: Question, Mode: MemoryRecallMode.Meaning);

    [Fact]
    public async Task RecallAsync_QuestionSharingNoWord_FindsTheFactOnlyByMeaning()
    {
        Guid space = await SpaceAsync();
        MemoryFact wanted = await AddAsync(space, "Halcyon", "database", "PostgreSQL 15");
        await AddAsync(space, "Mistral", "colour", "blue");
        MemoryService service = Service(new TopicProvider());

        (await service.RecallAsync(Ask(space) with { Mode = MemoryRecallMode.Words }, Me)).Facts.Should().BeEmpty();
        (await VectorsAsync(wanted.Id)).Should().BeEmpty("a recall by words embeds nothing");

        MemoryRecall recall = await service.RecallAsync(Ask(space), Me);

        recall.Facts[0].Fact.Id.Should().Be(wanted.Id);
        recall.Should().Match<MemoryRecall>(r => !r.MeaningUnavailable && r.Uncompared == 0 && !r.Denied);
    }

    [Fact]
    public async Task RecallAsync_FactsTheCallerCannotSee_AreNotReturnedCountedOrEmbedded()
    {
        Guid space = await SpaceAsync();
        string hiddenDocument = Guid.NewGuid().ToString(), openDocument = Guid.NewGuid().ToString();
        MemoryCaller someone = new(Guid.NewGuid(), null, null);
        MemoryFact restricted = await AddAsync(space, "Halcyon", "database", "PostgreSQL restricted", source: hiddenDocument);
        MemoryFact personal = await AddAsync(space, "Halcyon", "store", "PostgreSQL personal", someone, MemoryScope.Personal);
        MemoryFact open = await AddAsync(space, "Mistral", "colour", "blue", source: openDocument);
        TopicProvider provider = new();

        MemoryRecall recall = await Service(provider, new Access(openDocument)).RecallAsync(Ask(space), Me);

        recall.Facts.Select(f => f.Fact.Id).Should().Equal(open.Id);
        recall.Uncompared.Should().Be(0, "a hidden fact is not counted as one still to compare");
        provider.Documents.Should().Equal("Mistral's colour is blue");

        // Embedded by someone who may see them, they still stay hidden from this caller, and change nothing it gets.
        await Service(new TopicProvider(), new Access(openDocument, hiddenDocument)).RecallAsync(Ask(space), someone);
        (await VectorsAsync(restricted.Id, personal.Id)).Should().HaveCount(2);
        MemoryRecall again = await Service(provider, new Access(openDocument)).RecallAsync(Ask(space), Me);
        again.Should().BeEquivalentTo(recall);

        (await Service(provider, new Access { Fail = true }).RecallAsync(Ask(space), Me)).Should().Be(MemoryRecall.DeniedResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecallAsync_HiddenFactsSharingTheQuestionsWords_DoNotMoveTheVisibleOnes(bool severalSpaces)
    {
        Guid space = await SpaceAsync(), other = await SpaceAsync();
        // Equally close in meaning (same topic, same length), so only the weight of the words "amber" and "cobalt" orders them.
        for (int i = 0; i < 10; i++)
            await AddAsync(space, $"Filler{i}", "height", i < 4 ? "cobalt and more words" : "nothing to see at all");
        await AddAsync(space, "Kestrel", "colour", "cobalt");
        await AddAsync(space, "Mistral", "colour", "amber1");
        MemoryQuery query = new(space, Text: "amber1 cobalt", Limit: 100, Mode: MemoryRecallMode.Meaning,
            ContainerIds: severalSpaces ? [space, other] : null);
        MemoryService service = Service(new TopicProvider());
        List<Guid> before = [.. (await service.RecallAsync(query, Me)).Facts.Select(f => f.Fact.Id)];

        string hidden = Guid.NewGuid().ToString();
        for (int i = 0; i < 40; i++)
            await AddAsync(space, $"Secret{i}", "colour", "amber1", source: hidden);

        (await service.RecallAsync(query, Me)).Facts.Select(f => f.Fact.Id).Should().Equal(before);
    }

    [Fact]
    public async Task ForgetAsync_FactWithAVector_DeletesTheVectorOfEveryVersion()
    {
        Guid space = await SpaceAsync();
        MemoryFact old = await AddAsync(space, "Halcyon", "database", "PostgreSQL 15");
        MemoryService service = Service(new TopicProvider());
        MemoryWriteResult corrected = await service.CorrectAsync(old.Id, MemoryCorrection.Wrong,
            new NewMemoryFact("Halcyon", "database", "PostgreSQL 16", null, null, null), Me, teamWriter: true);
        await service.RecallAsync(Ask(space) with { History = true }, Me);
        (await VectorsAsync(old.Id, corrected.Fact!.Id)).Should().HaveCount(2);

        await service.ForgetAsync(corrected.Fact.Id, Me, teamWriter: true);

        (await VectorsAsync(old.Id, corrected.Fact.Id)).Should().BeEmpty();
        // A vector that arrives after its fact was forgotten is dropped, not an error.
        await Store.SaveVectorsAsync("late", [(old.Id, [1f, 2f])]);
        (await VectorsAsync(old.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task RecallAsync_ModelOrItsDimensionsChange_EmbedsAgainAndComparesOnlyLikeWithLike()
    {
        Guid space = await SpaceAsync();
        MemoryFact wanted = await AddAsync(space, "Halcyon", "database", "PostgreSQL 15");
        await AddAsync(space, "Mistral", "colour", "blue");
        await Service(new TopicProvider()).RecallAsync(Ask(space), Me);

        TopicProvider wider = new(dimensions: 5), other = new();
        (await Service(wider).RecallAsync(Ask(space), Me)).Facts[0].Fact.Id.Should().Be(wanted.Id);
        (await Service(other, model: "other").RecallAsync(Ask(space), Me)).Facts[0].Fact.Id.Should().Be(wanted.Id);

        wider.Documents.Should().HaveCount(2);
        other.Documents.Should().HaveCount(2);
    }

    [Fact]
    public async Task RecallAsync_MoreFactsThanOneRecallEmbeds_SaysHowManyAreLeftAndFinishesNextTime()
    {
        Guid space = await SpaceAsync();
        const int left = 5;
        await using (KnowledgeDbContext db = await Factory.CreateDbContextAsync())
        {
            db.MemoryFacts.AddRange(Enumerable.Range(0, MemoryEmbedder.MaxFactsPerRecall + left).Select(i =>
            {
                Guid id = Guid.NewGuid();
                return new MemoryFactEntity
                {
                    Id = id,
                    ChainId = id,
                    ContainerId = space,
                    Subject = $"Thing {i}",
                    Attribute = "colour",
                    Value = i == 0 ? "records are blue" : "blue",
                    Scope = (short)MemoryScope.Team,
                    RecordedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
                };
            }));
            await db.SaveChangesAsync();
        }
        MemoryService service = Service(new TopicProvider());

        MemoryRecall first = await service.RecallAsync(Ask(space), Me);

        first.Uncompared.Should().Be(left);
        first.Facts.Select(f => f.Fact.Subject).Should().Contain("Thing 0", "it has no vector yet, but its words match");
        (await service.RecallAsync(Ask(space), Me)).Uncompared.Should().Be(0);
    }

    [Fact]
    public async Task RecallAsync_ProviderDown_MatchesByWordsAndSaysSo()
    {
        Guid space = await SpaceAsync();
        MemoryFact shares = await AddAsync(space, "Archive", "records", "kept seven years");

        MemoryRecall recall = await Service(new TopicProvider { Down = true }).RecallAsync(Ask(space), Me);

        recall.MeaningUnavailable.Should().BeTrue();
        recall.Facts.Select(f => f.Fact.Id).Should().Equal(shares.Id);
    }

    [Fact]
    public async Task RecallAsync_SeveralSpacesAPastDateOrASubject_KeepsTheFilters()
    {
        Guid first = await SpaceAsync(), second = await SpaceAsync(), third = await SpaceAsync();
        DateTimeOffset march = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        MemoryFact ended = await AddAsync(first, "Halcyon", "database", "PostgreSQL 14", to: march);
        MemoryFact now = await AddAsync(second, "Kestrel", "database", "PostgreSQL 16", from: march);
        await AddAsync(third, "Osprey", "database", "PostgreSQL 17");
        MemoryQuery both = Ask(first) with { ContainerIds = [first, second] };
        MemoryService service = Service(new TopicProvider());

        (await Found(both)).Should().Equal(now.Id);
        (await Found(both with { AsOf = march.AddDays(-1) })).Should().Equal(ended.Id);
        (await Found(both with { History = true })).Should().BeEquivalentTo([ended.Id, now.Id]);
        (await Found(both with { History = true, Subject = "halcyon" })).Should().Equal(ended.Id);
        (await Found(both with { History = true, Limit = 1 })).Should().HaveCount(1);

        async Task<IEnumerable<Guid>> Found(MemoryQuery query) => (await service.RecallAsync(query, Me)).Facts.Select(f => f.Fact.Id);
    }
}
