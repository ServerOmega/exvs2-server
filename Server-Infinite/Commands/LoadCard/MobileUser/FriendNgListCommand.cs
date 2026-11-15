using nue.protocol.exvs;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Commands.LoadCard.MobileUser;

/// <summary>
/// [exvs2-lobbies 2026-11-15] LoadCard.MobileUserGroup.partner_recruit_am_id_nglist (25) = this card's block (NG)
/// list from the matchmaker, newest first, capped at Friends.MaxNgListEntries. The cabinet copies the list into
/// EntryMatching.bl_banapassport_am_ids (analysis/partner-invites.md), which the matchmaker honours. Waits at most
/// Friends.LoadCardTimeoutMs, then uses the last list seen (FriendOutbox cache). Also retries queued requests.
/// The game has no friend-list field in LoadCard (only counts in SaveUserPlayResearchData), so friends are not sent.
/// </summary>
public class FriendNgListCommand : ILoadCardMobileUserCommand
{
    private readonly FriendsConfigurations _cfg;
    private readonly IFriendClient? _client;
    private readonly FriendOutbox? _outbox;
    private readonly ILogger? _logger;

    public FriendNgListCommand(FriendsConfigurations cfg, IFriendClient? client, FriendOutbox? outbox, ILogger? logger = null)
    {
        _cfg = cfg;
        _client = client;
        _outbox = outbox;
        _logger = logger;
    }

    public void Fill(CardProfile cardProfile, Response.LoadCard.MobileUserGroup mobileUserGroup)
    {
        if (!_cfg.Enabled || _client == null) return;
        var self = PilotId.Wire(cardProfile.Id);
        var ids = Resolve(self).GetAwaiter().GetResult();
        if (_cfg.SendNgList && ids.Count > 0)
        {
            mobileUserGroup.PartnerRecruitAmIdNglists = ids.Take(Math.Max(0, _cfg.MaxNgListEntries)).ToArray();
            _logger?.LogInformation("LoadCard friends: wire {Wire} ng_list={Count}", self, mobileUserGroup.PartnerRecruitAmIdNglists.Length);
        }
    }

    private async Task<IReadOnlyList<uint>> Resolve(uint self)
    {
        using var cts = new CancellationTokenSource(Math.Clamp(_cfg.LoadCardTimeoutMs, 200, 10000));
        try
        {
            if (_outbox is { Count: > 0 })
                await _outbox.FlushAsync(_client!, m => _logger?.LogInformation("{Message}", m), cts.Token);
            var ids = await _client!.BlockedIdsAsync(self, Math.Max(0, _cfg.MaxNgListEntries), cts.Token);
            _outbox?.CacheBlocked(self, ids);
            return ids;
        }
        catch (Exception ex)
        {
            var cached = _outbox?.CachedBlocked(self) ?? Array.Empty<uint>();
            _logger?.LogWarning("LoadCard friends: block list for wire {Wire} not available ({Error}); using {Count} cached", self,
                ex is OperationCanceledException ? "timeout" : ex.Message, cached.Count);
            return cached;
        }
    }
}
