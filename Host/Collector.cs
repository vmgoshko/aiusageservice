using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AIUsageDock.Models;
using AIUsageDock.Providers;

namespace AIUsageService;

internal sealed class Collector : BackgroundService
{
    private sealed record Catalog(Profile[] Profiles, Access[] Access, bool ImportedDock = false);
    private sealed record Saved(ProfileUsage Usage, HistoryPoint[] History, string? Account);
    private sealed record LegacyAccount(int Slot, string? Label, string Service = "codex");
    private sealed record LegacyCatalog(LegacyAccount[] Accounts);

    private readonly object gate = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> operations = new();
    private readonly ConcurrentDictionary<string, string> loginStatuses = new();
    private readonly ConcurrentDictionary<string, Task> pending = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> lastAttempt = new();
    private readonly Dictionary<string, Saved> readings = [];
    private readonly HashSet<string> removing = [];
    private readonly string root;
    private readonly string catalogPath;
    private readonly string legacyRoot;
    private readonly string url;
    private Catalog catalog;

    public Collector(ServiceOptions options)
    {
        root = options.Root;
        url = $"http://127.0.0.1:{options.Port}";
        legacyRoot = options.DockRoot;
        catalogPath = Path.Combine(root, "catalog.json");
        catalog = Storage.Read<Catalog>(catalogPath) ?? new([], []);
        if (options.ImportDock && !catalog.ImportedDock) ImportDock();
        foreach (var profile in catalog.Profiles)
            if (Storage.Read<Saved>(DataPath(profile.Id)) is { } saved)
                readings.Add(profile.Id, saved with { Usage = saved.Usage with { Status = "stale" } });
    }

    private void ImportDock()
    {
        var file = Path.Combine(legacyRoot, "accounts.json");
        var legacy = Storage.Read<LegacyCatalog>(file);
        if (legacy is null) return;
        var imported = legacy.Accounts.Where(a => a.Slot > 0 && a.Service is "codex" or "claude")
            .Select(a => new Profile(a.Service == "codex" && a.Slot == 1 ? "codex" : $"{a.Service}{a.Slot}",
                a.Service, a.Label ?? $"{(a.Service == "codex" ? "Codex" : "Claude")} {a.Slot}",
                Path.Combine(legacyRoot, "profiles", a.Service == "codex" ? $"account-{a.Slot}" : $"claude-account-{a.Slot}")))
            .Where(p => catalog.Profiles.All(q => q.Id != p.Id)).DistinctBy(p => p.Id).ToArray();
        foreach (var profile in imported)
        {
            var history = new UsageHistory(Path.Combine(ProfilePath(profile), "usage-history.json"));
            var points = history.GetSamples(DateTimeOffset.UtcNow.AddDays(-14))
                .Select(sample => new HistoryPoint(sample.At,
                    new[] { LegacyLimit("5h", "Session", 300, sample.SessionUsed, sample.SessionReset),
                        LegacyLimit("weekly", "Week", 10080, sample.WeeklyUsed, sample.WeeklyReset) }
                    .OfType<Limit>().ToArray())).ToArray();
            if (points.LastOrDefault() is { } last && !File.Exists(DataPath(profile.Id)))
                Storage.Write(DataPath(profile.Id), new Saved(new(profile.Id, profile.Provider, profile.Name,
                    "stale", last.At, last.Limits), points, history.GetAccountIdentity()));
        }
        Commit(catalog with { Profiles = [.. catalog.Profiles, .. imported], ImportedDock = true });
    }

    private static Limit? LegacyLimit(string id, string name, int minutes, double? used, DateTimeOffset? reset) =>
        used is { } value ? new(id, name, minutes, value, reset) : null;

    private string DataPath(string id) => Path.Combine(root, "history", id + ".json");
    private string ProfilePath(Profile profile) => profile.ImportedHome ?? Path.Combine(root, "profiles", profile.Id);

    private void Commit(Catalog next)
    {
        Storage.Write(catalogPath, next);
        catalog = next;
    }

