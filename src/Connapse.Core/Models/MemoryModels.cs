namespace Connapse.Core;

/// <summary>What a memory source names: a Connapse document, or a link node (a ticket, a PR, a function) that documents stand for.</summary>
public enum MemorySourceKind { Document = 0, Node = 1 }

/// <summary>One thing a fact was learned from. <paramref name="Ref"/> is a document id or a link node id.</summary>
public sealed record MemorySource(MemorySourceKind Kind, string Ref);

/// <summary>
/// Who sees a fact. <see cref="Personal"/>: only its author, meaning the user and the agents acting for that user (an
/// agent with no user: that agent). <see cref="Team"/>: everyone who can read the container. Either way a reader must
/// also be able to read every source the fact cites.
/// </summary>
public enum MemoryScope { Personal = 0, Team = 1 }

/// <summary>A source as a reader is shown it, with the document's name when it is one.</summary>
public sealed record ShownMemorySource(MemorySourceKind Kind, string Ref, string? Title);

/// <summary>
/// Who wrote a fact or is asking for one. <paramref name="UserId"/> is the person (for an agent, the user it acts
/// for), set by the server from the authenticated caller, never from a request body.
/// </summary>
public sealed record MemoryCaller(Guid? UserId, Guid? AgentId, string? Name)
{
    /// <summary>
    /// Whether this caller counts as <paramref name="author"/>: the same user, or, for an author with no user, the same
    /// agent also acting for no user.
    /// </summary>
    public bool IsAuthorOf(MemoryCaller author) =>
        author.UserId is { } user ? UserId == user : UserId is null && author.AgentId is { } agent && AgentId == agent;
}

/// <summary>
/// One fact as memory holds it. <paramref name="ValidFrom"/> and <paramref name="ValidTo"/> are when it was true
/// in the world (null: open); <paramref name="RecordedAt"/> and <paramref name="SupersededAt"/> are when memory
/// held it (superseded: a correction said it was wrong). Every fact of one correction chain shares
/// <paramref name="ChainId"/>, which is what forgetting deletes. <paramref name="Scope"/> is stored on each version.
/// </summary>
public sealed record MemoryFact(
    Guid Id,
    Guid ChainId,
    Guid ContainerId,
    string Subject,
    string Attribute,
    string Value,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    DateTimeOffset RecordedAt,
    DateTimeOffset? SupersededAt,
    Guid? ReplacesId,
    string? Reason,
    MemoryCaller Author,
    IReadOnlyList<MemorySource> Sources,
    MemoryScope Scope = MemoryScope.Personal);

/// <summary>
/// A fact to write. Dates are when it became (and stopped being) true; null means not known or still open.
/// <paramref name="Sources"/> null means none were given: a new fact has none, and a correction keeps the old fact's.
/// <paramref name="Scope"/> null on a new fact means the scope its sources gave before scopes existed (team with
/// sources, personal without); a correction always keeps the old fact's scope.
/// </summary>
public sealed record NewMemoryFact(
    string Subject,
    string Attribute,
    string Value,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    IReadOnlyList<MemorySource>? Sources,
    string? Reason = null,
    MemoryScope? Scope = null)
{
    /// <summary>The scope a new fact is saved with.</summary>
    public MemoryScope ScopeOrDefault => Scope ?? (Sources is { Count: > 0 } ? MemoryScope.Team : MemoryScope.Personal);
}

/// <summary>
/// How a correction treats the fact it replaces. <see cref="Changed"/>: the world changed, so the old fact ends
/// where the new one starts. <see cref="Wrong"/>: the old fact was never right, so it is superseded and the new one
/// takes its dates. Either way the old fact is kept.
/// </summary>
public enum MemoryCorrection { Changed = 0, Wrong = 1 }

/// <summary>
/// How a recall's text finds facts. <see cref="Words"/>: facts sharing words with it. <see cref="Meaning"/>: the facts
/// closest to it in meaning, by embedding, whatever words they use; it always has a closest fact, so a result does not
/// show that the answer is stored.
/// </summary>
public enum MemoryRecallMode { Words = 0, Meaning = 1 }

