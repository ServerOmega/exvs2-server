using System.Reflection;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Cards.MobileSuit;
using ServerInfinite.Models.Cards.Settings;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>
/// Operator card list and edits. Searches use the pilot id, the access code, or the start of the name,
/// one page at a time. Nothing here runs on the matchmaker.
/// </summary>
public sealed class OperatorCardService
{
    public const int PageSize = 40;
    public const int MaxName = 16;
    public const int MaxFavourites = 6;

    private readonly ServerDbContext _db;
    private readonly ILogger<OperatorCardService> _log;

    public OperatorCardService(ServerDbContext db, ILogger<OperatorCardService> log)
    {
        _db = db;
        _log = log;
    }

    public OperatorCardPageDto Search(string? query, int page)
    {
        page = Math.Max(0, page);
        var q = (query ?? "").Trim();
        if (q.Length > 64) q = q[..64];
        IQueryable<CardProfile> rows = _db.CardProfiles.AsNoTracking();
        if (q.Length > 0)
        {
            if (int.TryParse(q, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0)
                rows = rows.Where(c => c.Id == id || c.AccessCode == q || EF.Functions.Like(c.UserName, q + "%"));
            else if (q.Length >= 8 && q.All(char.IsLetterOrDigit))
                rows = rows.Where(c => c.AccessCode == q);
            else
                rows = rows.Where(c => EF.Functions.Like(c.UserName, q + "%"));
        }
        var slice = rows.OrderBy(c => c.Id).Skip(page * PageSize).Take(PageSize + 1)
            .Select(c => new OperatorCardRowDto
            {
                PilotId = c.Id,
                Name = c.UserName,
                AccessTail = c.AccessCode.Length <= 4 ? c.AccessCode : c.AccessCode.Substring(c.AccessCode.Length - 4),
                Locked = c.OperatorLocked,
            }).ToList();
        var more = slice.Count > PageSize;
        if (more) slice.RemoveAt(slice.Count - 1);
        return new OperatorCardPageDto { Cards = slice, Page = page, More = more };
    }

    public OperatorCardDetailDto? Get(int pilotId) => Load(pilotId);

    public OperatorCardSaveDto Save(int pilotId, OperatorCardEditRequest edit) =>
        Apply(pilotId, edit.Name, edit.Locked, edit.FixPositionRadar, edit.EnableQuickStart, edit.MarkerColorId, edit.FavouriteSuits, "saved");

    public OperatorCardSaveDto SetLocked(int pilotId, bool locked)
    {
        var current = Load(pilotId);
        if (current is null) return Missing();
        return Apply(pilotId, current.Name, locked, current.FixPositionRadar, current.EnableQuickStart, current.MarkerColorId, current.FavouriteSuits, locked ? "locked" : "unlocked");
    }

    public OperatorCardSaveDto Import(OperatorCardImportRequest file)
    {
        if (file.PilotId <= 0) return Fail("That file has no pilot ID.");
        var result = Apply(file.PilotId, file.Name, file.Locked, file.FixPositionRadar, file.EnableQuickStart, file.MarkerColorId, file.FavouriteSuits, "imported");
        return result;
    }

    public OperatorCardSaveDto Delete(int pilotId, bool confirm)
    {
        if (!confirm) return Fail("Confirm the delete before this card is removed.");
        if (!_db.CardProfiles.AsNoTracking().Any(c => c.Id == pilotId)) return Missing();
        using var tx = _db.Database.BeginTransaction();
        DeleteChildren(pilotId);
        var n = _db.CardProfiles.Where(c => c.Id == pilotId).ExecuteDelete();
        tx.Commit();
        if (n == 0) return Missing();
        _log.LogInformation("Operator card: deleted pilot {PilotId}", pilotId);
        return new OperatorCardSaveDto { Success = true, Message = "Card deleted." };
    }

    private OperatorCardSaveDto Apply(int pilotId, string? name, bool locked, bool radar, bool quick, int color, List<uint>? suits, string action)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length is < 1 or > MaxName) return Fail("Name must be 1 to 16 characters.");
        var colorId = Math.Clamp(color, 0, 99);
        var n = _db.CardProfiles.Where(c => c.Id == pilotId).ExecuteUpdate(s => s
            .SetProperty(c => c.UserName, trimmed)
            .SetProperty(c => c.OperatorLocked, locked)
            .SetProperty(c => c.UpdateTime, DateTime.UtcNow));
        if (n == 0) return Missing();

