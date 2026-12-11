using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.Friends;
using ServerInfinite.HubPass;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

public sealed partial class SharedFriendsTests
{
    private const string EnrollmentAudience = "synthetic-friends-authority";
    private static readonly string EnrollmentSecret = HubPassCrypto.B64(Enumerable.Repeat((byte)79, 32).ToArray());

    private async Task<(Node Authority, TagRegisterResult Remote)> EnrollmentAuthority(int max = 500)
    {
        var cfg = Config("online-authority", "authority");
        cfg.Friends.Shared.RequireSeededIdentities = true;
        var keys = new TagKeyStore(cfg.OnlineTag.TagKeyStateFile);
        var remote = Key(keys, "reviewed-gateway");
        cfg.Friends.Shared.GatewayKeyIds.Add(remote.Record!.Id);
        cfg.Friends.Shared.Enrollment.Enabled = true;
        cfg.Friends.Shared.Enrollment.Audience = EnrollmentAudience;
        cfg.Friends.Shared.Enrollment.Gateways.Add(new() { KeyId = remote.Record.Id, Secret = EnrollmentSecret, MaxIdentities = max });
        return (await Start(cfg, keys), remote);
    }

    private CardServerConfig EnrollmentGatewayConfig(string name, Node authority, TagRegisterResult remote)
    {
        var cfg = Config(name, "gateway");
        cfg.Friends.Shared.RequireSeededIdentities = true;
        cfg.Friends.Shared.AuthorityUrl = authority.Http.BaseAddress!.ToString();
        cfg.Friends.Shared.AuthorityKey = remote.Key!;
        cfg.Friends.Shared.Enrollment.Enabled = true;
        cfg.Friends.Shared.Enrollment.Audience = EnrollmentAudience;
        cfg.Friends.Shared.Enrollment.GatewayKeyId = remote.Record!.Id;
        cfg.Friends.Shared.Enrollment.GatewaySecret = EnrollmentSecret;
        cfg.Friends.Shared.Enrollment.EligibilityFile = Path.Combine(_dir, name + "-approvals.json");
        return cfg;
    }

