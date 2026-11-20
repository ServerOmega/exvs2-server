using System.Net;
using ServerInfinite.Models.Config;

namespace ServerInfinite.LmHubAdmin;

/// <summary>[exvs2-lobbies 2026-11-19] With a managed hub, the LM browser needs no second copy of the hub's details:
/// empty LmBrowser.RelayProgram / HubAddress / TokenFile / SeatControlTokenFile fall back to the managed hub's program,
/// 127.0.0.1:&lt;its port&gt;, its token file and its control token file. Anything set in LmBrowser wins.</summary>
public static class LmBrowserDefaults
{
    public static LmBrowserConfigurations Effective(LmBrowserConfigurations b, LmHubConfigurations h, string baseDir)
    {
        if (!h.Managed) return b;
        var e = new LmBrowserConfigurations
        {
            Enabled = b.Enabled, Source = b.Source, RelayProgram = b.RelayProgram, HubAddress = b.HubAddress, TokenFile = b.TokenFile,
            ListRelayId = b.ListRelayId, HttpUrl = b.HttpUrl, FilePath = b.FilePath, RefreshSeconds = b.RefreshSeconds,
            PickFreshSeconds = b.PickFreshSeconds, TimeoutSeconds = b.TimeoutSeconds, AllowPrivate = b.AllowPrivate,
            PreferenceFile = b.PreferenceFile, PairSecretFile = b.PairSecretFile, SeatControlTokenFile = b.SeatControlTokenFile,
            SeatStatusSeconds = b.SeatStatusSeconds, ServerBrowser = b.ServerBrowser,
        };
        if (string.IsNullOrWhiteSpace(e.RelayProgram) && !string.IsNullOrWhiteSpace(h.Program)) e.RelayProgram = LmHubProcess.Abs(baseDir, h.Program.Trim());
        if (string.IsNullOrWhiteSpace(e.HubAddress) && IPEndPoint.TryParse((h.Listen ?? "").Trim(), out var ep))
        {
            var host = ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any) ? "127.0.0.1" : ep.Address.ToString();
            e.HubAddress = $"{host}:{ep.Port}";
        }
        if (string.IsNullOrWhiteSpace(e.TokenFile) && !string.IsNullOrWhiteSpace(h.TokenFile)) e.TokenFile = LmHubProcess.Abs(baseDir, h.TokenFile.Trim());
        if (string.IsNullOrWhiteSpace(e.SeatControlTokenFile) && !string.IsNullOrWhiteSpace(h.ControlTokenFile)
            && !h.ControlTokenFile.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            e.SeatControlTokenFile = LmHubProcess.Abs(baseDir, h.ControlTokenFile.Trim());
        return e;
    }
}