        var card = _db.CardProfiles.First(c => c.Id == pilotId);
        var setting = _db.GeneralSettingDbSet.FirstOrDefault(g => g.CardId == pilotId);
        if (setting is null)
        {
            setting = new GeneralSetting { CardId = pilotId, CardProfile = card, CreateTime = DateTime.UtcNow };
            _db.GeneralSettingDbSet.Add(setting);
        }
        setting.FixPositionRadar = radar;
        setting.EnableQuickStart = quick;
        setting.MarkerColorId = colorId;
        setting.UpdateTime = DateTime.UtcNow;

        var keep = (suits ?? new List<uint>()).Where(id => id > 0).Distinct().Take(MaxFavourites).ToList();
        _db.FavouriteMobileSuitDbSet.Where(f => f.CardId == pilotId).ExecuteDelete();
        foreach (var suit in keep)
        {
            _db.FavouriteMobileSuitDbSet.Add(new FavouriteMobileSuit
            {
                CardId = pilotId,
                CardProfile = card,
                MstMobileSuitId = suit,
                CreateTime = DateTime.UtcNow,
                UpdateTime = DateTime.UtcNow,
            });
        }
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        _log.LogInformation("Operator card: {Action} pilot {PilotId}", action, pilotId);
        return new OperatorCardSaveDto { Success = true, Message = "Saved.", Card = Load(pilotId) };
    }

    private OperatorCardDetailDto? Load(int pilotId)
    {
        var card = _db.CardProfiles.AsNoTracking().FirstOrDefault(c => c.Id == pilotId);
        if (card is null) return null;
        var setting = _db.GeneralSettingDbSet.AsNoTracking().FirstOrDefault(g => g.CardId == pilotId);
        var suits = _db.FavouriteMobileSuitDbSet.AsNoTracking().Where(f => f.CardId == pilotId && f.MstMobileSuitId > 0)
            .OrderBy(f => f.Id).Select(f => f.MstMobileSuitId).Take(MaxFavourites).ToList();
        return new OperatorCardDetailDto
        {
            PilotId = card.Id,
            Name = card.UserName,
            AccessCode = card.AccessCode,
            Locked = card.OperatorLocked,
            FixPositionRadar = setting?.FixPositionRadar ?? false,
            EnableQuickStart = setting?.EnableQuickStart ?? false,
            MarkerColorId = setting?.MarkerColorId ?? 0,
            FavouriteSuits = suits,
        };
    }

    private void DeleteChildren(int pilotId)
    {
        var method = typeof(OperatorCardService).GetMethod(nameof(DeleteRows), BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var entity in _db.Model.GetEntityTypes())
        {
            if (entity.ClrType == typeof(CardProfile)) continue;
            if (entity.GetTableName() is null || entity.GetViewName() is not null) continue;
            var cardId = entity.FindProperty("CardId");
            if (cardId is null || cardId.ClrType != typeof(int)) continue;
            method.MakeGenericMethod(entity.ClrType).Invoke(this, new object[] { pilotId });
        }
    }

    private void DeleteRows<T>(int pilotId) where T : class =>
        _db.Set<T>().Where(row => EF.Property<int>(row, "CardId") == pilotId).ExecuteDelete();

    private static OperatorCardSaveDto Missing() => Fail("No card has that pilot ID.");
    private static OperatorCardSaveDto Fail(string message) => new() { Success = false, Message = message };
}
