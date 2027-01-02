using Connapse.Core;
using Connapse.Core.Interfaces;
using Connapse.Storage.Memory;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.Extensions;
using Xunit;

namespace Connapse.Storage.Tests.Memory;

/// <summary>CON-372: what a recall by meaning embeds, and what it does when the embedding provider can't answer.</summary>
[Trait("Category", "Unit")]
public class MemoryEmbedderTests
{
    private static readonly MemoryQuery Question = new(Guid.NewGuid(), Text: "who leads it?", Mode: MemoryRecallMode.Meaning);
    private static readonly MemoryCaller Caller = new(Guid.NewGuid(), null, null);
    private static readonly MemoryViewer Viewer = new(Caller, new HashSet<MemorySource>());
    private static readonly EmbeddingSettings Settings = new() { Model = "nomic-embed-text" };

    private readonly IMemoryStore store = Substitute.For<IMemoryStore>();
    private readonly IEmbeddingProvider provider = Substitute.For<IEmbeddingProvider>();

    public MemoryEmbedderTests()
    {
        provider.EmbedAsync(default!, default, default).ReturnsForAnyArgs([1f, 0f]);
        provider.EmbedBatchAsync([], default, default).ReturnsForAnyArgs(c =>
            (IReadOnlyList<float[]>)[.. c.Arg<IEnumerable<string>>().Select(_ => new[] { 0f, 1f })]);
        store.WithoutVectorAsync(default!, default!, default!, default, default).ReturnsForAnyArgs([]);
        store.ClosestAsync(default!, default!, default!, default!, default, default).ReturnsForAnyArgs(new MemoryClosest([], 3));
    }

    private MemoryEmbedder Embedder(Func<IEmbeddingProvider>? make = null, TimeSpan? budget = null)
    {
        IOptionsMonitor<EmbeddingSettings> settings = Substitute.For<IOptionsMonitor<EmbeddingSettings>>();
        settings.CurrentValue.Returns(Settings);
        return new MemoryEmbedder(make ?? (() => provider), settings, NullLogger<MemoryEmbedder>.Instance)
        {
            QuestionBudget = budget ?? TimeSpan.FromSeconds(10),
            FactsBudget = budget ?? TimeSpan.FromSeconds(20),
        };
    }

    private List<MemoryFactText> Missing(int count)
    {
        List<MemoryFactText> missing = [.. Enumerable.Range(0, count).Select(i => new MemoryFactText(Guid.NewGuid(), "Halcyon", "tech lead", $"Person {i}"))];
        store.WithoutVectorAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(c => [.. missing.Take(c.Arg<int>())]);
        store.SaveVectorsAsync(default!, default!, default).ReturnsForAnyArgs(Task.CompletedTask).AndDoes(c =>
        {
            HashSet<Guid> saved = [.. c.Arg<IReadOnlyList<(Guid FactId, float[] Embedding)>>().Select(v => v.FactId)];
            missing.RemoveAll(f => saved.Contains(f.Id));
        });
        return missing;
    }

