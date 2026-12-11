using System.Globalization;
using System.Text.Json;
using ServerInfinite.Common.Friends;
using ServerInfinite.HubPass;

namespace ServerInfinite.Operator;

public static class FriendsEligibilityCli
{
    public const string Usage = "Usage: friends-eligibility approve FILE PILOT_ID CARD_PASS_ID REVIEW_REASON | revoke FILE PILOT_ID [CARD_PASS_ID]";

    public static int Run(string[] args, TextWriter output)
    {
        if (args.Length is not (3 or 4 or 5))
        {
            output.WriteLine(Usage);
            return 2;
        }
        if (!uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var pilot) || pilot == 0 ||
            (args[0] != "approve" && args[0] != "revoke") || (args[0] == "approve" && args.Length != 5) ||
            (args[0] == "revoke" && args.Length == 5))
        {
            output.WriteLine(Usage);
            return 2;
        }
        string? tmp = null;
        try
        {
            var path = Path.GetFullPath(args[1]);
            tmp = path + ".approval-" + Guid.NewGuid().ToString("N") + ".tmp";
            // Serialize local administrator changes; runtime readers only see complete atomic replacements.
            using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var ledger = FriendEligibilityLedger.Read(path);
            var existing = ledger.Entries.SingleOrDefault(e => e.PilotId == pilot);
            if (args[0] == "approve")
            {
                if (!HubPassCrypto.IsPassId(args[3]) || string.IsNullOrWhiteSpace(args[4]) || args[4].Length > 500 ||
                    (existing is not null && existing.Card != args[3]) ||
                    ledger.Entries.Any(e => e.Card == args[3] && e.PilotId != pilot) ||
                    (existing is null && ledger.Entries.Count >= FriendEligibilityLedger.MaxEntries))
                    throw new InvalidDataException("Approval conflicts or bounds require review.");
                if (existing is not null) ledger.Entries.Remove(existing);
                ledger.Entries.Add(new(pilot, args[3], DateTimeOffset.UtcNow, args[4], false));
            }
            else
            {
                if (existing is null)
                {
                    // Block a Friend ID that was never approved by hand (for example one the gateway would auto-approve):
                    // the card must be named so the entry keeps the same shape and the same one-ID-per-card rules.
                    if (args.Length != 4 || !HubPassCrypto.IsPassId(args[3]) ||
                        ledger.Entries.Any(e => e.Card == args[3]) || ledger.Entries.Count >= FriendEligibilityLedger.MaxEntries)
                        throw new InvalidDataException("Approval is absent.");
                    ledger.Entries.Add(new(pilot, args[3], DateTimeOffset.UtcNow, "Blocked by operator before any approval.", true));
                }
                else
                {
                    if (args.Length == 4 && existing.Card != args[3]) throw new InvalidDataException("Revoke names another card.");
                    ledger.Entries[ledger.Entries.IndexOf(existing)] = existing with { Revoked = true };
                }
            }
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, ledger, FriendEligibilityLedger.Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            output.WriteLine("Approval ledger updated. No authority data or live service was changed.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            output.WriteLine("Approval update refused (" + ex.GetType().Name + "); check the private reviewed binding and ledger.");
            return 1;
        }
        finally { if (tmp is not null && File.Exists(tmp)) File.Delete(tmp); }
    }
}
