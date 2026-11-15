namespace ServerInfinite.Matchmaking;

/// <summary>
/// Card server → friend store. In-process on the matchmaker / an all-in-one server, HTTP (/tag/friends, X-Tag-Secret)
/// on a split card server. Wire pilot ids only; never card secrets.
/// </summary>
public interface IFriendClient
{
    Task<FriendOutcome> RequestAsync(uint from, string fromName, uint to, string source, CancellationToken ct = default);
    Task<IReadOnlyList<FriendOutcome>> AcceptAsync(uint by, string byName, IReadOnlyList<uint> others, CancellationToken ct = default);
    Task<IReadOnlyList<FriendOutcome>> DeclineAsync(uint by, IReadOnlyList<uint> others, CancellationToken ct = default);
    Task<IReadOnlyList<FriendOutcome>> RemoveAsync(uint by, IReadOnlyList<uint> others, bool deleteTagTeams, CancellationToken ct = default);
    Task<IReadOnlyList<FriendOutcome>> BlockAsync(uint by, IReadOnlyList<uint> targets, string source, bool deleteTagTeams, CancellationToken ct = default);
    Task<IReadOnlyList<FriendOutcome>> UnblockAsync(uint by, IReadOnlyList<uint> targets, CancellationToken ct = default);
    Task<FriendPage> ListAsync(uint pilot, FriendQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<uint>> BlockedIdsAsync(uint pilot, int max, CancellationToken ct = default);
    /// <summary>A saved versus result: stamp last played between <paramref name="self"/> and the other humans.</summary>
    Task<IReadOnlyList<uint>> PlayedAsync(uint self, IReadOnlyList<uint> others, CancellationToken ct = default);
}

/// <summary>Most ids one bulk call may carry (the page's bulk select is at most one page of 100).</summary>
public static class FriendLimits
{
    public const int MaxBulk = 100;

    public static IReadOnlyList<uint> CleanIds(IEnumerable<uint>? ids) =>
        (ids ?? Array.Empty<uint>()).Where(i => i != 0).Distinct().Take(MaxBulk).ToList();
}

public sealed class InProcessFriendClient : IFriendClient
{
    private readonly FriendStore _store;
    public InProcessFriendClient(FriendStore store) => _store = store;

    public Task<FriendOutcome> RequestAsync(uint from, string fromName, uint to, string source, CancellationToken ct = default) =>
        Task.FromResult(_store.Request(from, fromName, to, source));

    public Task<IReadOnlyList<FriendOutcome>> AcceptAsync(uint by, string byName, IReadOnlyList<uint> others, CancellationToken ct = default) =>
        Many(others, o => _store.Accept(by, byName, o));

    public Task<IReadOnlyList<FriendOutcome>> DeclineAsync(uint by, IReadOnlyList<uint> others, CancellationToken ct = default) =>
        Many(others, o => _store.Decline(by, o));

    public Task<IReadOnlyList<FriendOutcome>> RemoveAsync(uint by, IReadOnlyList<uint> others, bool deleteTagTeams, CancellationToken ct = default) =>
        Many(others, o => _store.Remove(by, o, deleteTagTeams));

    public Task<IReadOnlyList<FriendOutcome>> BlockAsync(uint by, IReadOnlyList<uint> targets, string source, bool deleteTagTeams, CancellationToken ct = default) =>
        Many(targets, t => _store.Block(by, t, source, deleteTagTeams));

    public Task<IReadOnlyList<FriendOutcome>> UnblockAsync(uint by, IReadOnlyList<uint> targets, CancellationToken ct = default) =>
        Many(targets, t => _store.Unblock(by, t));

    public Task<FriendPage> ListAsync(uint pilot, FriendQuery query, CancellationToken ct = default) =>
        Task.FromResult(_store.List(pilot, query));

    public Task<IReadOnlyList<uint>> BlockedIdsAsync(uint pilot, int max, CancellationToken ct = default) =>
        Task.FromResult(_store.BlockedIds(pilot, max));

    public Task<IReadOnlyList<uint>> PlayedAsync(uint self, IReadOnlyList<uint> others, CancellationToken ct = default) =>
        Task.FromResult(_store.RecordPlayed(self, others));

    private static Task<IReadOnlyList<FriendOutcome>> Many(IReadOnlyList<uint> ids, Func<uint, FriendOutcome> f) =>
        Task.FromResult<IReadOnlyList<FriendOutcome>>(FriendLimits.CleanIds(ids).Select(f).ToList());
}