    [Fact]
    public async Task ClosestAsync_FactsWithoutAVector_AreEmbeddedAsDocumentsInBatchesAndSaved()
    {
        Missing(MemoryEmbedder.BatchSize + 1);

        MemoryClosest? closest = await Embedder().ClosestAsync(store, Question, Viewer, 10, default);

        closest!.Uncompared.Should().Be(3);
        string model = $"{EmbeddingIdentity.For(Settings)}/2";
        await provider.Received(1).EmbedAsync("who leads it?", EmbeddingInputType.Query, Arg.Any<CancellationToken>());
        await provider.Received(1).EmbedBatchAsync(
            Arg.Is<IEnumerable<string>>(t => t.Count() == MemoryEmbedder.BatchSize && t.First() == "Halcyon's tech lead is Person 0"),
            EmbeddingInputType.Document, Arg.Any<CancellationToken>());
        await store.Received(1).SaveVectorsAsync(model, Arg.Is<IReadOnlyList<(Guid, float[])>>(v => v.Count == MemoryEmbedder.BatchSize), Arg.Any<CancellationToken>());
        await store.Received(1).SaveVectorsAsync(model, Arg.Is<IReadOnlyList<(Guid, float[])>>(v => v.Count == 1), Arg.Any<CancellationToken>());
        await store.Received().WithoutVectorAsync(Question, Viewer, model, MemoryEmbedder.BatchSize, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ClosestAsync_MoreFactsThanTheLimit_EmbedsOnlyTheLimit()
    {
        List<MemoryFactText> missing = Missing(MemoryEmbedder.MaxFactsPerRecall + 7);

        await Embedder().ClosestAsync(store, Question, Viewer, 10, default);

        missing.Should().HaveCount(7);
    }

    [Fact]
    public async Task ClosestAsync_FactForgottenWhileAnEarlierBatchIsEmbedded_IsNotSent()
    {
        List<MemoryFactText> missing = Missing(MemoryEmbedder.BatchSize + 2);
        List<string> sent = [];
        provider.EmbedBatchAsync([], default, default).ReturnsForAnyArgs(c =>
        {
            string[] texts = [.. c.Arg<IEnumerable<string>>()];
            sent.AddRange(texts);
            missing.RemoveAll(f => f.Value == $"Person {MemoryEmbedder.BatchSize}");
            return (IReadOnlyList<float[]>)[.. texts.Select(_ => new[] { 0f, 1f })];
        });

        await Embedder().ClosestAsync(store, Question, Viewer, 10, default);

        sent.Should().HaveCount(MemoryEmbedder.BatchSize + 1).And.NotContain($"Halcyon's tech lead is Person {MemoryEmbedder.BatchSize}");
    }

    [Fact]
    public async Task ClosestAsync_ProviderIgnoresCancellation_StopsWaitingAtTheBudget()
    {
        provider.EmbedAsync(default!, default, default).ReturnsForAnyArgs(new TaskCompletionSource<float[]>().Task);
        (await Embedder(budget: TimeSpan.FromMilliseconds(50)).ClosestAsync(store, Question, Viewer, 10, default)
            .WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull();

        provider.EmbedAsync(default!, default, default).ReturnsForAnyArgs([1f, 0f]);
        provider.EmbedBatchAsync([], default, default).ReturnsForAnyArgs(new TaskCompletionSource<IReadOnlyList<float[]>>().Task);
        Missing(2);
        (await Embedder(budget: TimeSpan.FromMilliseconds(50)).ClosestAsync(store, Question, Viewer, 10, default)
            .WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
    }

    [Fact]
    public async Task ClosestAsync_EveryFactHasAVector_EmbedsOnlyTheQuestion()
    {
        await Embedder().ClosestAsync(store, Question, Viewer, 10, default);

        await provider.DidNotReceiveWithAnyArgs().EmbedBatchAsync(default!, default, default);
    }

    [Fact]
    public async Task ClosestAsync_ProviderCannotBeMadeOrFailsOrHangs_ReturnsNull()
    {
        (await Embedder(() => throw new InvalidOperationException("no key")).ClosestAsync(store, Question, Viewer, 10, default)).Should().BeNull();

        provider.EmbedAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException<float[]>(new HttpRequestException("down")));
        (await Embedder().ClosestAsync(store, Question, Viewer, 10, default)).Should().BeNull();

        provider.Configure().EmbedAsync(default!, default, default).ReturnsForAnyArgs(async c =>
        {
            await Task.Delay(Timeout.Infinite, c.Arg<CancellationToken>());
            return Array.Empty<float>();
        });
        (await Embedder(budget: TimeSpan.FromMilliseconds(50)).ClosestAsync(store, Question, Viewer, 10, default)).Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().ClosestAsync(default!, default!, default!, default!, default, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosestAsync_EmbeddingFactsFailsOrReturnsTheWrongShape_StillComparesThoseItHas(bool wrongShape)
    {
        Missing(2);
        if (wrongShape)
            provider.EmbedBatchAsync([], default, default).ReturnsForAnyArgs([[1f, 2f, 3f], [1f, 2f, 3f]]);
        else
            provider.EmbedBatchAsync([], default, default).ReturnsForAnyArgs(Task.FromException<IReadOnlyList<float[]>>(new HttpRequestException("down")));

        (await Embedder().ClosestAsync(store, Question, Viewer, 10, default)).Should().NotBeNull();

        await store.DidNotReceiveWithAnyArgs().SaveVectorsAsync(default!, default!, default);
    }

    [Fact]
    public async Task ClosestAsync_CallerCancels_Throws()
    {
        using CancellationTokenSource cancelled = new();
        provider.EmbedAsync(default!, default, default).ReturnsForAnyArgs<Task<float[]>>(_ =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        });

        Func<Task> read = () => Embedder().ClosestAsync(store, Question, Viewer, 10, cancelled.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Text_LongValue_IsCutWithoutSplittingACharacter()
    {
        string prefix = "S's a is ";
        string value = new string('x', MemoryEmbedder.MaxTextLength - prefix.Length - 1) + "😀 tail";

        string text = MemoryEmbedder.Text(new MemoryFactText(Guid.NewGuid(), "S", "a", value));

        text.Should().HaveLength(MemoryEmbedder.MaxTextLength - 1).And.EndWith("x");
    }

    [Fact]
    public void Closest_SubjectsBestFactLiftsItsOthers_AndAFactWithoutAVectorStandsInWithItsWords()
    {
        Guid space = Guid.NewGuid();
        PostgresMemoryStore.Candidate near = At("Gate", 0.2), sibling = At("gate", 0.5), other = At("Mill", 0.45), far = At("Till", 0.8), unmade = At("Ferry", null);
        Dictionary<Guid, double> words = new() { [unmade.Id] = 1 };

        PostgresMemoryStore.Closest([far, other, sibling, near, unmade], words)
            .Should().Equal(unmade.Id, near.Id, sibling.Id, other.Id, far.Id);

        PostgresMemoryStore.Candidate At(string subject, double? distance) =>
            new(Guid.NewGuid(), space, subject, DateTimeOffset.UnixEpoch, distance);
    }

    [Fact]
    public async Task RecallAsync_ByMeaningWithoutAnEmbedder_MatchesByWordsAndSaysSo()
    {
        store.CitedSourcesAsync(default, default, default).ReturnsForAnyArgs([]);
        store.VisibleAsync(default!, default!, default, default).ReturnsForAnyArgs([]);
        store.DocumentTitlesAsync(default!, default).ReturnsForAnyArgs(new Dictionary<string, string>());
        IDocumentAccess access = Substitute.For<IDocumentAccess>();
        access.ReadableAsync(default, default!, default).ReturnsForAnyArgs(new HashSet<string>());
        var service = new MemoryService(store, access, Substitute.For<ILinkIndex>(), Substitute.For<IAuditLogger>(), NullLogger<MemoryService>.Instance);

        MemoryRecall recall = await service.RecallAsync(Question, Caller);

        recall.Should().BeEquivalentTo(new MemoryRecall([], MeaningUnavailable: true));
    }
}
