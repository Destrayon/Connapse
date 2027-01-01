using System.Linq.Expressions;
using Connapse.Core;
using Connapse.Storage.Data;
using Connapse.Storage.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace Connapse.Storage.Memory;

// Recall by meaning. Every fact the caller can see is compared with the question's embedding, without an index: a space
// holds thousands of facts, not millions, and an index would have to be filtered by who may see what. A fact's score is
// its own closeness, plus half its subject's best (a question often describes the subject, and another of its facts holds the
// answer), plus a small share for words in common, which keeps exact names and numbers findable.
public sealed partial class PostgresMemoryStore
{
    /// <summary>What the best word match adds, where the closest fact's own closeness counts as 1.</summary>
    internal const double WordShare = 0.25;

    /// <summary>The share of its subject's closest fact that each of the subject's facts adds to its own closeness.</summary>
    internal const double SubjectShare = 0.5;

    public async Task<IReadOnlyList<MemoryFactText>> WithoutVectorAsync(
        MemoryQuery query, MemoryViewer viewer, string model, int take, CancellationToken ct = default)
    {
        await using KnowledgeDbContext context = await contextFactory.CreateDbContextAsync(ct);
        return await Matching(context, query, viewer)
            .Where(f => !context.MemoryFactVectors.Any(v => v.FactId == f.Id && v.ModelId == model))
            .OrderByDescending(f => f.RecordedAt).ThenBy(f => f.Id)
            .Take(take)
            .Select(f => new MemoryFactText(f.Id, f.Subject, f.Attribute, f.Value))
            .ToListAsync(ct);
    }

    public async Task SaveVectorsAsync(string model, IReadOnlyList<(Guid FactId, float[] Embedding)> vectors, CancellationToken ct = default)
    {
        if (vectors.Count == 0)
            return;
        Guid[] ids = [.. vectors.Select(v => v.FactId)];
        string[] embeddings = [.. vectors.Select(v => new Vector(v.Embedding).ToString())];
        await using KnowledgeDbContext context = await contextFactory.CreateDbContextAsync(ct);
        // The key lock waits for a forget that is under way, and its facts then drop out instead of failing the insert.
        await context.Database.ExecuteSqlAsync($"""
            INSERT INTO memory_fact_vectors (fact_id, model_id, embedding)
            SELECT f.id, {model}, v.embedding::vector
            FROM unnest({ids}, {embeddings}) AS v(id, embedding)
            JOIN memory_facts f ON f.id = v.id
            ORDER BY f.id
            FOR KEY SHARE OF f
            ON CONFLICT (fact_id) DO UPDATE SET model_id = EXCLUDED.model_id, embedding = EXCLUDED.embedding
            """, ct);
    }

    public async Task<MemoryClosest> ClosestAsync(
        MemoryQuery query, MemoryViewer viewer, string model, float[] embedding, int take, CancellationToken ct = default)
    {
        await using KnowledgeDbContext context = await contextFactory.CreateDbContextAsync(ct);
        IQueryable<MemoryFactEntity> rows = Matching(context, query, viewer);
        Vector asked = new(embedding);
        List<Candidate> candidates = await rows
            .GroupJoin(context.MemoryFactVectors.Where(v => v.ModelId == model), f => f.Id, v => v.FactId, (f, vectors) => new { f, vectors })
            .SelectMany(j => j.vectors.DefaultIfEmpty(), (j, v) => new Candidate(
                j.f.Id, j.f.ContainerId, j.f.Subject, j.f.RecordedAt, v == null ? null : v.Embedding.CosineDistance(asked)))
            .ToListAsync(ct);
        if (candidates.Count == 0)
            return new MemoryClosest([], 0);

        Dictionary<Guid, double> words = await WordScoresAsync(context, query, rows, [.. candidates.Select(c => c.Id)], ct);
        List<Guid> top = [.. Closest(candidates, words).Take(take)];
        Dictionary<Guid, MemoryFactEntity> found = await rows.Where(f => top.Contains(f.Id)).Include(f => f.Sources).ToDictionaryAsync(f => f.Id, ct);
        return new MemoryClosest(
            [.. top.Where(found.ContainsKey).Select(id => ToFact(found[id]))],
            candidates.Count(c => c.Distance is null));
    }

