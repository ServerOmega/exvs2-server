using Exvs2.Master.Auth;
using Microsoft.Extensions.Configuration;

namespace Exvs2.Master;

/// <summary>Operator commands that work without the web page (keys, operator password). They read the same
/// appsettings.json / --Master:DataDir as the server and edit files under DataDir.</summary>
internal static class MasterCli
{
    public static int Run(string[] args)
    {
        var cfg = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args.Where(a => a.StartsWith("--Master:", StringComparison.Ordinal)).ToArray())
            .Build();
        var o = new MasterOptions();
        cfg.GetSection("Master").Bind(o);
        var rest = args.Where(a => !a.StartsWith("--Master:", StringComparison.Ordinal)).ToList();
        try
        {
            switch (rest.ElementAtOrDefault(0), rest.ElementAtOrDefault(1))
            {
                case ("keys", "add"):
                {
                    var outIdx = rest.IndexOf("--out");
                    var outFile = outIdx > 0 ? rest.ElementAtOrDefault(outIdx + 1) : null;
                    var label = string.Join(' ', rest.Skip(2).Where((a, i) => outIdx < 0 || (i + 2 != outIdx && i + 2 != outIdx + 1)));
                    var issued = new KeyStore(o.KeysPath).Add(label);
                    if (outFile is { Length: > 0 })
                    {
                        SecureFile.Write(outFile, "# EXVS2 master server credential for \"" + issued.Label + "\" - keep private\n" + issued.Credential + "\n");
                        Console.WriteLine($"Issued {issued.Id} ({issued.Label}); credential written to {outFile}.");
                    }
                    else
                    {
                        Console.WriteLine($"Issued {issued.Id} ({issued.Label}). Credential (shown once; put it in the server's MasterServer key file):");
                        Console.WriteLine(issued.Credential);
                    }
                    return 0;
                }
                case ("keys", "list"):
                    foreach (var k in new KeyStore(o.KeysPath).List())
                        Console.WriteLine($"{k.Id}\t{(k.Enabled ? "enabled " : "disabled")}\t{k.CreatedAt:yyyy-MM-dd}\t{k.Label}");
                    return 0;
                case ("keys", "enable" or "disable" or "remove"):
                {
                    var id = rest.ElementAtOrDefault(2) ?? "";
                    var ks = new KeyStore(o.KeysPath);
                    var ok = rest[1] == "remove" ? ks.Remove(id) : ks.SetEnabled(id, rest[1] == "enable");
                    Console.WriteLine(ok ? $"{id}: {rest[1]}d." : $"No key {id}.");
                    return ok ? 0 : 1;
                }
                case ("set-password", _):
                {
                    Console.Error.Write("Operator password (min 10 chars): ");
                    var pw = Console.ReadLine() ?? "";
                    OperatorAuth.SetPassword(o.OperatorPath, pw.TrimEnd('\r', '\n'));
                    Console.WriteLine($"Operator password saved to {o.OperatorPath}.");
                    return 0;
                }
                default:
                    Console.WriteLine("Commands: keys add <label> [--out file] | keys list | keys enable|disable|remove <id> | set-password");
                    return rest.ElementAtOrDefault(0) is "help" or "--help" or "-h" ? 0 : 2;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
