using Exvs2.Master.Protocol;

namespace Exvs2.Master.Auth;

/// <summary>Checks a signed server request (see <see cref="MasterSigning"/>). Error texts are deliberately generic.</summary>
public sealed class SignatureVerifier
{
    public sealed record Result(bool Ok, string? ServerId, string? Error, KeyStore.ServerKey? Key = null);

    private readonly KeyStore _keys;
    private readonly NonceCache _nonces;
    private readonly IClock _clock;
    private readonly Func<int> _skewSeconds;

    public SignatureVerifier(KeyStore keys, NonceCache nonces, IClock clock, Func<int> skewSeconds)
    {
        _keys = keys;
        _nonces = nonces;
        _clock = clock;
        _skewSeconds = skewSeconds;
    }

    public Result Verify(string method, string path, string? serverId, string? timestamp, string? nonce, string? signature, ReadOnlySpan<byte> body)
    {
        if (!MasterSigning.IsServerId(serverId) || string.IsNullOrEmpty(signature) || !MasterSigning.IsNonce(nonce)
            || !long.TryParse(timestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ts))
            return new(false, null, "unsigned");
        var key = _keys.Find(serverId);
        if (key is null) return new(false, null, "unauthorized");
        var now = _clock.UtcNow;
        var skew = Math.Max(10, _skewSeconds());
        var at = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(ts, 0, 253402300799)).UtcDateTime;
        if (Math.Abs((now - at).TotalSeconds) > skew) return new(false, serverId, "clock");
        if (!MasterSigning.Verify(key.KeyBytes, method, path, ts, nonce!, body, signature!)) return new(false, null, "unauthorized");
        if (!key.Enabled) return new(false, serverId, "disabled", key);
        if (!_nonces.TryUse(serverId!, nonce!, now, now.AddSeconds(skew * 2 + 5))) return new(false, serverId, "replay");
        return new(true, serverId, null, key);
    }
}
