using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.HubPass;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;

namespace ServerInfinite.Common.Friends;

internal sealed record FriendEnrollmentGrant(uint PilotId, string Card, string GatewayKeyId, string ApprovalHash,
    DateTimeOffset ApprovedUtc, long IssuedAt, string Nonce);

/// <summary>A Friend ID this gateway's own card database issued, with the card its binding names.</summary>
internal sealed record FriendIssuedIdentity(uint PilotId, string Card, DateTimeOffset IssuedUtc, DateTimeOffset BoundUtc);

/// <summary>Dedicated gateway approval attestations supplement, never replace, end-to-end card proofs.</summary>
internal static class FriendEnrollment
{
    internal const string Header = "X-Friends-Enrollment";
    internal const string GrantItem = "exvs2.friendsEnrollment";
    internal const string PriorBindingsItem = "exvs2.priorCardBindings";
    internal const string EligibilityItem = "exvs2.friendsEligibility";
    internal const string IssuedItem = "exvs2.friendsIssued";
    /// <summary>Audit reason hashed into the attestation for an automatic (gateway-issued) approval.</summary>
    internal const string AutoReason = "auto: gateway-issued";
    private const string Scheme = "exvs2-friends-enrollment-v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Claims(int Version, string Audience, uint PilotId, string Card, string GatewayKeyId,
        string Method, string PathAndQuery, string BodyHash, string ProofHash, string ApprovalHash,
        DateTimeOffset ApprovedUtc, long IssuedAt, string Nonce);

    internal static byte[]? Secret(string value)
    {
        var bytes = HubPassCrypto.FromB64(value);
        return bytes is { Length: 32 } ? bytes : null;
    }

    internal static bool Valid(CardServerConfig cfg)
    {
        var shared = cfg.Friends.Shared;
        var e = shared.Enrollment;
        if (!e.Enabled) return true;
        if (!shared.RequireSeededIdentities || shared.Mode is not ("gateway" or "authority") ||
            e.Audience.Length is < 1 or > 128 || e.Audience.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.') ||
            e.MaxAgeSeconds is < 5 or > 120) return false;
        if (e.AutoApproveIssuedIdentities && shared.Mode != "gateway") return false;
        if (shared.Mode == "gateway")
            return !string.IsNullOrWhiteSpace(e.EligibilityFile) && e.GatewayKeyId.Length is > 0 and <= 64 &&
                Secret(e.GatewaySecret) is not null && e.Gateways.Count == 0 &&
                shared.AuthorityKey.Split('.') is { Length: 3 } parts && parts[1] == e.GatewayKeyId;
        return e.Gateways.Count is > 0 and <= 100 && string.IsNullOrEmpty(e.GatewaySecret) &&
            string.IsNullOrEmpty(e.GatewayKeyId) && string.IsNullOrEmpty(e.EligibilityFile) &&
            e.Gateways.Select(g => g.KeyId).Distinct(StringComparer.Ordinal).Count() == e.Gateways.Count &&
            e.Gateways.Select(g => g.Secret).Distinct(StringComparer.Ordinal).Count() == e.Gateways.Count &&
            e.Gateways.All(g => shared.GatewayKeyIds.Contains(g.KeyId, StringComparer.Ordinal) &&
                Secret(g.Secret) is not null && g.Secret != cfg.OnlineTag.TagSecret && g.MaxIdentities is > 0 and <= 200_000);
    }

    internal static string? Create(HttpContext http, CardServerConfig cfg, uint pilot, string card)
    {
        var e = cfg.Friends.Shared.Enrollment;
        if (!e.Enabled) return null;
        if (http.Items[PriorBindingsItem] is not Dictionary<uint, string> prior || prior.GetValueOrDefault(pilot) != card ||
            http.Items[EligibilityItem] is not FriendEligibilityLedger ledger) return null;
        var approval = ledger.Entries.SingleOrDefault(p => p.PilotId == pilot && p.Card == card && !p.Revoked) ??
            AutoApproval(http, e, ledger, pilot, card);
        if (approval is null) return null;
        var approvedHash = PilotProof.BodyHash(JsonSerializer.SerializeToUtf8Bytes(approval, Json));
        var claims = new Claims(1, e.Audience, pilot, card, e.GatewayKeyId, http.Request.Method,
            http.Request.Path + http.Request.QueryString, BodyHash(http), ProofHash(http), approvedHash,
            approval.ApprovedUtc, DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            HubPassCrypto.B64(RandomNumberGenerator.GetBytes(18)));
        var payload = HubPassCrypto.B64(JsonSerializer.SerializeToUtf8Bytes(claims, Json));
        var signature = HMACSHA256.HashData(Secret(e.GatewaySecret) ?? throw Invalid(),
            Encoding.UTF8.GetBytes(Scheme + "." + payload));
        return payload + "." + HubPassCrypto.B64(signature);
    }

    /// <summary>
    /// Opt-in approval for an identity this gateway's own card database issued to this card
    /// (<see cref="FindIssuedAsync"/>). Any ledger entry for the Friend ID or the card, revoked or not, blocks it, so an
    /// operator revoke (or a conflicting manual approval) always wins. The time is the binding's, so the approval hash
    /// stays stable across requests like a manual one.
    /// </summary>
    private static FriendEligibilityApproval? AutoApproval(HttpContext http, FriendEnrollmentConfigurations e,
        FriendEligibilityLedger ledger, uint pilot, string card)
    {
        if (!e.AutoApproveIssuedIdentities || http.Items[IssuedItem] is not FriendIssuedIdentity issued ||
            issued.PilotId != pilot || issued.Card != card ||
            ledger.Entries.Any(p => p.PilotId == pilot || p.Card == card)) return null;
        return new(pilot, card, issued.BoundUtc, AutoReason, false);
    }

    /// <summary>
    /// Looks up gateway-issued provenance for the acting pilot and stores it for <see cref="Create"/>. Does nothing
    /// unless auto-approval is on, the pilot was already bound to this card before the request, and the operator ledger
    /// has no entry for the Friend ID or card.
    /// </summary>
    internal static async Task PrepareIssuedAsync(HttpContext http, CardServerConfig cfg, uint pilot, string card)
    {
        var e = cfg.Friends.Shared.Enrollment;
        if (!e.Enabled || !e.AutoApproveIssuedIdentities || cfg.Friends.Shared.Mode != "gateway" ||
            http.Items[PriorBindingsItem] is not Dictionary<uint, string> prior || prior.GetValueOrDefault(pilot) != card ||
            http.Items[EligibilityItem] is not FriendEligibilityLedger ledger ||
            ledger.Entries.Any(p => p.PilotId == pilot || p.Card == card)) return;
        var found = await FindIssuedAsync(http.RequestServices.GetService<ServerDbContext>(),
            http.RequestServices.GetService<TagKeyStore>(), pilot, PilotId.ServerId, http.RequestAborted);
        if (found is not null && found.Card == card) http.Items[IssuedItem] = found;
    }

    /// <summary>
    /// The identity this server's own card database issued, or null. All must hold: a card server id is set; the Friend
    /// ID carries it; its local card row exists, was created by this server's new-card path under that same server id
    /// (provenance recorded at allocation, so older, copied or hand-made rows have none), and finished registration; and
    /// the pilot's card binding was made after the allocation. The binding's card is the one that is eligible.
    /// </summary>
    internal static async Task<FriendIssuedIdentity?> FindIssuedAsync(ServerDbContext? db, TagKeyStore? keys, uint pilot,
        int serverId, CancellationToken ct = default)
    {
        if (db is null || keys is null || serverId <= 0 || pilot < PilotId.Block || pilot / (uint)PilotId.Block != (uint)serverId) return null;
        var local = (int)(pilot % (uint)PilotId.Block);
        if (local <= 0 || keys.BindingRecordOf(pilot) is not { } binding || !HubPassCrypto.IsPassId(binding.PassId)) return null;
        var row = await db.CardProfiles.AsNoTracking().Where(c => c.Id == local)
            .Select(c => new { c.IsNewCard, c.FriendIdIssuedUtc, c.FriendIdIssuedServerId }).FirstOrDefaultAsync(ct);
        if (row is not { IsNewCard: false, FriendIdIssuedUtc: { } issued, FriendIdIssuedServerId: { } by } || by != serverId) return null;
        var issuedUtc = AsUtc(issued);
        var boundUtc = AsUtc(binding.BoundUtc);
        return boundUtc >= issuedUtc ? new FriendIssuedIdentity(pilot, binding.PassId, issuedUtc, boundUtc) : null;
    }

    private static DateTimeOffset AsUtc(DateTime t) => new(t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc));

    internal static FriendEnrollmentGrant? Verify(HttpContext http, CardServerConfig cfg, uint pilot, string card)
    {
        if (!http.Request.Headers.TryGetValue(Header, out var header)) return null;
        var e = cfg.Friends.Shared.Enrollment;
        if (!e.Enabled || header.Count != 1 || header.ToString().Length > 4096 ||
            http.Items[TagCaller.ItemKey] is not TagCaller { Key: { Trusted: false, ServerId: 0 } key }) throw Invalid();
        var gateway = e.Gateways.SingleOrDefault(g => g.KeyId == key.Id);
        if (gateway is null || key.Revoked) throw Invalid();
        var parts = header.ToString().Split('.');
        if (parts.Length != 2) throw Invalid();
        var signature = HubPassCrypto.FromB64(parts[1]);
        var bytes = HubPassCrypto.FromB64(parts[0]);
        if (signature is not { Length: 32 } || bytes is null) throw Invalid();
        var expected = HMACSHA256.HashData(Secret(gateway.Secret) ?? throw Invalid(),
            Encoding.UTF8.GetBytes(Scheme + "." + parts[0]));
        if (!CryptographicOperations.FixedTimeEquals(signature, expected)) throw Invalid();
        Claims? c;
        try { c = JsonSerializer.Deserialize<Claims>(bytes, Json); }
        catch (JsonException) { throw Invalid(); }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (c is null || c.Version != 1 || c.Audience != e.Audience || c.PilotId != pilot || c.Card != card ||
            c.GatewayKeyId != key.Id || c.Method != http.Request.Method || c.PathAndQuery != http.Request.Path + http.Request.QueryString ||
            c.BodyHash != BodyHash(http) || c.ProofHash != ProofHash(http) ||
            c.IssuedAt < now - e.MaxAgeSeconds || c.IssuedAt > now + 5 ||
            c.ApprovedUtc == default || c.ApprovedUtc.ToUnixTimeSeconds() > c.IssuedAt ||
            !HubPassCrypto.IsNonce(c.Nonce) || c.ApprovalHash is not { Length: 64 } ||
            !c.ApprovalHash.All(char.IsAsciiHexDigit)) throw Invalid();
        return new(pilot, card, key.Id, c.ApprovalHash, c.ApprovedUtc, c.IssuedAt, c.Nonce);
    }

    private static string BodyHash(HttpContext http) => http.Items[PilotProof.BodyHashItem] as string ?? throw Invalid();
    private static string ProofHash(HttpContext http) =>
        PilotProof.BodyHash(Encoding.UTF8.GetBytes(http.Request.Headers[PilotProof.Header].ToString()));
    private static SharedFriendsException Invalid() => new("friends-identity-unseeded",
        "Online Friend ID approval is missing or invalid. Ask the operators to check the approved binding and enrollment gateway.", 403);
}

