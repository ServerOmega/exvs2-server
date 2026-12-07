using System.Globalization;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

/// <summary>
/// [2026-11-22 tag keys] <c>Server-Infinite tag-keys …</c>: manage per-card-server keys and invite codes from the shell
/// (docs/TAG-KEYS.md). Edits the state file (OnlineTag.TagKeyStateFile); a running server picks the change up within a
/// couple of seconds. Never prints a key; an invite code is printed once, when it is made.
/// </summary>
public static class TagKeysCli
{
    public const string Usage = """
        Usage: Server-Infinite tag-keys <command> [--file tag_keys.json]
          mode                         show OnlineTag.TagAccess from Configurations/server.json
          list                         card server keys (id, server id, label, created, last seen, state)
          revoke <keyId>               block a key (its server id stays taken until reset)
          reset <keyId>                forget a key; that card server can register again
          trust <keyId> | untrust <keyId>   let a key act like the shared secret (no pilot checks), or undo it
          release-pilot <pilotId>      let another card server's key act for this player
          invite create [--uses N] [--days D] [--note text]   make an invite code (shown once)
          invite list                  invite codes (id, uses, expiry, state; never the code)
          invite revoke <inviteId>     stop an invite code from working
        """;

    public static int Run(string[] args, TextWriter? output = null, Func<CardServerConfig>? loadConfig = null)
    {
        var o = output ?? Console.Out;
        var list = args.ToList();
        string? file = TakeOption(list, "--file");
        CardServerConfig? cfg = null;
        CardServerConfig Cfg() => cfg ??= (loadConfig ?? LoadConfig)();
        if (list.Count == 0 || list[0] is "help" or "-h" or "--help") { o.WriteLine(Usage); return list.Count == 0 ? 2 : 0; }
        file ??= string.IsNullOrWhiteSpace(Cfg().OnlineTag.TagKeyStateFile) ? "tag_keys.json" : Cfg().OnlineTag.TagKeyStateFile;
        var store = new TagKeyStore(file);
        string Arg(int i) => list.Count > i ? list[i] : "";
        switch (list[0])
        {
            case "mode":
                o.WriteLine($"TagAccess = {TagAccess.Name(TagAccess.Parse(Cfg().OnlineTag.TagAccess))}; shared secret {(string.IsNullOrEmpty(Cfg().OnlineTag.TagSecret) ? "not set" : "set")}; state file {file}");
                return 0;
            case "list":
                var keys = store.Keys();
                if (keys.Count == 0) { o.WriteLine("No card server keys."); return 0; }
                o.WriteLine("id            server  state     created (UTC)      last seen (UTC)    pilots  label");
                foreach (var k in keys)
                    o.WriteLine($"{k.Id,-13} {k.ServerId,6}  {(k.Revoked ? "revoked" : k.Trusted ? "trusted" : "active"),-8}  {k.CreatedUtc:yyyy-MM-dd HH:mm}   {(k.LastSeenUtc is { } ls ? ls.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "-"),-16}   {store.PilotClaimCount(k.Id),6}  {k.Label}");
                return 0;
            case "revoke": return Done(o, store.Revoke(Arg(1)), "Revoked " + Arg(1) + ".", "No key " + Arg(1) + ".");
            case "reset": return Done(o, store.Reset(Arg(1)), "Reset " + Arg(1) + ": that card server can register again.", "No key " + Arg(1) + ".");
            case "trust": return Done(o, store.SetTrusted(Arg(1), true), "Trusted " + Arg(1) + ".", "No key " + Arg(1) + ".");
            case "untrust": return Done(o, store.SetTrusted(Arg(1), false), "Untrusted " + Arg(1) + ".", "No key " + Arg(1) + ".");
            case "release-pilot":
                if (!uint.TryParse(Arg(1), NumberStyles.None, CultureInfo.InvariantCulture, out var pilot)) { o.WriteLine("release-pilot needs a pilot id."); return 2; }
                return Done(o, store.ReleasePilot(pilot), $"Released pilot {pilot}.", $"Pilot {pilot} had no claim.");
            case "invite":
                switch (Arg(1))
                {
                    case "create":
                        var uses = int.TryParse(TakeOption(list, "--uses"), out var u) ? u : Cfg().OnlineTag.InviteDefaultUses;
                        var days = double.TryParse(TakeOption(list, "--days"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : Cfg().OnlineTag.InviteDefaultDays;
                        var note = TakeOption(list, "--note");
                        var (rec, code) = store.CreateInvite(uses, days, note);
                        o.WriteLine($"Invite {rec.Id}: {code}");
                        o.WriteLine($"  uses {(rec.MaxUses == 0 ? "unlimited" : rec.MaxUses.ToString(CultureInfo.InvariantCulture))}, " +
                                    $"expires {(rec.ExpiresUtc is { } e ? e.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) : "never")}. " +
                                    "The code is not stored; copy it now.");
                        if (TagAccess.Parse(Cfg().OnlineTag.TagAccess) != TagAccessMode.Invite)
                            o.WriteLine("  Note: OnlineTag.TagAccess is not \"invite\", so registration does not ask for this code.");
                        return 0;
                    case "list":
                        var inv = store.Invites();
                        if (inv.Count == 0) { o.WriteLine("No invite codes."); return 0; }
                        o.WriteLine("id        uses     state    created (UTC)      expires (UTC)      note");
                        foreach (var i in inv)
                            o.WriteLine($"{i.Id,-9} {i.Uses + "/" + (i.MaxUses == 0 ? "inf" : i.MaxUses.ToString(CultureInfo.InvariantCulture)),-8} {State(i, store.UtcNow()),-8} {i.CreatedUtc:yyyy-MM-dd HH:mm}   {(i.ExpiresUtc is { } x ? x.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "never"),-16}   {i.Note}");
                        return 0;
                    case "revoke": return Done(o, store.RevokeInvite(Arg(2)), "Revoked invite " + Arg(2) + ".", "No invite " + Arg(2) + ".");
                }
                break;
        }
        o.WriteLine(Usage);
        return 2;
    }

    public static string State(TagInviteCodeRecord i, DateTime now) =>
        i.Revoked ? "revoked" : i.ExpiresUtc is { } e && now > e ? "expired" : i.MaxUses > 0 && i.Uses >= i.MaxUses ? "used" : "active";

    private static int Done(TextWriter o, bool ok, string yes, string no)
    {
        o.WriteLine(ok ? yes : no);
        return ok ? 0 : 1;
    }

    private static string? TakeOption(List<string> list, string name)
    {
        var i = list.IndexOf(name);
        if (i < 0) return null;
        string? v = i + 1 < list.Count ? list[i + 1] : null;
        list.RemoveRange(i, v is null ? 1 : 2);
        return v;
    }

    private static CardServerConfig LoadConfig()
    {
        var c = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine("Configurations", "server.json"), optional: true)
            .AddEnvironmentVariables()
            .Build();
        var cfg = new CardServerConfig();
        c.GetSection(CardServerConfig.CARD_SERVER_SECTION).Bind(cfg);
        return cfg;
    }
}
