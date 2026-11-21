using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Cards.Battle;
using ServerInfinite.Models.Cards.MobileSuit;
using ServerInfinite.Persistence;
using ServerInfinite.PlayerList;
using Xunit;

namespace Server.Tests;

// exvs2-lobbies 2026-11-19: CardFlair.Read from the card database (fake data only).
public sealed class CardFlairDbTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServerDbContext _db;

    public CardFlairDbTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new ServerDbContext(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private CardProfile NewCard(string session)
    {
        var card = new CardProfile
        {
            AccessCode = "ac-" + session, ChipId = "chip-" + session, SessionId = session, UserName = "PILOT",
            IsNewCard = false, DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
        };
        _db.CardProfiles.Add(card);
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        return card;
    }

    [Fact]
    public void ReadsFirstNonZeroFavoriteBadgeAndSoloClassGrade()
    {
        var card = NewCard("s1");
        _db.FavouriteMobileSuitDbSet.Add(new FavouriteMobileSuit { CardId = card.Id, CardProfile = card, MstMobileSuitId = 0 });
        _db.FavouriteMobileSuitDbSet.Add(new FavouriteMobileSuit { CardId = card.Id, CardProfile = card, MstMobileSuitId = 1234 });
        _db.FavouriteMobileSuitDbSet.Add(new FavouriteMobileSuit { CardId = card.Id, CardProfile = card, MstMobileSuitId = 999 });
        _db.PlayerLevelDbSet.Add(new PlayerLevel { CardId = card.Id, CardProfile = card, BadgeId = 12 });
        _db.SoloClassMatchRecordDbSet.Add(new SoloClassMatchRecord { CardId = card.Id, CardProfile = card, ClassId = 3, Grade = 4 });
        _db.TeamClassMatchRecordDbSet.Add(new TeamClassMatchRecord { CardId = card.Id, CardProfile = card, ClassId = 2, Grade = 9 });
        _db.SaveChangesAsync().GetAwaiter().GetResult();

        Assert.Equal(new CardFlair(1234, 12, 3, 4), CardFlair.Read(_db, card.Id));
    }

    [Fact]
    public void NewCardShowsOnlyItsStartingClass()
    {
        var card = NewCard("s2");
        // a new card starts as Pilot (class 1, no grade yet), with no favorite and no badge
        Assert.Equal(new CardFlair(0, 0, 1, 0), CardFlair.Read(_db, card.Id));
        Assert.Equal(CardFlair.None, CardFlair.Read(_db, 0));
    }
}