    /// <summary>
    /// The candidates' ids, best first. Closeness is stretched over the candidates' range, since models differ in how
    /// far apart they put unrelated texts. A fact with no vector yet stands in with its word score, so it can still be found.
    /// </summary>
    internal static IEnumerable<Guid> Closest(IReadOnlyList<Candidate> candidates, IReadOnlyDictionary<Guid, double> words)
    {
        List<double> distances = [.. candidates.Where(c => c.Distance is { } d && !double.IsNaN(d)).Select(c => c.Distance!.Value)];
        double nearest = distances.Count == 0 ? 0 : distances.Min();
        double range = distances.Count == 0 ? 0 : distances.Max() - nearest;
        List<(Candidate Fact, (Guid, string) Subject, double Words, double Own)> scored = [.. candidates.Select(c =>
        {
            double shared = words.GetValueOrDefault(c.Id);
            double own = c.Distance is not { } d ? shared
                : double.IsNaN(d) ? 0
                : range > 0 ? 1 - ((d - nearest) / range) : 1;
            return (c, (c.ContainerId, c.Subject.ToLowerInvariant()), shared, own);
        })];
        Dictionary<(Guid, string), double> best = scored.GroupBy(s => s.Subject).ToDictionary(g => g.Key, g => g.Max(s => s.Own));
        return scored
            .OrderByDescending(s => s.Own + (SubjectShare * best[s.Subject]) + (WordShare * s.Words))
            .ThenByDescending(s => s.Fact.RecordedAt)
            .ThenBy(s => s.Fact.Id)
            .Select(s => s.Fact.Id);
    }

    /// <summary>
    /// How well each fact matches the text's words, from 1 for the best match down; facts that match none are left out.
    /// One container uses its relevance score; several use the order a recall by words across them gives.
    /// Words are counted over the candidates alone, so a fact the caller can't see never moves one it can.
    /// </summary>
    private async Task<Dictionary<Guid, double>> WordScoresAsync(
        KnowledgeDbContext context, MemoryQuery query, IQueryable<MemoryFactEntity> rows, Guid[] candidates, CancellationToken ct)
    {
        Guid[] containers = [.. query.Containers.Distinct()];
        if (containers.Length > 1)
        {
            if (QueryWords(query.Text).Count == 0)
                return [];
            List<MemoryFactEntity> ranked = await RankedAsync(context, query, rows, 0, MaxWordMatches, ct, candidates);
            return ranked.Select((f, i) => (f.Id, Score: 1 - ((double)i / ranked.Count))).ToDictionary(r => r.Id, r => r.Score);
        }
        if (await PlanAsync(context, containers[0], rows, query.Text, clock.GetUtcNow(), ct, candidates) is not { } plan)
            return [];
        Dictionary<Guid, float> scores = await rows.Where(plan.Where).Select(WithScore(plan.Score)).ToDictionaryAsync(s => s.Id, s => s.Score, ct);
        float most = scores.Count == 0 ? 0 : scores.Values.Max();
        return most <= 0 ? [] : scores.ToDictionary(s => s.Key, s => (double)s.Value / most);
    }

    /// <summary>The most word matches ranked across several containers.</summary>
    private const int MaxWordMatches = 100;

    private static Expression<Func<MemoryFactEntity, FactScore>> WithScore(
        Expression<Func<MemoryFactEntity, float>> score) =>
        Expression.Lambda<Func<MemoryFactEntity, FactScore>>(
            Expression.MemberInit(
                Expression.New(typeof(FactScore)),
                Expression.Bind(typeof(FactScore).GetProperty(nameof(FactScore.Id))!,
                    Expression.Property(score.Parameters[0], nameof(MemoryFactEntity.Id))),
                Expression.Bind(typeof(FactScore).GetProperty(nameof(FactScore.Score))!, score.Body)),
            score.Parameters[0]);

    /// <summary>A fact that may answer, and its distance from the question; null when it has no vector yet.</summary>
    internal sealed record Candidate(Guid Id, Guid ContainerId, string Subject, DateTimeOffset RecordedAt, double? Distance);

    private sealed class FactScore
    {
        public Guid Id { get; init; }
        public float Score { get; init; }
    }
}
