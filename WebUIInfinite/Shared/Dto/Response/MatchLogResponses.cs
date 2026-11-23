namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>[exvs2-lobbies 2026-11-23 federation trust T0] GET ui/operator/matchlog (operator only). Watch-only counts of
/// the signed match log: agree / mismatch / missing per cross-server match this server hosted. Counts and server ids only.</summary>
public class MatchLogView
{
    public bool Enabled { get; set; }
    public bool ObserveOnly { get; set; }
    public long HeadN { get; set; }
    public long FirstN { get; set; }
    public int Segments { get; set; }
    public long SizeBytes { get; set; }
    public long MaxBytes { get; set; }
    public double ClaimWindowHours { get; set; }
    public long Agree { get; set; }
    public long Mismatch { get; set; }
    public long Missing { get; set; }
    public int Pending { get; set; }
    public int PendingMismatching { get; set; }
    public Counts? Last24h { get; set; }
    public Dictionary<string, long> Reasons { get; set; } = new();
    public List<PeerRow> Peers { get; set; } = new();
    public long Records { get; set; }
    public long ClaimsLocal { get; set; }
    public long ClaimsFromPeers { get; set; }
    public long ClaimsDuplicate { get; set; }
    public long ClaimsConflicting { get; set; }
    public long ClaimsUnknownHost { get; set; }
    public long ClaimsRejected { get; set; }
    public int ForwardWaiting { get; set; }
    public long ForwardAcked { get; set; }
    public long ForwardUnsupported { get; set; }
    public long ForwardFailed { get; set; }
    public long AppendErrors { get; set; }
    public long TornTailsCut { get; set; }
    public List<string> OpenNotes { get; set; } = new();
    public ChainCheck? Chain { get; set; }

    public class Counts
    {
        public long Agree { get; set; }
        public long Mismatch { get; set; }
        public long Missing { get; set; }
    }

    public class PeerRow
    {
        public string ServerId { get; set; } = "";
        public long Agree { get; set; }
        public long Mismatch { get; set; }
        public long Missing { get; set; }
        public double? MismatchRate { get; set; }
    }

    public class ChainCheck
    {
        public bool Ok { get; set; }
        public long Entries { get; set; }
        public long FirstN { get; set; }
        public long HeadN { get; set; }
        public string? Error { get; set; }
        public long? BadAt { get; set; }
    }
}