    private static string Attestation(TagRegisterResult remote, ECDsa card, uint pilot, string path,
        (byte[] Body, string Proof) signed, bool post)
    {
        var cfg = new CardServerConfig();
        cfg.Friends.Shared.Enrollment.Enabled = true;
        cfg.Friends.Shared.Enrollment.Audience = EnrollmentAudience;
        cfg.Friends.Shared.Enrollment.GatewayKeyId = remote.Record!.Id;
        cfg.Friends.Shared.Enrollment.GatewaySecret = EnrollmentSecret;
        var pass = HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());
        var http = new DefaultHttpContext();
        http.Request.Method = post ? "POST" : "GET";
        var parts = path.Split('?', 2);
        http.Request.Path = parts[0];
        if (parts.Length == 2) http.Request.QueryString = new("?" + parts[1]);
        http.Request.Headers[PilotProof.Header] = signed.Proof;
        http.Items[PilotProof.BodyHashItem] = PilotProof.BodyHash(signed.Body);
        http.Items[FriendEnrollment.PriorBindingsItem] = new Dictionary<uint, string> { [pilot] = pass };
        http.Items[FriendEnrollment.EligibilityItem] = new FriendEligibilityLedger
        {
            Entries = new() { new(pilot, pass, DateTimeOffset.UtcNow.AddMinutes(-1), "Synthetic independent operator review.", false) },
        };
        return FriendEnrollment.Create(http, cfg, pilot, pass)!;
    }

    private static async Task<HttpResponseMessage> SendEnrollment(Node node, string key, string path,
        (byte[] Body, string Proof) signed, string? attestation, bool post = false)
    {
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, path);
        request.Headers.Add("X-Tag-Secret", key);
        request.Headers.Add(PilotProof.Header, signed.Proof);
        if (attestation is not null) request.Headers.Add(FriendEnrollment.Header, attestation);
        if (post)
        {
            request.Content = new ByteArrayContent(signed.Body);
            request.Content.Headers.ContentType = new("application/json");
        }
        return await node.Http.SendAsync(request);
    }

    [Fact]
    public async Task ApprovedExistingGatewayBindingEnrollsOnlineOnceAndWorksAcrossGatewaysAfterRestart()
    {
        var (authority, remote) = await EnrollmentAuthority();
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pass = HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());
        var cfg = EnrollmentGatewayConfig("region-one", authority, remote);
        Assert.True(SharedFriends.Valid(cfg));
        Assert.True(SharedFriends.Valid(authority.Cfg));
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "approve", cfg.Friends.Shared.Enrollment.EligibilityFile,
            A.ToString(), pass, "Operator independently reviewed this existing regional binding." }, new StringWriter()));
        var gateway = await Start(cfg);
        var local = Key(gateway.Keys, "client").Key!;
        Assert.True(gateway.Keys.Bind(A, pass));
        var path = "/tag/friends/" + A;
        Assert.Equal(0, (await Ok(await Send(gateway, local, path, Sign(card, A, path), false))).GetProperty("total").GetInt32());
        using (var state = JsonDocument.Parse(File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile)))
        {
            Assert.Equal(2, state.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(pass, state.RootElement.GetProperty("identities").GetProperty(A.ToString()).GetString());
            Assert.Single(state.RootElement.GetProperty("enrollments").EnumerateObject());
            var approval = state.RootElement.GetProperty("enrollments").GetProperty(A.ToString());
            Assert.Equal(remote.Record!.Id, approval.GetProperty("gatewayKeyId").GetString());
            Assert.Equal(64, approval.GetProperty("approvalHash").GetString()!.Length);
        }
        var before = File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile);
        var downgraded = JsonNode.Parse(before)!;
        downgraded["version"] = 1;
        Assert.Throws<JsonException>(() => SharedFriendAuthority.InspectSeed(downgraded.ToJsonString()));
        var existing = SharedFriendAuthority.InspectSeed(Encoding.UTF8.GetString(before));
        var migrated = Path.Combine(_dir, "offline-incremental-after-online.json");
        SharedFriendAuthority.WriteSeed(migrated, existing.Friends,
            new(existing.Identities) { [B] = "bbbbbbbbbbbbbbbbbbbbbb" }, Encoding.UTF8.GetString(before));
        using (var original = JsonDocument.Parse(before))
        using (var imported = JsonDocument.Parse(File.ReadAllBytes(migrated)))
        {
            Assert.Equal(original.RootElement.GetProperty("enrollments").GetRawText(),
                imported.RootElement.GetProperty("enrollments").GetRawText());
            Assert.Equal(2, imported.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(original.RootElement.GetProperty("proofs").GetRawText(),
                imported.RootElement.GetProperty("proofs").GetRawText());
        }
        var otherRemote = Key(authority.Keys, "second-reviewed-gateway");
        authority.Cfg.Friends.Shared.GatewayKeyIds.Add(otherRemote.Record!.Id);
        authority.Cfg.Friends.Shared.Enrollment.Gateways.Add(new() { KeyId = otherRemote.Record.Id, Secret = EnrollmentSecret });
        var otherCfg = EnrollmentGatewayConfig("region-two", authority, otherRemote);
        var second = await Start(otherCfg);
        second.Keys.Bind(A, pass);
        var secondLocal = Key(second.Keys, "other-client").Key!;
        // Existing authority ownership works through another ordinary gateway without another approval.
        await Ok(await Send(second, secondLocal, path, Sign(card, A, path), false));
        Assert.Equal(before, File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile));
        authority.Cfg.Friends.Shared.Enrollment.Enabled = false;
        // Stopping future enrollment must not revoke existing card ownership or ordinary friends access.
        await Ok(await Send(gateway, local, path, Sign(card, A, path), false));
        authority.Cfg.Friends.Shared.Enrollment.Enabled = true;
        await authority.App.StopAsync();
        var restarted = await Start(authority.Cfg);
        second.Cfg.Friends.Shared.AuthorityUrl = restarted.Http.BaseAddress!.ToString();
        await Ok(await Send(second, secondLocal, path, Sign(card, A, path), false));
        Assert.Equal(before, File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public async Task FirstUseSelfSignatureAndRevokedOrMissingApprovalNeverEnrollAnUnknownFriendId()
    {
        var (authority, remote) = await EnrollmentAuthority();
        var cfg = EnrollmentGatewayConfig("unproven", authority, remote);
        var gateway = await Start(cfg);
        var key = Key(gateway.Keys, "client").Key!;
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pass = HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());
        var path = "/tag/friends/" + A;
        var firstProof = Sign(card, A, path);
        Assert.Equal("friends-identity-unseeded", await Error(
            await SendEnrollment(gateway, key, path, firstProof,
                Attestation(remote, card, A, path, firstProof, false)), HttpStatusCode.Forbidden));
        Assert.Equal(pass, gateway.Keys.BindingOf(A)); // A first-proof regional record is NOT approval.
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        Assert.Equal("friends-identity-unseeded", await Error(
            await Send(gateway, key, path, Sign(card, A, path), false), HttpStatusCode.Forbidden));
        FriendsEligibilityCli.Run(new[] { "approve", cfg.Friends.Shared.Enrollment.EligibilityFile,
            A.ToString(), pass, "Separate trusted ownership review." }, new StringWriter());
        FriendsEligibilityCli.Run(new[] { "revoke", cfg.Friends.Shared.Enrollment.EligibilityFile, A.ToString() }, new StringWriter());
        Assert.Equal("friends-identity-unseeded", await Error(
            await Send(gateway, key, path, Sign(card, A, path), false), HttpStatusCode.Forbidden));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public async Task ApprovalAloneWithoutPriorRegionalBindingDoesNotAttestTheCurrentFirstProof()
    {
        var (authority, remote) = await EnrollmentAuthority();
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pass = HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());
        var cfg = EnrollmentGatewayConfig("prior-binding", authority, remote);
        FriendsEligibilityCli.Run(new[] { "approve", cfg.Friends.Shared.Enrollment.EligibilityFile,
            A.ToString(), pass, "Independent approval before this request." }, new StringWriter());
        var gateway = await Start(cfg);
        var key = Key(gateway.Keys, "client").Key!;
        var path = "/tag/friends/" + A;
        Assert.Equal("friends-identity-unseeded", await Error(
            await Send(gateway, key, path, Sign(card, A, path), false), HttpStatusCode.Forbidden));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        await Ok(await Send(gateway, key, path, Sign(card, A, path), false));
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("audience")]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("pilot")]
    [InlineData("card")]
    [InlineData("gateway")]
    [InlineData("method")]
    [InlineData("query")]
    [InlineData("body")]
    [InlineData("proof")]
    [InlineData("approval")]
    [InlineData("oversized")]
    [InlineData("malformed")]
    public async Task AuthorityRejectsTamperedOrMisdirectedAttestations(string tamper)
    {
        var (authority, remote) = await EnrollmentAuthority();
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/" + A;
        var signed = Sign(card, A, path);
        var attestation = Attestation(remote, card, A, path, signed, false);
        var parts = attestation.Split('.');
        var claims = JsonNode.Parse(HubPassCrypto.FromB64(parts[0])!)!;
        switch (tamper)
        {
            case "audience": claims["audience"] = "another-authority"; break;
            case "stale": claims["issuedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300; break;
            case "future": claims["issuedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300; break;
            case "pilot": claims["pilotId"] = B; break;
            case "card": claims["card"] = "aaaaaaaaaaaaaaaaaaaaaa"; break;
            case "gateway": claims["gatewayKeyId"] = "different-key"; break;
            case "method": claims["method"] = "POST"; break;
            case "query": claims["pathAndQuery"] = path + "?tab=blocked"; break;
            case "body": claims["bodyHash"] = new string('0', 64); break;
            case "proof": claims["proofHash"] = new string('0', 64); break;
            case "approval": claims["approvalHash"] = "invalid"; break;
        }
        var payload = HubPassCrypto.B64(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signature = HMACSHA256.HashData(FriendEnrollment.Secret(EnrollmentSecret)!,
            Encoding.UTF8.GetBytes("exvs2-friends-enrollment-v1." + payload));
        if (tamper == "signature") signature[0] ^= 1;
        attestation = payload + "." + HubPassCrypto.B64(signature);
        if (tamper == "oversized") attestation = new string('a', 4097);
        if (tamper == "malformed") attestation = "not-base64.invalid";
        Assert.Equal("friends-identity-unseeded", await Error(
            await SendEnrollment(authority, remote.Key!, path, signed, attestation), HttpStatusCode.Forbidden));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        Assert.Null(authority.Keys.BindingOf(A));
    }

    [Theory]
    [InlineData("not-enrollment-allowed")]
    [InlineData("revoked")]
    [InlineData("trusted")]
    [InlineData("unsigned")]
    [InlineData("bad-card-signature")]
    [InlineData("wrong-transport-key")]
    [InlineData("disabled")]
    public async Task EnrollmentNeverBypassesGatewayRevocationScopesOrOriginalCardProof(string mode)
    {
        var (authority, remote) = await EnrollmentAuthority();
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/" + A;
        var signed = Sign(card, A, path);
        if (mode == "bad-card-signature")
        {
            var proofParts = signed.Proof.Split('.');
            var proofSignature = HubPassCrypto.FromB64(proofParts[5])!;
            proofSignature[0] ^= 1;
            proofParts[5] = HubPassCrypto.B64(proofSignature);
            signed.Proof = string.Join('.', proofParts);
        }
        var attestation = Attestation(remote, card, A, path, signed, false);
        if (mode == "not-enrollment-allowed") authority.Cfg.Friends.Shared.Enrollment.Gateways.Clear();
        if (mode == "disabled") authority.Cfg.Friends.Shared.Enrollment.Enabled = false;
        if (mode == "revoked") authority.Keys.Revoke(remote.Record!.Id);
        if (mode == "trusted") authority.Keys.SetTrusted(remote.Record!.Id, true);
        if (mode == "unsigned") signed.Proof = "";
        var transportKey = remote.Key!;
        if (mode == "wrong-transport-key")
        {
            var other = Key(authority.Keys, "wrong-sender");
            authority.Cfg.Friends.Shared.GatewayKeyIds.Add(other.Record!.Id);
            transportKey = other.Key!;
        }
        var response = await SendEnrollment(authority, transportKey, path, signed, attestation);
        Assert.False(response.IsSuccessStatusCode);
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public async Task OnlineEnrollmentAndMutationCommitTogetherPreservingBlocksAndReplaysAcrossRestart()
    {
        var cfg = Config("online-authority", "authority");
        cfg.Friends.Shared.RequireSeededIdentities = true;
        cfg.Friends.Shared.Enrollment.Enabled = true;
        cfg.Friends.Shared.Enrollment.Audience = EnrollmentAudience;
        var keys = new TagKeyStore(cfg.OnlineTag.TagKeyStateFile);
        var remote = Key(keys, "approved");
        cfg.Friends.Shared.GatewayKeyIds.Add(remote.Record!.Id);
        cfg.Friends.Shared.Enrollment.Gateways.Add(new() { KeyId = remote.Record.Id, Secret = EnrollmentSecret });
        using var target = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var targetPass = HubPassCrypto.PassId(target.ExportSubjectPublicKeyInfo());
        var old = new FriendStore();
        old.Block(B, B + 1);
        SharedFriendAuthority.WriteSeed(cfg.Friends.Shared.StateFile, old.ExportState(),
            new() { [B] = targetPass, [B + 1] = "cccccccccccccccccccccc" });
        var authority = await Start(cfg, keys);
        var before = File.ReadAllBytes(cfg.Friends.Shared.StateFile);
        var path = "/tag/friends/request";
        var signed = Sign(card, A, path, new { fromPilotId = A, fromName = "Approved synthetic", toPilotId = B });
        var attestation = Attestation(remote, card, A, path, signed, true);
        Directory.CreateDirectory(cfg.Friends.Shared.StateFile + ".tmp");
        Assert.Equal("friends-storage-unavailable", await Error(
            await SendEnrollment(authority, remote.Key!, path, signed, attestation, true), HttpStatusCode.ServiceUnavailable));
        Assert.Equal(before, File.ReadAllBytes(cfg.Friends.Shared.StateFile));
        Assert.False(new SharedFriendAuthority(Options.Create(cfg)).IsSeeded(A));
        Directory.Delete(cfg.Friends.Shared.StateFile + ".tmp");
        signed = Sign(card, A, path, new { fromPilotId = A, toPilotId = B });
        attestation = Attestation(remote, card, A, path, signed, true);
        Assert.Equal("Sent", (await Ok(await SendEnrollment(authority, remote.Key!, path, signed, attestation, true))).GetProperty("result").GetString());
        var accept = "/tag/friends/accept";
        await Ok(await SendEnrollment(authority, remote.Key!, accept,
            Sign(target, B, accept, new { pilotId = B, others = new[] { A } }), null, true));
        var remove = "/tag/friends/remove";
        await Ok(await SendEnrollment(authority, remote.Key!, remove,
            Sign(target, B, remove, new { pilotId = B, others = new[] { A } }), null, true));
        await authority.App.StopAsync();
        var restarted = await Start(cfg);
        Assert.Equal("friends-proof-replayed", await Error(
            await SendEnrollment(restarted, remote.Key!, path, signed, attestation, true), HttpStatusCode.Conflict));
        var loaded = new SharedFriendAuthority(Options.Create(cfg));
        var pass = HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());
        Assert.Null(loaded.Read(A, pass, "", s => (object?)s.StateOf(A, B)!));
        Assert.Equal(new[] { B + 1 }, loaded.Read(B, targetPass, "", s => s.BlockedIds(B)));
    }

    [Fact]
    public async Task ConcurrentEnrollmentsAreIdempotentButConflictingCardsAndDivergentIdsFailClosed()
    {
        var (authority, remote) = await EnrollmentAuthority();
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/" + A;
        var first = Sign(card, A, path);
        var second = Sign(card, A, path);
        var firstHeader = Attestation(remote, card, A, path, first, false);
        var secondHeader = Attestation(remote, card, A, path, second, false);
        var responses = await Task.WhenAll(
            SendEnrollment(authority, remote.Key!, path, first, firstHeader),
            SendEnrollment(authority, remote.Key!, path, second, secondHeader));
        foreach (var response in responses) await Ok(response);
        using var state = JsonDocument.Parse(File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile));
        Assert.Single(state.RootElement.GetProperty("identities").EnumerateObject());
        Assert.Single(state.RootElement.GetProperty("enrollments").EnumerateObject());
        var wrong = Sign(other, A, path);
        Assert.Equal("friends-identity-conflict", await Error(await SendEnrollment(authority, remote.Key!, path,
            wrong, Attestation(remote, other, A, path, wrong, false)), HttpStatusCode.Conflict));
        var divergentPath = "/tag/friends/" + B;
        var divergent = Sign(card, B, divergentPath);
        Assert.Equal("friends-identity-diverged", await Error(await SendEnrollment(authority, remote.Key!, divergentPath,
            divergent, Attestation(remote, card, B, divergentPath, divergent, false)), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task GatewayEnrollmentQuotaIsDurableAndUnprovenTargetsAreNotImplicitlyEnrolled()
    {
        var (authority, remote) = await EnrollmentAuthority(max: 1);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var requestPath = "/tag/friends/request";
        var request = Sign(card, A, requestPath, new { fromPilotId = A, toPilotId = B });
        Assert.Equal("friends-identity-unseeded", await Error(await SendEnrollment(authority, remote.Key!, requestPath,
            request, Attestation(remote, card, A, requestPath, request, true), true), HttpStatusCode.Forbidden));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile)); // No partial sender enrollment.
        var path = "/tag/friends/" + A;
        var signed = Sign(card, A, path);
        await Ok(await SendEnrollment(authority, remote.Key!, path, signed, Attestation(remote, card, A, path, signed, false)));
        await authority.App.StopAsync();
        var restarted = await Start(authority.Cfg);
        var otherPath = "/tag/friends/" + B;
        var other = Sign(second, B, otherPath);
        Assert.Equal("friends-identity-limit", await Error(await SendEnrollment(restarted, remote.Key!, otherPath,
            other, Attestation(remote, second, B, otherPath, other, false)), HttpStatusCode.ServiceUnavailable));
        Assert.False(new SharedFriendAuthority(Options.Create(authority.Cfg)).IsSeeded(B));
    }

    [Fact]
    public void EligibilityApprovalIsExplicitRevocableAndCannotRebindOrAliasExistingCards()
    {
        var path = Path.Combine(_dir, "reviewed-ledger.json");
        var output = new StringWriter();
        const string first = "aaaaaaaaaaaaaaaaaaaaaa", second = "bbbbbbbbbbbbbbbbbbbbbb";
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "approve", path, A.ToString(), first, "Private independent review." }, output));
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(1, FriendsEligibilityCli.Run(new[] { "approve", path, A.ToString(), second, "Cannot overwrite ownership." }, output));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(1, FriendsEligibilityCli.Run(new[] { "approve", path, B.ToString(), first, "Cannot alias one card." }, output));
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "revoke", path, A.ToString() }, output));
        Assert.True(Assert.Single(FriendEligibilityLedger.Read(path).Entries).Revoked);
        Assert.Equal(1, FriendsEligibilityCli.Run(new[] { "approve", path, A.ToString(), second, "Revocation does not release ownership." }, output));
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "approve", path, A.ToString(), first, "Same ownership reapproved explicitly." }, output));
        Assert.False(Assert.Single(FriendEligibilityLedger.Read(path).Entries).Revoked);
        Assert.DoesNotContain(first, output.ToString());
        Assert.DoesNotContain(second, output.ToString());
        var foreignFile = Path.Combine(_dir, "not-a-ledger.json");
        File.WriteAllText(foreignFile, new FriendStore().ExportState());
        var foreignBefore = File.ReadAllBytes(foreignFile);
        Assert.Equal(1, FriendsEligibilityCli.Run(new[] { "approve", foreignFile, A.ToString(), first, "Must not overwrite another state schema." }, output));
        Assert.Equal(foreignBefore, File.ReadAllBytes(foreignFile));
        File.WriteAllText(path, "{\"version\":1,\"entries\":[null]}");
        Assert.Throws<JsonException>(() => FriendEligibilityLedger.Read(path));
    }

    [Fact]
    public void EnrollmentConfigurationIsOptInAndSecretsNeverAppearInConfigurationDumps()
    {
        var cfg = new CardServerConfig();
        Assert.True(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.Enrollment.Enabled = true;
        Assert.False(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.Mode = "authority";
        cfg.OnlineTag.TagAccess = "invite";
        cfg.Friends.Shared.GatewayKeyIds.Add("approved");
        cfg.Friends.Shared.Enrollment.Audience = EnrollmentAudience;
        cfg.Friends.Shared.Enrollment.Gateways.Add(new() { KeyId = "approved", Secret = EnrollmentSecret });
        Assert.True(SharedFriends.Valid(cfg));
        Assert.DoesNotContain(EnrollmentSecret, JsonSerializer.Serialize(cfg, Json));
        cfg.Friends.Shared.RequireSeededIdentities = false;
        Assert.False(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.RequireSeededIdentities = true;
        cfg.Friends.Shared.Enrollment.Gateways[0].Secret = "short";
        Assert.False(SharedFriends.Valid(cfg));
    }

    [Fact]
    public async Task SimultaneousDifferentCardsCannotBothEnrollTheSameFriendId()
    {
        var (authority, remote) = await EnrollmentAuthority();
        using var firstCard = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var secondCard = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/" + A;
        var first = Sign(firstCard, A, path);
        var second = Sign(secondCard, A, path);
        var firstHeader = Attestation(remote, firstCard, A, path, first, false);
        var secondHeader = Attestation(remote, secondCard, A, path, second, false);
        var responses = await Task.WhenAll(
            SendEnrollment(authority, remote.Key!, path, first, firstHeader),
            SendEnrollment(authority, remote.Key!, path, second, secondHeader));
        Assert.Single(responses.Where(r => r.IsSuccessStatusCode));
        Assert.Single(responses.Where(r => !r.IsSuccessStatusCode));
        using var state = JsonDocument.Parse(File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile));
        Assert.Single(state.RootElement.GetProperty("identities").EnumerateObject());
        Assert.Single(state.RootElement.GetProperty("enrollments").EnumerateObject());
    }

    [Fact]
    public async Task GlobalIdentityLimitAndMalformedLedgerRefuseEnrollmentWithoutPartialState()
    {
        var (authority, remote) = await EnrollmentAuthority();
        authority.Cfg.Friends.Shared.MaxIdentities = 1;
        using var first = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/" + A;
        var signed = Sign(first, A, path);
        await Ok(await SendEnrollment(authority, remote.Key!, path, signed, Attestation(remote, first, A, path, signed, false)));
        var before = File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile);
        var otherPath = "/tag/friends/" + B;
        var other = Sign(second, B, otherPath);
        Assert.Equal("friends-identity-limit", await Error(await SendEnrollment(authority, remote.Key!, otherPath, other,
            Attestation(remote, second, B, otherPath, other, false)), HttpStatusCode.ServiceUnavailable));
        Assert.Equal(before, File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile));
        var cfg = EnrollmentGatewayConfig("malformed", authority, remote);
        File.WriteAllText(cfg.Friends.Shared.Enrollment.EligibilityFile, "{}");
        var gateway = await Start(cfg);
        var local = Key(gateway.Keys, "client").Key!;
        gateway.Keys.Bind(A, HubPassCrypto.PassId(first.ExportSubjectPublicKeyInfo()));
        Assert.Equal("friends-authority-auth", await Error(
            await Send(gateway, local, path, Sign(first, A, path), false), HttpStatusCode.ServiceUnavailable));
        Assert.Equal(before, File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public async Task EnrollmentNonceCannotBeReusedForAnotherApprovedCardAcrossRestart()
    {
        var (authority, remote) = await EnrollmentAuthority();
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/" + A;
        var signed = Sign(card, A, path);
        var firstAttestation = Attestation(remote, card, A, path, signed, false);
        var firstClaims = JsonNode.Parse(HubPassCrypto.FromB64(firstAttestation.Split('.')[0])!)!;
        await Ok(await SendEnrollment(authority, remote.Key!, path, signed, firstAttestation));
        await authority.App.StopAsync();
        var restarted = await Start(authority.Cfg);
        var otherPath = "/tag/friends/" + B;
        var other = Sign(second, B, otherPath);
        var otherAttestation = Attestation(remote, second, B, otherPath, other, false);
        var claims = JsonNode.Parse(HubPassCrypto.FromB64(otherAttestation.Split('.')[0])!)!;
        claims["nonce"] = firstClaims["nonce"]!.GetValue<string>();
        var payload = HubPassCrypto.B64(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signature = HMACSHA256.HashData(FriendEnrollment.Secret(EnrollmentSecret)!,
            Encoding.UTF8.GetBytes("exvs2-friends-enrollment-v1." + payload));
        Assert.Equal("friends-proof-replayed", await Error(await SendEnrollment(restarted, remote.Key!, otherPath,
            other, payload + "." + HubPassCrypto.B64(signature)), HttpStatusCode.Conflict));
        Assert.False(new SharedFriendAuthority(Options.Create(authority.Cfg)).IsSeeded(B));
    }
}
