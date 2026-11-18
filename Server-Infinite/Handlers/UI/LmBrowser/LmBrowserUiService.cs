using Microsoft.Extensions.Options;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Handlers.UI.LmBrowser;

/// <summary>
/// [exvs2-lobbies 2026-11-18] WebUI LM list / LM picker / launcher pairing. The public list needs no card; everything
/// about "your" relay needs the card's access code + chip id in the POST body (as on every /ui page). Replies never
/// hold the hub address, tokens, join codes, IPs, serials or card data; other homes' relay names are masked.
/// </summary>
public class LmBrowserUiService
{
    private readonly ServerDbContext _context;
    private readonly LmDirectory _dir;
    private readonly LmPreferenceStore _prefs;
    private readonly PrivateCodeLimiter _limiter;
    private readonly LmBrowserConfigurations _cfg;
    private readonly ILogger<LmBrowserUiService> _log;
    private readonly ISeatControl _seat;
    /// <summary>Web seat changes per card: each one is a hub connection and a file write on the player's PC.</summary>
    private static readonly PrivateCodeLimiter SeatLimiter = new() { Max = 10, Window = TimeSpan.FromMinutes(1) };

    public LmBrowserUiService(ServerDbContext context, LmDirectory dir, LmPreferenceStore prefs, PrivateCodeLimiter limiter,
        IOptions<CardServerConfig> options, ILogger<LmBrowserUiService> log, ISeatControl? seat = null)
    {
        _seat = seat ?? new DisabledSeatControl();
        _context = context;
        _dir = dir;
        _prefs = prefs;
        _limiter = limiter;
        _cfg = options.Value.LmBrowser;
        _log = log;
    }

    public bool Enabled => _cfg.Enabled;

    private int RefreshSeconds => (int)Math.Max(3, _dir.MaxAge.TotalSeconds);

    private CardProfile? Card(BasicCardRequest r) =>
        string.IsNullOrEmpty(r.AccessCode) || string.IsNullOrEmpty(r.ChipId)
            ? null
            : _context.CardProfiles.FirstOrDefault(x => x.AccessCode == r.AccessCode && x.ChipId == r.ChipId);

    private static string HubDownMessage(HubError e) => e switch
    {
        HubError.NotConfigured or HubError.ProgramMissing => "The LM list isn't set up on this server yet.",
        HubError.Auth => "The relay hub didn't accept this server's token.",
        HubError.Timeout => "The relay hub didn't answer in time. Trying again shortly.",
        HubError.Unreachable => "Can't reach the relay hub right now.",
        HubError.BadOutput => "The relay program is too old for the LM list (needs 0.3.2 or newer with --json).",
        _ => "The LM list isn't available right now.",
    };

    private LmListResponse ListReply(LmDirectory.Snapshot s, string? myRelay, LmPreference? pref)
    {
        var res = new LmListResponse
        {
            Success = s.Ok, Status = s.Ok ? "Ok" : "HubDown", Stale = s.Stale, UpdatedUtc = s.UpdatedUtc, RefreshSeconds = RefreshSeconds,
            Message = s.Ok ? (s.Stale ? HubDownMessage(s.Error) + " Showing the last list." : null) : HubDownMessage(s.Error),
            Lms = s.Lms.Select(l => SeatRules.ToItem(l, myRelay, pref?.LmId)).ToList(),
        };
        return res;
    }

    /// <summary>GET ui/lms: public LMs with masked seats (nobody is "You").</summary>
    public async Task<LmListResponse> PublicList(CancellationToken ct) => ListReply(await _dir.GetAsync(ct), null, null);

    /// <summary>POST ui/lms/mine: the same list with your relay's seats as "You", your pick and your pairing.</summary>
    public async Task<LmListResponse> Mine(LmMineRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return new LmListResponse { Success = false, Status = "Invalid", Message = "Card not found. Log in again." };
        var cardRef = _prefs.CardRef(r.AccessCode, r.ChipId);
        var pref = _prefs.Get(cardRef);
        var snap = await _dir.GetAsync(ct);
        var res = ListReply(snap, pref?.RelayName, pref);
        if (pref is { IsPrivate: true, LmId: not null } && res.Lms.All(l => l.Id != pref.LmId))
            res.Lms.Insert(0, new LmItem { Id = pref.LmId, Name = pref.LmName ?? pref.LmId, IsPrivate = true, IsYourPick = true,
                Description = "Private LM: seats show in the launcher (it has the join code)." });
        res.You = await YouAsync(pref, snap.Lms, ct);
        return res;
    }