internal sealed class FriendEligibilityLedger
{
    [JsonRequired]
    public int Version { get; set; } = 1;
    [JsonRequired]
    public List<FriendEligibilityApproval> Entries { get; set; } = new();
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal const int MaxEntries = 20_000;

    internal static FriendEligibilityLedger Read(string path)
    {
        if (!File.Exists(path)) return new();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Approval ledger exceeds its bound.");
        var ledger = JsonSerializer.Deserialize<FriendEligibilityLedger>(stream, Json) ?? throw new JsonException("Missing approval ledger.");
        if (ledger.Version != 1 || ledger.Entries is null || ledger.Entries.Count > MaxEntries ||
            ledger.Entries.Any(e => e is null) ||
            ledger.Entries.Select(e => e.PilotId).Distinct().Count() != ledger.Entries.Count ||
            ledger.Entries.Any(e => e.PilotId == 0 || !HubPassCrypto.IsPassId(e.Card) || e.ApprovedUtc == default ||
                e.ApprovedUtc > DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(e.Reason) || e.Reason.Length > 500) ||
            ledger.Entries.Where(e => !e.Revoked).Select(e => e.Card).Distinct(StringComparer.Ordinal).Count() != ledger.Entries.Count(e => !e.Revoked))
            throw new JsonException("Invalid approval ledger.");
        return ledger;
    }
}

internal sealed record FriendEligibilityApproval(uint PilotId, string Card, DateTimeOffset ApprovedUtc, string Reason, bool Revoked);