    public bool Authorized(string? token, bool manage)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 64) return false;
        var hash = Hash(token);
        lock (gate)
            return catalog.Access.Any(a => (!manage || a.Scope == "manage")
                && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(a.Hash), Convert.FromHexString(hash)));
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public LocalReply Dispatch(LocalRequest request)
    {
        lock (gate)
        {
            var profile = catalog.Profiles.FirstOrDefault(p => p.Id == request.Id);
            switch (request.Action)
            {
                case "profiles":
                    return new(200, new { profiles = catalog.Profiles.Select(Snapshot).Select(p =>
                        new { p.Id, p.Provider, p.Name, p.Status, p.FetchedAt }).ToArray() });
                case "usage":
                    return new(200, new { profiles = catalog.Profiles.Select(Snapshot).ToArray() });
                case "access":
                    if (request.Scope is not ("read" or "manage") || !ValidName(request.Name))
                        return new(400, new { error = "A name and a read or manage scope are required." });
                    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    Commit(catalog with { Access = [.. catalog.Access.Where(a => a.Name != request.Name),
                        new(request.Name!, request.Scope, Hash(token))] });
                    return new(201, new AccessGrant(url, token, request.Scope));
                case "add":
                    if (request.Provider is not ("codex" or "claude") || !ValidName(request.Name))
                        return new(400, new { error = "A Codex or Claude provider and a profile name are required." });
                    var added = new Profile(Guid.NewGuid().ToString("N"), request.Provider, request.Name!.Trim());
                    Commit(catalog with { Profiles = [.. catalog.Profiles, added] });
                    return new(201, Snapshot(added));
            }

            if (profile is null) return new(404, new { error = "Profile not found." });
            if (removing.Contains(profile.Id) && request.Action is "rename" or "login" or "refresh")
                return new(409, new { error = "The profile is being removed." });
            switch (request.Action)
            {
                case "profile":
                    return new(200, Snapshot(profile));
                case "history":
                    return new(200, new { samples = readings.GetValueOrDefault(profile.Id)?.History
                        .Where(p => p.At >= DateTimeOffset.UtcNow.AddDays(-14)).ToArray() ?? [] });
                case "rename":
                    if (!ValidName(request.Name)) return new(400, new { error = "Invalid profile name." });
                    var renamed = profile with { Name = request.Name!.Trim() };
                    Commit(catalog with { Profiles = catalog.Profiles.Select(p => p.Id == renamed.Id ? renamed : p).ToArray() });
                    return new(200, Snapshot(renamed));
                case "login":
                    if (!OperatingSystem.IsWindows()) return new(501, new { error = "Interactive login is available in the Windows release." });
                    var executable = profile.Provider == "codex" ? ExecutableResolver.ResolveCodex() : ExecutableResolver.ResolveClaude();
                    if (executable is null) return new(409, new { error = "Install the provider CLI and try again." });
                    if (!loginStatuses.ContainsKey(profile.Id))
                    {
                        loginStatuses[profile.Id] = "signing_in";
                        Queue(profile, () => LoginAsync(profile, executable), "login");
                    }
                    return new(202, Snapshot(profile));
                case "refresh":
                    Queue(profile, () => RefreshAsync(profile, CancellationToken.None), "refresh");
                    return new(202, Snapshot(profile));
                default:
                    return new(400, new { error = "Unknown command." });
            }
        }
    }

    private void Queue(Profile profile, Func<Task> work, string kind)
    {
        var key = $"{profile.Id}/{kind}";
        if (pending.ContainsKey(key)) return;
        var task = Task.Run(work);
        pending[key] = task;
        _ = CompleteAsync();
        async Task CompleteAsync()
        {
            try { await task; }
            catch (Exception error) { Console.Error.WriteLine($"Operation {kind} failed: {error.GetType().Name}."); }
            finally { pending.TryRemove(key, out _); }
        }
    }

    private static bool ValidName(string? name) =>
        name is not null && name.Trim().Length is > 0 and <= 60 && !name.Any(char.IsControl);

    private ProfileUsage Snapshot(Profile profile)
    {
        var saved = readings.GetValueOrDefault(profile.Id)?.Usage;
        var current = saved ?? new(profile.Id, profile.Provider, profile.Name, "sign_in_required", null, []);
        var status = loginStatuses.GetValueOrDefault(profile.Id) ?? current.Status;
        return current with { Name = profile.Name, Status = status };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            Profile[] profiles;
            lock (gate) profiles = catalog.Profiles;
            foreach (var profile in profiles)
            {
                if (loginStatuses.ContainsKey(profile.Id)) continue;
                try { await RefreshAsync(profile, stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                { Console.Error.WriteLine($"Scheduled collection failed: {error.GetType().Name}."); }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RefreshAsync(Profile profile, CancellationToken cancellationToken)
    {
        var operation = operations.GetOrAdd(profile.Id, _ => new SemaphoreSlim(1));
        if (!await operation.WaitAsync(0, cancellationToken)) return;
        try
        {
            lock (gate)
                if (catalog.Profiles.All(p => p.Id != profile.Id) || loginStatuses.ContainsKey(profile.Id)) return;
            var now = DateTimeOffset.UtcNow;
            if (lastAttempt.TryGetValue(profile.Id, out var last) && now - last < TimeSpan.FromSeconds(30)) return;
            lastAttempt[profile.Id] = now;
            await CollectAsync(profile, cancellationToken);
        }
        finally { operation.Release(); }
    }

    public async Task<LocalReply> RemoveAsync(string id, CancellationToken token)
    {
        Profile? profile;
        lock (gate) profile = catalog.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null) return new(404, new { error = "Profile not found." });
        var operation = operations.GetOrAdd(id, _ => new SemaphoreSlim(1));
        if (!await operation.WaitAsync(0, token))
            return new(409, new { error = "Wait for the active profile operation to finish." });
        try
        {
            lock (gate)
            {
                if (catalog.Profiles.All(p => p.Id != id) || loginStatuses.ContainsKey(id))
                    return new(409, new { error = "The profile is being changed." });
                removing.Add(id);
            }
            var path = ProfilePath(profile);
            if (Directory.Exists(path))
            {
                EnsureProfileHasNoLinks(path);
                var executable = profile.Provider == "codex" ? ExecutableResolver.ResolveCodex() : ExecutableResolver.ResolveClaude();
                if (executable is null) return new(409, new { error = "Install the provider CLI to sign out." });
                var result = profile.Provider == "codex"
                    ? (await ProcessHelpers.RunAsync(executable, ["-c", "cli_auth_credentials_store=\"file\"", "logout"],
                        TimeSpan.FromSeconds(15), token, environment: new Dictionary<string, string> { ["CODEX_HOME"] = path })).ExitCode
                    : (await ClaudeProfileProcess.RunAsync(executable, path, ["auth", "logout"], token)).Code;
                if (result != 0) return new(409, new { error = "The provider CLI could not sign out." });
                EnsureProfileHasNoLinks(path);
                Directory.Delete(path, recursive: true);
            }
            lock (gate)
            {
                Commit(catalog with { Profiles = catalog.Profiles.Where(p => p.Id != id).ToArray() });
                readings.Remove(id);
                File.Delete(DataPath(id));
            }
            return new(204, null);
        }
        finally
        {
            lock (gate) removing.Remove(id);
            operation.Release();
        }
    }

    private static void EnsureProfileHasNoLinks(string path)
    {
        var profile = new DirectoryInfo(path);
        for (var parent = profile; parent is not null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Profile path contains a link.");
        var pendingDirectories = new Stack<DirectoryInfo>();
        pendingDirectories.Push(profile);
        while (pendingDirectories.TryPop(out var directory))
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Profile contains a link.");
                if (entry is DirectoryInfo child) pendingDirectories.Push(child);
            }
    }

    private async Task CollectAsync(Profile profile, CancellationToken cancellationToken)
    {
        using IUsageProvider provider = profile.Provider == "codex"
            ? new CodexUsageProvider(profile.Id, profile.Name, ProfilePath(profile))
            : new ManagedClaudeUsageProvider(profile.Id, profile.Name, ProfilePath(profile));
        var result = await provider.GetAsync(force: true, cancellationToken);
        var snapshot = result.Snapshot;
        lock (gate)
        {
            var previous = readings.GetValueOrDefault(profile.Id);
            if (snapshot is null || snapshot.IsStale)
            {
                var failureStatus = result.FailureReason switch
                {
                    UsageFailureReason.NotSignedIn => "sign_in_required",
                    UsageFailureReason.CliUnavailable => "cli_missing",
                    _ => previous is not null || snapshot is not null ? "stale" : "unavailable",
                };
                var usage = previous?.Usage ?? new(profile.Id, profile.Provider, profile.Name, failureStatus,
                    snapshot?.FetchedAt, snapshot is null ? [] : MapLimits(snapshot));
                readings[profile.Id] = new(usage with { Status = failureStatus }, previous?.History ?? [], previous?.Account);
                return;
            }

            var limits = MapLimits(snapshot);
            var account = snapshot.AccountDetails.FirstOrDefault(d => d.Label == "Account")?.Value;
            var identity = account is null ? previous?.Account : Hash(account);
            var history = previous?.Account is { } old && identity != old ? [] : previous?.History ?? [];
            history = history.Where(p => p.At >= DateTimeOffset.UtcNow.AddDays(-14)).ToArray();
            if (history.LastOrDefault() is not { } last || snapshot.FetchedAt - last.At >= TimeSpan.FromSeconds(45))
                history = [.. history, new(snapshot.FetchedAt, limits)];
            var saved = new Saved(new(profile.Id, profile.Provider, profile.Name, "ok", snapshot.FetchedAt, limits), history, identity);
            Storage.Write(DataPath(profile.Id), saved);
            readings[profile.Id] = saved;
        }
    }

    private static Limit[] MapLimits(UsageSnapshot snapshot) => snapshot.Windows
        .Where(w => double.IsFinite(w.UsedPercent))
        .Select(w => new Limit(w.Kind switch
        {
            UsageWindowKind.Session => "5h",
            UsageWindowKind.Weekly when w.Label == "Week (Opus)" => "weekly-opus",
            UsageWindowKind.Weekly when w.Label == "Week (Sonnet)" => "weekly-sonnet",
            UsageWindowKind.Weekly => "weekly",
            UsageWindowKind.Monthly => "monthly",
            _ => new string(w.Label.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-'),
        }, w.Label, w.DurationMinutes, Math.Clamp(w.UsedPercent, 0, 100), w.ResetsAt))
        .Where(w => w.Id.Length > 0).GroupBy(w => w.Id)
        .Select(group => group.OrderByDescending(w => w.UsedPercent).First()).ToArray();

    private async Task LoginAsync(Profile profile, string executable)
    {
        var operation = operations.GetOrAdd(profile.Id, _ => new SemaphoreSlim(1));
        await operation.WaitAsync();
        try
        {
            var path = ProfilePath(profile);
            Directory.CreateDirectory(path);
            var env = profile.Provider == "codex" ? new Dictionary<string, string> { ["CODEX_HOME"] = path }
                : new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = path,
                    ["ANTHROPIC_CONFIG_DIR"] = Path.Combine(path, "anthropic"), ["DISABLE_AUTOUPDATER"] = "1" };
            var prefix = profile.Provider == "codex" ? "" :
                string.Join("", ClaudeProfileProcess.ClearedVariables.Select(key =>
                    $"Remove-Item -LiteralPath 'Env:{key}' -ErrorAction SilentlyContinue; "));
            prefix += string.Join("", env.Select(pair => $"$env:{pair.Key}={Quote(pair.Value)}; "));
            var args = profile.Provider == "codex" ? "-c 'cli_auth_credentials_store=\"file\"' login" : "auth login --claudeai";
            var script = $"{prefix}Set-Location -LiteralPath {Quote(path)}; & {Quote(executable)} {args}; exit $LASTEXITCODE";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            using var process = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -EncodedCommand {encoded}")
                { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal });
            if (process is null) throw new InvalidOperationException("Could not start login.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                ProcessHelpers.TryKill(process);
                throw;
            }
            if (process.ExitCode == 0) await CollectAsync(profile, CancellationToken.None);
            else lock (gate)
            {
                var usage = Snapshot(profile) with { Status = "sign_in_required" };
                var saved = readings.GetValueOrDefault(profile.Id);
                readings[profile.Id] = new(usage, saved?.History ?? [], saved?.Account);
            }
        }
        finally
        {
            loginStatuses.TryRemove(profile.Id, out _);
            operation.Release();
        }
    }

    private static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
}