    /// <summary>Your pairing plus your relay's seat-change state and the TERMINAL No. your cab is set to.</summary>
    private async Task<LmPairingInfo> YouAsync(LmPreference? p, IReadOnlyList<HubLm> lms, CancellationToken ct)
    {
        var you = Pairing(p, lms);
        if (!_seat.Available) { you.SeatChange = "Unavailable"; return you; }
        if (p?.RelayName is null) { you.SeatChange = "NotPaired"; return you; }
        if (string.IsNullOrEmpty(p.SeatCode)) { you.SeatChange = "NeedCode"; return you; }
        var r = await _seat.StatusAsync(p.RelayName, p.SeatCode, ct);
        you.RelayLmId = r.RelayLm;
        if (r.Error != HubError.None) { you.SeatChange = "HubDown"; return you; }
        switch (r.Status)
        {
            case "Status" when r.Allow == true:
                you.SeatChange = r.Configured == true ? "On" : "NotConfigured";
                you.CabSeat = r.CabSeat;
                you.CabRunning = r.CabRunning == true;
                break;
            case "Status": you.SeatChange = "Off"; break;
            case "Timeout": you.SeatChange = "RelayOffline"; break;
            default: you.SeatChange = r.Status; break;
        }
        return you;
    }

    /// <summary>Upper case letters and digits only ("k7m2-q9xd" = "K7M2Q9XD"), as the relay compares them.</summary>
    public static string NormalizePairCode(string? s) => new((s ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>POST ui/lms/pairweb: pair this card with a relay by name + the pair code that relay shows. The code is
    /// checked with the relay first, so a card can only pair with a relay whose console (or file) its owner can see.</summary>
    public async Task<LmPickResponse> PairWeb(LmWebPairRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return Fail("Invalid", "Card not found. Log in again.");
        var name = (r.RelayName ?? "").Trim();
        if (!NameMask.IsValidRelayName(name)) return Fail("Invalid", "Relay names are 1-32 letters, digits, '-', '_' or '.' (your relay's --relay-id).");
        var code = NormalizePairCode(r.PairCode);
        if (code.Length is < 6 or > 16) return Fail("Invalid", "Enter the pair code your relay shows (like K7M2-Q9XD).");
        var cardRef = _prefs.CardRef(r.AccessCode, r.ChipId);
        if (!_seat.Available) return Fail("Unavailable", "Seat change isn't set up on this server.");
        if (!_limiter.TryAcquire("pair:" + cardRef)) return Fail("Invalid", "Too many pairing attempts. Wait a few minutes.");
        var st = await _seat.StatusAsync(name, code, ct);
        var snap = await _dir.GetAsync(ct);
        LmPickResponse No(string status, string msg) => new() { Success = false, Status = status, Message = msg, You = Pairing(_prefs.Get(cardRef), snap.Lms) };
        if (st.Error != HubError.None) return No("HubDown", HubDownMessage(st.Error) + " Nothing was changed.");
        switch (st.Status)
        {
            case "Status" when st.Allow == true: break;
            case "Status": return No("SeatChangeOff", "Seat change is off in that relay. Turn it on there (--allow-seat-change, or the launcher's checkbox), then pair again.");
            case "PairCodeWrong": return No("PairCodeWrong", "That code isn't that relay's. Use the pair code your relay shows on its console (seat-pair.code).");
            case "RelayOffline" or "Timeout": return No("RelayOffline", "That relay isn't connected to this server's hub. Start it first, then pair.");
            case "Unsupported": return No("Unsupported", "That relay is too old for web pairing. Update it.");
            default: return No(st.Status, st.Message ?? "Pairing failed.");
        }
        var p = _prefs.Pair(cardRef, name, code);
        _log.LogInformation("LM relay paired from the web (pair code checked): card {Card} relay {Relay}", cardRef[..6], NameMask.Mask(name));
        return new LmPickResponse
        {
            Success = true, Status = "Ok",
            Message = $"Paired with your relay. Click a free seat on its LM to set your cab's TERMINAL No.",
            You = await YouAsync(p, snap.Lms, ct),
        };
    }

    /// <summary>POST ui/lms/seat: your relay sets your cab's TERMINAL No. to a free seat (it checks the setting, the
    /// pair code and that the cab is closed; the hub checks the seat is free and then holds it for your relay).</summary>
    public async Task<LmSeatChangeResponse> SetSeat(LmSeatRequest r, CancellationToken ct)
    {
        LmSeatChangeResponse F(string status, string msg, LmPairingInfo? you = null) => new() { Success = false, Status = status, Message = msg, Seat = r.Seat, You = you };
        var card = Card(r);
        if (card is null) return F("Invalid", "Card not found. Log in again.");
        var lmId = (r.LmId ?? "").Trim();
        if (!NameMask.IsValidLmId(lmId) || r.Seat is < 1 or > SeatRules.Seats) return F("Invalid", "Seats are 1 to 16 on an LM from the list.");
        var testMenu = $"Set your cab to seat {r.Seat} in the test menu (TERMINAL No.).";
        if (!_seat.Available) return F("Unavailable", testMenu);
        var cardRef = _prefs.CardRef(r.AccessCode, r.ChipId);
        var pref = _prefs.Get(cardRef);
        if (pref?.RelayName is null) return F("NotPaired", "Not paired: pair your relay first (LM Seats on your card's menu). Or: " + testMenu);
        if (string.IsNullOrEmpty(pref.SeatCode)) return F("NeedCode", "Pair your relay with its pair code first (LM Seats on your card's menu). Or: " + testMenu);
        if (!SeatLimiter.TryAcquire(cardRef)) return F("Invalid", "Too many seat changes. Wait a minute.");

        var res = await _seat.SetAsync(pref.RelayName, lmId, r.Seat, pref.SeatCode, ct);
        _log.LogInformation("Web seat change: card {Card} relay {Relay} lm {Lm} seat {Seat} -> {Status}",
            cardRef[..6], NameMask.Mask(pref.RelayName), lmId, r.Seat, res.Error == HubError.None ? res.Status : "HubDown");
        var snap = await _dir.GetAsync(ct, res.Ok ? TimeSpan.Zero : null);
        var you = await YouAsync(pref, snap.Lms, ct);
        if (res.Error != HubError.None) return F("HubDown", HubDownMessage(res.Error) + " Nothing was changed.", you);
        if (res.Ok)
            return new LmSeatChangeResponse
            {
                Success = true, Status = "Ok", Seat = r.Seat, HoldSeconds = res.HoldSeconds, You = you,
                Message = $"Seat {r.Seat} set. Boot your cab." + (res.HoldSeconds is int h and > 0 ? $" The seat is kept for you for {h} s." : ""),
            };
        var msg = res.Status switch
        {
            "CabRunning" => "Close your cab first.",
            "SeatChangeOff" => "Seat change is off in your relay. " + testMenu,
            "NotConfigured" => "Your relay doesn't know where your cab's settings are (--pcb-config). " + testMenu,
            "PairCodeWrong" => "Your relay's pair code changed. Pair again with the code it shows.",
            "RelayOffline" => "Your relay isn't connected to the hub.",
            "Timeout" => "Your relay didn't answer. Try again.",
            "Unsupported" => "Your relay is too old for this. Update it, or: " + testMenu,
            "WrongLm" => $"Your relay is on LM '{res.RelayLm}'. Click a seat there.",
            "SeatTaken" => $"Seat {r.Seat} is taken. Pick a free one.",
            "SeatHeld" => $"Seat {r.Seat} is held for someone whose cab may come back. Pick a free one.",
            "LmFull" => "That LM is full.",
            "BadFile" => "Your relay couldn't read your cab's settings safely; nothing was changed. " + testMenu,
            "WriteFailed" => "Your relay couldn't save your cab's settings; nothing was changed. " + testMenu,
            _ => res.Message ?? "The seat wasn't changed.",
        };
        return F(res.Status, msg, you);
    }

    private static LmPairingInfo Pairing(LmPreference? p, IReadOnlyList<HubLm> lms)
    {
        var (playing, seats) = SeatRules.Playing(lms, p?.RelayName);
        return new LmPairingInfo
        {
            Paired = p?.RelayName is not null, RelayName = p?.RelayName, PairedUtc = p?.PairedUtc,
            PickLmId = p?.LmId, PickLmName = p?.LmName, PickSeat = p?.Seat, PickIsPrivate = p?.IsPrivate ?? false,
            ApplyWhenIdle = p?.ApplyWhenIdle ?? false, PickUtc = p?.LmId is null ? null : p.PickUtc,
            PlayingLmId = playing, PlayingSeats = seats,
        };
    }

    /// <summary>POST ui/lms/prefer: seat-protected pick on a list fetched right before (PickFreshSeconds).</summary>
    public async Task<LmPickResponse> Prefer(LmPickRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return Fail("Invalid", "Card not found. Log in again.");
        var lmId = (r.LmId ?? "").Trim();
        if (!NameMask.IsValidLmId(lmId)) return Fail("Invalid", "That isn't an LM id (1-32 of a-z 0-9 - _).");
        var cardRef = _prefs.CardRef(r.AccessCode, r.ChipId);
        var pref = _prefs.Get(cardRef);
        var snap = await _dir.GetAsync(ct, TimeSpan.FromSeconds(Math.Max(0, _cfg.PickFreshSeconds)));
        if (!snap.Ok || snap.Stale) return Fail("HubDown", HubDownMessage(snap.Error) + " Nothing was changed.");

        var lms = snap.Lms.ToList();
        var isPrivate = false;
        var code = r.JoinCode?.Trim();
        if (!string.IsNullOrEmpty(code) && lms.All(l => l.Id != lmId))
        {
            if (!_cfg.AllowPrivate || !_dir.Source.SupportsPrivate) return Fail("PrivateOff", "Private LMs can't be picked on this server's web page. Use the launcher.");
            if (code.Length > 64) return Fail("Invalid", "That join code is too long.");
            if (!_limiter.TryAcquire(cardRef)) return Fail("Invalid", "Too many join code attempts. Wait a few minutes.");
            var chk = await _dir.Source.CheckPrivateAsync(lmId, code, ct);
            if (!chk.Ok) return Fail("HubDown", HubDownMessage(chk.Error) + " Nothing was changed.");
            var lm = chk.Lms.FirstOrDefault(l => l.Id == lmId);
            if (lm is null) return Fail("WrongCode", "No private LM with that id and join code.");
            lms.Add(lm with { Private = true });
            isPrivate = true;
        }
        else if (lms.All(l => l.Id != lmId))
            return Fail("NotFound", "That LM isn't on the hub any more. Refresh the list. (A private LM needs its join code.)");

        var d = PickRules.Decide(lms, lmId, r.Seat, pref?.RelayName, r.ConfirmMove);
        if (!d.Allowed) return new LmPickResponse { Success = false, Status = d.Status, Message = d.Message, You = Pairing(pref, snap.Lms) };
        var chosen = lms.First(l => l.Id == lmId);
        pref = _prefs.SetPick(cardRef, lmId, string.IsNullOrWhiteSpace(chosen.Name) ? lmId : chosen.Name, r.Seat, isPrivate, d.ApplyWhenIdle);
        _log.LogInformation("LM pick saved: card {Card} lm {Lm} seat {Seat} private {Private} whenIdle {Idle}",
            cardRef[..6], isPrivate ? "(private)" : lmId, r.Seat?.ToString() ?? "-", isPrivate, d.ApplyWhenIdle);
        return new LmPickResponse
        {
            Success = true, Status = "Ok",
            Message = d.Message + (pref.RelayName is null ? " Sign in with this card in the launcher's LM Seats tab to pair your relay." : ""),
            You = Pairing(pref, snap.Lms),
        };
    }

    /// <summary>POST ui/lms/clear.</summary>
    public async Task<LmPickResponse> Clear(LmClearRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return Fail("Invalid", "Card not found. Log in again.");
        var cardRef = _prefs.CardRef(r.AccessCode, r.ChipId);
        var pref = _prefs.ClearPick(cardRef);
        var snap = await _dir.GetAsync(ct);
        return new LmPickResponse { Success = true, Status = "Cleared", Message = "Pick cleared: your relay uses the hub's default LM (or what you choose in the launcher).", You = Pairing(pref, snap.Lms) };
    }

    /// <summary>POST ui/lms/pair (launcher sign-in): remember this card's relay name and hand back its pick.</summary>
    public LmPairResponse Pair(LmPairRequest r)
    {
        var card = Card(r);
        if (card is null) return new LmPairResponse { Success = false, Status = "Invalid", Message = "Card not found." };
        var name = (r.RelayName ?? "").Trim();
        if (!NameMask.IsValidRelayName(name))
            return new LmPairResponse { Success = false, Status = "Invalid", Message = "Relay names are 1-32 letters, digits, '-', '_' or '.'." };
        var cardRef = _prefs.CardRef(r.AccessCode, r.ChipId);
        var code = NormalizePairCode(r.SeatCode);
        var p = _prefs.Pair(cardRef, name, code.Length is >= 6 and <= 16 ? code : null);
        _log.LogInformation("LM relay paired: card {Card} relay {Relay}", cardRef[..6], NameMask.Mask(name));
        return new LmPairResponse
        {
            Success = true, Status = "Ok", LmId = p.LmId, IsPrivate = p.IsPrivate, Seat = p.Seat, ApplyWhenIdle = p.ApplyWhenIdle,
            PickUtc = p.LmId is null ? null : p.PickUtc,
        };
    }

    private static LmPickResponse Fail(string status, string message) => new() { Success = false, Status = status, Message = message };
}
