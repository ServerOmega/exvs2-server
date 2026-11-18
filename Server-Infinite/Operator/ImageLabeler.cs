namespace ServerInfinite.Operator;

public sealed record ImageLabelResult(bool Ok, string Status, string Message, int Renamed = 0);

/// <summary>Hook for the bulk image labeler (match suit and pilot images in the operator's folder and rename them).</summary>
public interface IImageLabeler
{
    bool Available { get; }
    Task<ImageLabelResult> RunAsync(string folder, CancellationToken ct);
}

/// <summary>
/// STUB: the bulk labeler isn't in this code base yet. Setup and Settings call this hook so the real labeler can be
/// dropped in later (register it instead of this class in Program.cs). It changes nothing.
/// </summary>
public sealed class NotBuiltImageLabeler : IImageLabeler
{
    public bool Available => false;

    public Task<ImageLabelResult> RunAsync(string folder, CancellationToken ct) =>
        Task.FromResult(new ImageLabelResult(false, "NotBuilt",
            "The bulk labeler isn't built into this server yet. Nothing was renamed. The folder is saved and will be used when it is."));
}
