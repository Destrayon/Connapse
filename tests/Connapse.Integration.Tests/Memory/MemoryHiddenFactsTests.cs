using Connapse.Core;
using Connapse.Storage.Data;
using Connapse.Storage.Data.Entities;
using Connapse.Storage.Memory;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Connapse.Integration.Tests.Memory;

/// <summary>
/// CON-373: a search by words is the same whether or not its space also holds facts the caller can't see: the same
/// facts, in the same order, with the same ranks and the same count.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Integration Tests")]
public sealed class MemoryHiddenFactsTests(SharedWebAppFixture fixture) : IDisposable
{
    private static readonly MemoryCaller Me = new(Guid.NewGuid(), null, null), Someone = new(Guid.NewGuid(), null, null);
    private static readonly string Restricted = Guid.NewGuid().ToString();

    private readonly IServiceScope scope = fixture.Factory.Services.CreateScope();

    public void Dispose() => scope.Dispose();

    private IDbContextFactory<KnowledgeDbContext> Factory => scope.ServiceProvider.GetRequiredService<IDbContextFactory<KnowledgeDbContext>>();

    private PostgresMemoryStore Store => new(Factory, TimeProvider.System);

    public static TheoryData<string, string, string, int> Cases => new()
    {
        // question, a visible value it finds, the hidden facts' value, how many of them
        { "Postgres", "PostgreSQL 15", "Postgres", 1 },
        { "PostgreSQL", "Postgres 15", "PostgreSQL", 1 },
        { "PostgreSQL", "Postgres 15", "PostgreSQLs Postgresq", 1 },
        { "amber cobalt", "amber", "amber", 40 },
        { "amber cobalt", "amber", "cobalt", 40 },
        { "amber cobalt", "amber", "nothing shared", 40 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Search_FactsTheCallerCannotSee_ChangeNothing(string question, string visible, string hidden, int count)
    {
        foreach (bool personal in new[] { false, true })
        {
            Guid space = await SpaceAsync(), other = await SpaceAsync();
            await AddAsync(space, "Kestrel", "choice", visible);
            await AddAsync(space, "Mistral", "choice", "cobalt");
            await AddAsync(other, "Osprey", "choice", "amber and cobalt");
            for (int i = 0; i < 9; i++)
                await AddAsync(space, $"Filler{i}", "height", i < 4 ? "cobalt and more words" : "nothing to see");
            List<string> before = await SeenAsync(question, space, other);
            before.Should().Contain(s => s.Contains("Kestrel", StringComparison.Ordinal));

            for (int i = 0; i < count; i++)
                await HideAsync(space, $"Secret{i}", hidden, personal);

            (await SeenAsync(question, space, other)).Should().Equal(before, "hidden facts ({0}) change nothing", personal ? "personal" : "restricted");
        }
    }

    [Fact]
    public async Task Search_RandomFactsAndQuestions_HiddenFactsChangeNothing()
    {
        string[] vocabulary = ["postgres", "postgresql", "postgre", "amber", "ambers", "amberly", "cobalt", "cobalts", "deploy",
            "deployment", "deploys", "halcyon", "halcyo", "the", "region", "regional", "2027", "20271", "queue", "queues"];
        Random random = new(373);
        string Words(int most) => string.Join(' ', Enumerable.Range(0, random.Next(1, most + 1)).Select(_ => vocabulary[random.Next(vocabulary.Length)]));

        Guid space = await SpaceAsync(), other = await SpaceAsync();
        for (int i = 0; i < 24; i++)
            await AddAsync(i % 3 == 0 ? other : space, $"Thing {i % 9}", Words(1), Words(3));
        List<string> questions = [.. Enumerable.Range(0, 40).Select(_ => Words(3))];
        List<List<string>> before = [];
        foreach (string question in questions)
            before.Add(await SeenAsync(question, space, other));
        before.Count(b => b.Count > 6).Should().BeGreaterThan(20, "most questions find something");

        for (int i = 0; i < 40; i++)
            await HideAsync(i % 3 == 0 ? other : space, $"Thing {i % 12}", Words(3), personal: i % 2 == 0);

        for (int i = 0; i < questions.Count; i++)
            (await SeenAsync(questions[i], space, other)).Should().Equal(before[i], "\"{0}\" finds the same", questions[i]);
    }

    /// <summary>Everything the caller learns from one question: each read's facts in order, their ranks, and the count.</summary>
    private async Task<List<string>> SeenAsync(string question, Guid space, Guid other)
    {
        MemoryViewer viewer = new(Me, new HashSet<MemorySource>());
        List<string> seen = [];
        foreach (MemoryFactStatus status in new[] { MemoryFactStatus.Current, MemoryFactStatus.All })
        {
            MemoryFactFilter filter = new(Text: question, Status: status);
            foreach (MemoryFactSort sort in new[] { MemoryFactSort.Relevance, MemoryFactSort.Recorded })
            {
                seen.AddRange((await Store.PageAsync(space, filter, sort, null, 100, viewer))
                    .Select(f => $"{status} {sort} {f.Fact.Subject} {f.Fact.Id} {f.Key.Rank}"));
            }
            seen.Add($"{status} count {await Store.CountAsync(space, filter, viewer, TimeSpan.FromMinutes(1))}");
        }
        foreach (bool history in new[] { false, true })
        {
            foreach (Guid[]? spaces in new[] { null, new[] { space, other } })
            {
                seen.AddRange((await Store.VisibleAsync(new MemoryQuery(space, question, History: history, ContainerIds: spaces), viewer, 100))
                    .Select(f => $"history {history}, {spaces?.Length ?? 1} spaces: {f.Subject} {f.Id}"));
            }
        }
        return seen;
    }

    private async Task<Guid> SpaceAsync()
    {
        Guid id = Guid.NewGuid();
        await using KnowledgeDbContext db = await Factory.CreateDbContextAsync();
        db.Containers.Add(new ContainerEntity { Id = id, Name = $"hidden-{id:N}", Kind = ContainerKind.Memory });
        await db.SaveChangesAsync();
        return id;
    }

    private Task<MemoryFact> AddAsync(Guid space, string subject, string attribute, string value) =>
        Store.AddAsync(space, new NewMemoryFact(subject, attribute, value, null, null, [], null, MemoryScope.Team), Me);

    /// <summary>A fact only someone else can see, either because it cites a restricted document or because it is theirs alone.</summary>
    private Task<MemoryFact> HideAsync(Guid space, string subject, string value, bool personal) =>
        Store.AddAsync(space, new NewMemoryFact(subject, "choice", value, null, null,
            personal ? [] : [new MemorySource(MemorySourceKind.Document, Restricted)], null,
            personal ? MemoryScope.Personal : MemoryScope.Team), Someone);
}