/// <summary>A fact's text, for embedding it.</summary>
public sealed record MemoryFactText(Guid Id, string Subject, string Attribute, string Value);

/// <summary>The facts closest in meaning, closest first, and how many the reader can see that have no vector to compare yet.</summary>
public sealed record MemoryClosest(IReadOnlyList<MemoryFact> Facts, int Uncompared);

/// <summary>
/// Which facts to read. With <paramref name="AsOf"/> null and <paramref name="History"/> false, the facts true now;
/// with <paramref name="AsOf"/>, the facts true then. <paramref name="History"/> also returns ended and superseded
/// facts. <paramref name="ChangedFrom"/>/<paramref name="ChangedTo"/> keep facts that started or ended in that window.
/// <paramref name="ChainId"/> keeps one fact's versions, every one of them (a fact's history).
/// <paramref name="ContainerIds"/>, when it names any, reads those containers as one memory instead of
/// <paramref name="ContainerId"/>: each container's facts keep the order a recall of that container alone gives them.
/// <paramref name="Mode"/> says how <paramref name="Text"/> finds facts, and does nothing without text.
/// </summary>
public sealed record MemoryQuery(
    Guid ContainerId,
    string? Text = null,
    string? Subject = null,
    string? Attribute = null,
    DateTimeOffset? AsOf = null,
    bool History = false,
    DateTimeOffset? ChangedFrom = null,
    DateTimeOffset? ChangedTo = null,
    int Limit = 10,
    Guid? ChainId = null,
    IReadOnlyList<Guid>? ContainerIds = null,
    MemoryRecallMode Mode = MemoryRecallMode.Words)
{
    /// <summary>The containers read: <see cref="ContainerIds"/> when it names any, else <see cref="ContainerId"/>.</summary>
    public IReadOnlyList<Guid> Containers => ContainerIds is { Count: > 0 } ids ? ids : [ContainerId];

    /// <summary>Whether this read ranks by meaning: asked for, and with text to compare.</summary>
    public bool ByMeaning => Mode == MemoryRecallMode.Meaning && !string.IsNullOrWhiteSpace(Text);
}

/// <summary>
/// A fact as one reader may see it. Only facts whose every source the reader can read are returned, and a personal
/// fact only to its author.
/// </summary>
public sealed record RecalledFact(MemoryFact Fact, IReadOnlyList<ShownMemorySource> Sources);

/// <summary>What a read found. <paramref name="Denied"/> is true when access could not be checked, and then nothing else is returned.
/// For a read by meaning, <paramref name="MeaningUnavailable"/> is true when the text could not be embedded, so the
/// facts were matched by words instead, and <paramref name="Uncompared"/> counts the facts the reader can see that were
/// not compared by meaning yet.</summary>
public sealed record MemoryRecall(
    IReadOnlyList<RecalledFact> Facts, bool Denied = false, bool MeaningUnavailable = false, int Uncompared = 0)
{
    public static MemoryRecall DeniedResult { get; } = new([], Denied: true);
}

/// <summary>The outcome of a write: the fact written (and the one it replaced), or why nothing was written.</summary>
public sealed record MemoryWriteResult(MemoryFact? Fact, MemoryFact? Replaced, string? Error, MemoryWriteFailure Failure = MemoryWriteFailure.None)
{
    /// <summary>
    /// For a new fact, the current facts it may repeat or contradict, closest first, at most
    /// <see cref="MemoryFactMatcher.MaxMatches"/>; empty when none is close. Nothing is changed because of them.
    /// </summary>
    public IReadOnlyList<MemoryFactMatch> Matches { get; init; } = [];

    public static MemoryWriteResult Failed(string error, MemoryWriteFailure failure = MemoryWriteFailure.Invalid) => new(null, null, error, failure);
}

/// <summary>
/// Why a write was refused: the fact named is missing (or hidden), the write is invalid, access could not be checked,
/// or the caller lacks the write access a team fact needs.
/// </summary>
public enum MemoryWriteFailure { None = 0, Invalid = 1, NotFound = 2, Unchecked = 3, Forbidden = 4 }
