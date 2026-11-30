using System.Security.Cryptography;
using System.Text;

namespace AIUsageService;

internal sealed record ServiceOptions(string Root, int Port, bool Http, bool ImportDock, string DockRoot)
{
    public string Pipe => "AIUsageService-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        OperatingSystem.IsWindows() ? Root.ToUpperInvariant() : Root)))[..24];

    public static ServiceOptions Parse(string[] args)
    {
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = Value(args, "--data-dir") ?? Path.Combine(userHome, ".ai-usage-service");
        var portText = Value(args, "--port") ?? "8770";
        if (!int.TryParse(portText, out var port) || port is < 1024 or > 65535)
            throw new ArgumentException("The port must be between 1024 and 65535.");
        var dockRoot = Value(args, "--dock-data-dir") ?? Path.Combine(userHome, ".codex-usage-dock");
        return new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), port,
            !args.Contains("--no-http"), args.Contains("--import-dock"), Path.GetFullPath(dockRoot));
    }

    public static string? Value(string[] args, string key) =>
        Array.IndexOf(args, key) is var index && index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
