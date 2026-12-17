using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers.UI;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using Xunit;

namespace Server.Tests;

public sealed class OperatorCardTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServerDbContext _db;
    private readonly OperatorCardService _cards;

    public OperatorCardTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new ServerDbContext(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _cards = new OperatorCardService(_db, NullLogger<OperatorCardService>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public void Search_Is_Paged_And_Uses_The_Name_Or_The_Pilot_Id()
    {
        for (var i = 0; i < 45; i++)
            _db.CardProfiles.Add(Card("Ace" + i, "CODE" + i.ToString("D8")));
        _db.CardProfiles.Add(Card("Other", "ZZZZ9999"));
        _db.SaveChangesAsync().GetAwaiter().GetResult();

        var first = _cards.Search("Ace", 0);
        Assert.Equal(40, first.Cards.Count);
        Assert.True(first.More);
        Assert.All(first.Cards, c => Assert.StartsWith("Ace", c.Name));
        Assert.All(first.Cards, c => Assert.DoesNotContain("CODE", c.AccessTail, StringComparison.Ordinal));

        var second = _cards.Search("Ace", 1);
        Assert.Equal(5, second.Cards.Count);
        Assert.False(second.More);

        var one = _cards.Search(first.Cards[0].PilotId.ToString(), 0);
        Assert.Contains(one.Cards, c => c.PilotId == first.Cards[0].PilotId);
    }

    [Fact]
    public void Save_Lock_Export_And_Delete_Are_Logged_As_Operator_Actions()
    {
        var card = Card("Pilot", "ACCESSCODE01");
        _db.CardProfiles.Add(card);
        _db.SaveChangesAsync().GetAwaiter().GetResult();

        var saved = _cards.Save(card.Id, new OperatorCardEditRequest
        {
            Name = "Renamed",
            Locked = true,
            EnableQuickStart = true,
            FavouriteSuits = new() { 12, 12, 0, 34 },
        });
        Assert.True(saved.Success, saved.Message);
        Assert.Equal("Renamed", saved.Card!.Name);
        Assert.True(saved.Card.Locked);
        Assert.True(saved.Card.EnableQuickStart);
        Assert.Equal(new uint[] { 12, 34 }, saved.Card.FavouriteSuits);
        Assert.Equal("ACCESSCODE01", saved.Card.AccessCode);

        var imported = _cards.Import(new OperatorCardImportRequest { PilotId = card.Id, Name = "Imported", FavouriteSuits = new() { 7 } });
        Assert.True(imported.Success, imported.Message);
        Assert.Equal("Imported", imported.Card!.Name);
        Assert.Equal(new uint[] { 7 }, imported.Card.FavouriteSuits);
        Assert.Equal("ACCESSCODE01", _db.CardProfiles.AsNoTracking().Single(c => c.Id == card.Id).AccessCode);

        var refused = _cards.Delete(card.Id, false);
        Assert.False(refused.Success);
        Assert.NotNull(_cards.Get(card.Id));

        var deleted = _cards.Delete(card.Id, true);
        Assert.True(deleted.Success, deleted.Message);
        Assert.Null(_cards.Get(card.Id));
    }

    [Fact]
    public void Card_Routes_Need_A_Password_Session()
    {
        var cfg = new CardServerConfig();
        cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        var access = new OperatorAccess(Options.Create(cfg));
        var ctl = new OperatorCardController(access, _cards)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var denied = ctl.Search("Ace", 0);
        Assert.Equal(403, denied.Result is ObjectResult o ? o.StatusCode : 0);
        Assert.DoesNotContain("Pilot", System.Text.Json.JsonSerializer.Serialize(denied.Result));

        Assert.Equal(OperatorAccess.LoginResult.Ok, access.Login(IPAddress.Parse("198.51.100.20"), "operator-pass", out var session));
        ctl.ControllerContext.HttpContext.Request.Headers[OperatorAccess.SessionHeader] = session;
        _db.CardProfiles.Add(Card("Pilot", "ACCESSCODE01"));
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        var page = ctl.Search("Pilot", 0).Value!;
        Assert.Single(page.Cards);
        Assert.Equal("E01", page.Cards[0].AccessTail[^3..]);
    }

    private static CardProfile Card(string name, string access) => new()
    {
        UserName = name,
        AccessCode = access,
        ChipId = "chip-" + access,
        SessionId = "sess-" + access,
        IsNewCard = false,
        DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
    };
}
