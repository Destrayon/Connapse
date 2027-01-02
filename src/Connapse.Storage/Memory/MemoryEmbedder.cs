using Connapse.Core;
using Connapse.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Connapse.Storage.Memory;

/// <summary>
/// Embeds what a recall by meaning compares: the question, and the facts its reader can see that have no vector from the
/// configured model yet. Facts are embedded when first asked for rather than when saved, so a server where nobody uses
/// this mode sends no memory to the embedding provider.
/// </summary>
public sealed class MemoryEmbedder(
    Func<IEmbeddingProvider> provider, IOptionsMonitor<EmbeddingSettings> settings, ILogger<MemoryEmbedder> logger)
{
    /// <summary>The most facts one recall embeds; the next recall takes the rest.</summary>
    internal const int MaxFactsPerRecall = 500;

    internal const int BatchSize = 64;

    /// <summary>The most of a question or a fact that is embedded, within what common models read.</summary>
    internal const int MaxTextLength = 2000;

    /// <summary>How long a recall waits for the question's embedding before it matches by words instead.</summary>
    internal TimeSpan QuestionBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a recall spends embedding facts before it answers with those it has.</summary>
    internal TimeSpan FactsBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The closest facts to <paramref name="query"/>'s text, or null when the text could not be embedded. Errors from
    /// <paramref name="store"/>'s reads are thrown, as for any other read.
    /// </summary>
    public async Task<MemoryClosest?> ClosestAsync(
        IMemoryStore store, MemoryQuery query, MemoryViewer viewer, int take, CancellationToken ct)
    {
        IEmbeddingProvider embeddings;
        string recipe;
        float[] asked;
        try
        {
            using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(QuestionBudget);
            recipe = EmbeddingIdentity.For(settings.CurrentValue);
            embeddings = provider();
            // Waiting stops at the budget even when the provider ignores the cancellation.
            asked = await embeddings.EmbedAsync(Cut(query.Text!.Trim()), EmbeddingInputType.Query, budget.Token).WaitAsync(budget.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not embed a memory question; matching by words instead");
            return null;
        }
        if (asked.Length == 0)
            return null;

        string model = $"{recipe}/{asked.Length}";
        await EmbedFactsAsync(store, query, viewer, embeddings, model, asked.Length, ct);
        return await store.ClosestAsync(query, viewer, model, asked, take, ct);
    }

    private async Task EmbedFactsAsync(IMemoryStore store, MemoryQuery query, MemoryViewer viewer, IEmbeddingProvider embeddings,
        string model, int dimensions, CancellationToken ct)
    {
        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(FactsBudget);
        int left = MaxFactsPerRecall;
        while (left > 0)
        {
            // Read again for each batch, just before it is sent, so a fact forgotten while earlier batches were embedded stays here.
            IReadOnlyList<MemoryFactText> batch = await store.WithoutVectorAsync(query, viewer, model, Math.Min(BatchSize, left), ct);
            if (batch.Count == 0)
                return;
            left -= batch.Count;
            try
            {
                IReadOnlyList<float[]> made = await embeddings
                    .EmbedBatchAsync(batch.Select(Text), EmbeddingInputType.Document, budget.Token).WaitAsync(budget.Token);
                if (made.Count != batch.Count || made.Any(v => v.Length != dimensions))
                    throw new InvalidOperationException("The embedding provider returned vectors that do not match what was asked.");
                await store.SaveVectorsAsync(model, [.. batch.Zip(made, (fact, vector) => (fact.Id, vector))], budget.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The facts embedded so far are kept, and the answer says how many were not compared.
                logger.LogWarning(ex, "Could not embed every memory fact a recall by meaning needs; comparing those it has");
                return;
            }
        }
    }

    /// <summary>A fact as a sentence, which embeds closer to a question about it than its fields in a row.</summary>
    internal static string Text(MemoryFactText fact) => Cut($"{fact.Subject}'s {fact.Attribute} is {fact.Value}");

    private static string Cut(string text) =>
        text.Length <= MaxTextLength ? text
        : text[..(char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength)];
}
