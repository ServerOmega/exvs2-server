using Microsoft.Extensions.Options;
using ServerInfinite.Common.TagInvites;
using ServerInfinite.Handlers.UI.Team;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Handlers.UI.Friends;

/// <summary>
/// [exvs2-lobbies 2026-11-15] Friends page backend on the card server: checks the card (access code + chip id, sent in
/// the POST body), maps it to its wire pilot id and calls the matchmaker's /tag/friends API (or the in-process store).
/// After a friendship forms the card's online tag teams are synced at once; after a remove / block with
/// "also delete tag teams" the local rows of the deleted codes are dropped.
/// </summary>
public class FriendsUiService
{
    private readonly ServerDbContext _context;
    private readonly IFriendClient _friends;
    private readonly ITagInviteClient? _invites;
    private readonly FriendsConfigurations _cfg;
    private readonly OnlineTagConfigurations _tagCfg;
    private readonly ILogger<FriendsUiService> _log;

    public FriendsUiService(ServerDbContext context, IFriendClient friends, IOptions<CardServerConfig> options,
        ILogger<FriendsUiService> log, ITagInviteClient? invites = null)
    {
        _context = context;
        _friends = friends;
        _invites = invites;
        _cfg = options.Value.Friends;
        _tagCfg = options.Value.OnlineTag;
        _log = log;
    }

    public bool Enabled => _cfg.Enabled;

    private CardProfile? Card(BasicCardRequest r) =>
        string.IsNullOrEmpty(r.AccessCode) || string.IsNullOrEmpty(r.ChipId)
            ? null
            : _context.CardProfiles.FirstOrDefault(x => x.AccessCode == r.AccessCode && x.ChipId == r.ChipId);

    public async Task<FriendsListResponse> List(FriendsListRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return new FriendsListResponse { Success = false, Message = "Card Profile is invalid" };
        var self = PilotId.Wire(card.Id);
        var resp = new FriendsListResponse { YourPilotId = self, YourName = card.UserName ?? "" };
        try
        {
            if (r.Page <= 1 && string.IsNullOrWhiteSpace(r.Q) && _invites != null && !string.IsNullOrWhiteSpace(card.UserName))
            {
                try { await _invites.UpdateNameAsync(self, card.UserName, ct); }
                catch (Exception ex) { _log.LogDebug("Friends: name report failed: {Error}", ex.Message); }
            }
            var page = await _friends.ListAsync(self, new FriendQuery
            {
                Tab = r.Tab, Q = r.Q, Sort = r.Sort, Dir = r.Dir, Page = r.Page, PageSize = r.PageSize,
            }, ct);
            resp.Success = true;
            resp.Tab = page.Tab; resp.Sort = page.Sort; resp.Dir = page.Dir;
            resp.Page = page.Page; resp.PageSize = page.PageSize; resp.Total = page.Total; resp.TotalPages = page.TotalPages;
            resp.Counts = new FriendTabCounts
            {
                Friends = page.Counts.Friends, Incoming = page.Counts.Incoming,
                Outgoing = page.Counts.Outgoing, Blocked = page.Counts.Blocked,
            };
            resp.Items = page.Items.Select(i => new FriendItem
            {
                PilotId = i.PilotId, Name = i.Name, Kind = i.Kind, AddedUtc = i.AddedUtc,
                LastPlayedUtc = i.LastPlayedUtc, Source = i.Source, HasTagTeam = i.HasTagTeam,
                ProfileKey = i.ProfileKey,
            }).ToList();
        }
        catch (Exception ex)
        {
            resp.Success = false;
            resp.Message = ex.Message;
        }
        return resp;
    }

    public Task<FriendsActionResponse> Request(FriendsTargetRequest r, CancellationToken ct) =>
        Act(r, async (card, self) =>
        {
            if (r.PilotId == 0) throw new ArgumentException("Enter a pilot id.");
            return new[] { await _friends.RequestAsync(self, card.UserName ?? "", r.PilotId, "web", ct) };
        }, ct);

