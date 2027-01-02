using Pgvector;

namespace Connapse.Storage.Data.Entities;

/// <summary>
/// A memory fact's embedding, made the first time someone who can see the fact recalls by meaning. Deleted with the fact.
/// </summary>
public class MemoryFactVectorEntity
{
    public Guid FactId { get; set; }

    /// <summary>The model, its text preparation and its dimensions. Only vectors with the same value can be compared.</summary>
    public string ModelId { get; set; } = string.Empty;
    public Vector Embedding { get; set; } = null!;
}
