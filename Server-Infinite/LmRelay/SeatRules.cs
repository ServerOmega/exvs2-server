using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.LmRelay;

public enum SeatState { Free, Taken, Held, Yours, Full }

/// <summary>
/// [exvs2-lobbies 2026-11-18] The 16-seat map for one LM and seat protection, with the same states and rules as the
/// launcher's LM Seats tab (Exvs2Launcher.Core.Relay.SeatMap): a seat a cab is playing on, or one the hub holds for a
/// dropped relay, can't be picked, and the cab already there stays put. Like the launcher, this is stricter than the
/// hub on isolated LMs (a seat used in any home is not offered). Your own relay's seats show as "You"; every other
/// relay name is masked.
/// </summary>
public static class SeatRules
{
    public const int Seats = 16;

    /// <summary>Exact match, as the hub matches seats to relays ("Home" is not "home").</summary>
    public static bool IsMine(HubSeat s, string? myRelay) =>
        !string.IsNullOrWhiteSpace(myRelay) && string.Equals(s.RelayName, myRelay.Trim(), StringComparison.Ordinal);

    public static SeatState StateOf(HubLm lm, int seat, string? myRelay, out HubSeat? shown)
    {
        var on = lm.SeatList.Where(s => s.Seat == seat).ToList();
        var mine = on.FirstOrDefault(s => IsMine(s, myRelay));
        if (mine is not null) { shown = mine; return SeatState.Yours; }
        var other = on.OrderBy(s => s.SinceUtc).ToList();
        if (other.Count > 0) { shown = other[0]; return other.All(s => s.IsHeld) ? SeatState.Held : SeatState.Taken; }
        shown = null;
        return lm.SeatsFree <= 0 ? SeatState.Full : SeatState.Free;
    }

    public static bool CanPick(SeatState s) => s is SeatState.Free or SeatState.Yours;

    public static LmItem ToItem(HubLm lm, string? myRelay, string? pickLmId)
    {
        var item = new LmItem
        {
            Id = lm.Id, Name = string.IsNullOrWhiteSpace(lm.Name) ? lm.Id : lm.Name!, Description = lm.Description ?? "",
            Cabs = Math.Max(0, lm.Cabs), MaxCabs = Math.Clamp(lm.MaxCabs, 0, Seats), SeatsFree = Math.Max(0, lm.SeatsFree),
            Relays = Math.Max(0, lm.Relays), Shared = lm.Shared, IsDefault = lm.IsDefault, IsPrivate = lm.Private,
            IsYourPick = pickLmId is not null && pickLmId == lm.Id,
            YouAreHere = lm.SeatList.Any(s => IsMine(s, myRelay) && !s.IsHeld),
        };
        for (var i = 1; i <= Seats; i++)
        {
            var st = StateOf(lm, i, myRelay, out var shown);
            item.Seats.Add(new LmSeatItem
            {
                Seat = i, State = st.ToString(), CanPick = CanPick(st),
                Who = st switch { SeatState.Yours => "You", SeatState.Taken or SeatState.Held => NameMask.Mask(shown!.RelayName), _ => null },
                SinceUtc = shown?.SinceUtc,
            });
        }
        foreach (var s in lm.SeatList.Where(s => s.Seat is null or < 1 or > Seats).OrderBy(s => s.SinceUtc))
        {
            var mine = IsMine(s, myRelay);
            item.OtherCabs.Add(new LmSeatItem
            {
                Seat = null, State = (mine ? SeatState.Yours : s.IsHeld ? SeatState.Held : SeatState.Taken).ToString(),
                Who = mine ? "You" : NameMask.Mask(s.RelayName), SinceUtc = s.SinceUtc, CanPick = false,
            });
        }
        return item;
    }

    /// <summary>Where this relay's cabs are seated right now (held seats don't count: that relay is reconnecting).</summary>
    public static (string? lmId, List<int> seats) Playing(IEnumerable<HubLm> lms, string? myRelay)
    {
        if (string.IsNullOrWhiteSpace(myRelay)) return (null, new List<int>());
        foreach (var lm in lms)
        {
            var mine = lm.SeatList.Where(s => IsMine(s, myRelay) && !s.IsHeld).ToList();
            if (mine.Count > 0) return (lm.Id, mine.Where(s => s.Seat is not null).Select(s => s.Seat!.Value).Distinct().OrderBy(x => x).ToList());
        }
        return (null, new List<int>());
    }
}

public sealed record PickDecision(string Status, string Message, bool ApplyWhenIdle = false)
{
    public bool Allowed => Status == "Ok";
}

/// <summary>
/// [exvs2-lobbies 2026-11-18] Seat protection for a web pick, on a list fetched right before (PickFreshSeconds):
/// the LM must be on the list, a picked seat must be free (or already yours), a full LM is refused unless one of your
/// cabs is already on it, and when your cab is playing on another LM the pick waits for confirmation and is then
/// applied only after that cab leaves (the launcher never moves a seated cab). Nothing here kicks anybody.
/// </summary>
public static class PickRules
{
    public static PickDecision Decide(IReadOnlyList<HubLm> lms, string lmId, int? seat, string? myRelay, bool confirmMove)
    {
        if (!NameMask.IsValidLmId(lmId)) return new("Invalid", "That isn't an LM id (1-32 of a-z 0-9 - _).");
        if (seat is not null && seat is < 1 or > SeatRules.Seats) return new("Invalid", "Seats are 1 to 16 (your cab's TERMINAL No.).");
        var lm = lms.FirstOrDefault(l => l.Id == lmId);
        if (lm is null) return new("NotFound", "That LM isn't on the hub any more (or it's private and the code didn't match). Refresh the list.");
        var mineHere = lm.SeatList.Any(s => SeatRules.IsMine(s, myRelay));
        if (seat is int n)
        {
            var st = SeatRules.StateOf(lm, n, myRelay, out var shown);
            switch (st)
            {
                case SeatState.Taken:
                    return new("SeatTaken", $"Seat {n} is in use by {NameMask.Mask(shown!.RelayName)}. The cab already playing keeps its seat; pick a free one.");
                case SeatState.Held:
                    return new("SeatHeld", $"Seat {n} is held for {NameMask.Mask(shown!.RelayName)}, whose relay is reconnecting. Pick a free seat.");
                case SeatState.Full:
                    return new("LmFull", $"'{Display(lm)}' is full ({lm.Cabs}/{lm.MaxCabs} cabs).");
            }
        }
        else if (lm.SeatsFree <= 0 && !mineHere)
            return new("LmFull", $"'{Display(lm)}' is full ({lm.Cabs}/{lm.MaxCabs} cabs).");

        var (playingLm, playingSeats) = SeatRules.Playing(lms, myRelay);
        if (playingLm is not null && playingLm != lm.Id)
        {
            var where = lms.First(l => l.Id == playingLm);
            var seatText = playingSeats.Count == 0 ? "" : $" (seat {string.Join(", ", playingSeats)})";
            if (!confirmMove)
                return new("CabPlaying", $"Your cab is playing on '{Display(where)}'{seatText}. It stays there; confirm to switch to '{Display(lm)}' after it leaves.");
            return new("Ok", $"Saved. Your relay switches to '{Display(lm)}' after your cab leaves '{Display(where)}'.", ApplyWhenIdle: true);
        }
        return new("Ok", $"Saved. Your relay uses '{Display(lm)}'" + (seat is int s2 ? $"; set your cab's TERMINAL No. to {s2}." : "."));
    }

    private static string Display(HubLm lm) => string.IsNullOrWhiteSpace(lm.Name) ? lm.Id : lm.Name!;
}