    public Task<FriendsActionResponse> BlockOne(FriendsTargetRequest r, CancellationToken ct) =>
        Act(r, async (card, self) =>
        {
            if (r.PilotId == 0) throw new ArgumentException("Enter a pilot id.");
            return await _friends.BlockAsync(self, new[] { r.PilotId }, "web", r.DeleteTagTeams, ct);
        }, ct);

    public Task<FriendsActionResponse> Accept(FriendsBulkRequest r, CancellationToken ct) =>
        Act(r, (card, self) => _friends.AcceptAsync(self, card.UserName ?? "", Ids(r), ct), ct);

    public Task<FriendsActionResponse> Decline(FriendsBulkRequest r, CancellationToken ct) =>
        Act(r, (card, self) => _friends.DeclineAsync(self, Ids(r), ct), ct);

    public Task<FriendsActionResponse> Remove(FriendsBulkRequest r, CancellationToken ct) =>
        Act(r, (card, self) => _friends.RemoveAsync(self, Ids(r), r.DeleteTagTeams, ct), ct);

    public Task<FriendsActionResponse> Block(FriendsBulkRequest r, CancellationToken ct) =>
        Act(r, (card, self) => _friends.BlockAsync(self, Ids(r), "web", r.DeleteTagTeams, ct), ct);

    public Task<FriendsActionResponse> Unblock(FriendsBulkRequest r, CancellationToken ct) =>
        Act(r, (card, self) => _friends.UnblockAsync(self, Ids(r), ct), ct);

    private static IReadOnlyList<uint> Ids(FriendsBulkRequest r)
    {
        if (r.PilotIds.Count > FriendLimits.MaxBulk) throw new ArgumentException($"Select at most {FriendLimits.MaxBulk} players at a time.");
        var ids = FriendLimits.CleanIds(r.PilotIds);
        if (ids.Count == 0) throw new ArgumentException("Select at least one player.");
        return ids;
    }

    private async Task<FriendsActionResponse> Act(BasicCardRequest r,
        Func<CardProfile, uint, Task<IReadOnlyList<FriendOutcome>>> call, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return new FriendsActionResponse { Success = false, Message = "Card Profile is invalid" };
        var self = PilotId.Wire(card.Id);
        IReadOnlyList<FriendOutcome> outcomes;
        try { outcomes = await call(card, self); }
        catch (Exception ex) { return new FriendsActionResponse { Success = false, Message = ex.Message }; }

        var resp = new FriendsActionResponse
        {
            Success = outcomes.Count > 0 && outcomes.All(o => o.Ok),
            Results = outcomes.Select(o => new FriendActionResult
            {
                PilotId = o.PilotId, Result = o.Result.ToString(), Ok = o.Ok, TagTeamCreated = o.TagTeamCreated,
            }).ToList(),
            TagTeamsCreated = outcomes.Count(o => o.TagTeamCreated),
        };

        // drop local rows of deleted online tag codes (any card on this server that had them)
        var deleted = outcomes.SelectMany(o => o.DeletedTagCodes).Select(TagInviteStore.Normalize).Distinct().ToList();
        if (deleted.Count > 0)
        {
            var rows = _context.TagTeamDataDbSet.Where(t => t.SharedTagCode != null && deleted.Contains(t.SharedTagCode)).ToList();
            _context.TagTeamDataDbSet.RemoveRange(rows);
            _context.SaveChanges();
            resp.TagTeamsDeleted = deleted.Count;
        }

        // a new friendship may have created a team: pull it now so the Teams tab / next card insert has it
        if (_invites != null && outcomes.Any(o => o.TagCode != null))
        {
            try { await CrossServerTeamSupport.SyncAsync(_context, card, _invites, _tagCfg.MaxTeams, _log, ct); }
            catch (Exception ex) { _log.LogWarning("Friends: online tag sync after a new friendship failed for wire {Wire}: {Error}", self, ex.Message); }
        }
        _log.LogInformation("Friends page: wire {Wire} {Results}", self,
            string.Join(", ", outcomes.Select(o => $"{o.PilotId}:{o.Result}")));
        return resp;
    }
}
