using System.Text.Json;

namespace AIUsageService;

internal sealed record Profile(string Id, string Provider, string Name, string? ImportedHome = null);
internal sealed record Limit(string Id, string Name, int? WindowMinutes, double UsedPercent, DateTimeOffset? ResetsAt);
internal sealed record ProfileUsage(string Id, string Provider, string Name, string Status,
    DateTimeOffset? FetchedAt, Limit[] Limits);
internal sealed record HistoryPoint(DateTimeOffset At, Limit[] Limits);
internal sealed record Access(string Name, string Scope, string Hash);
internal sealed record AccessGrant(string Url, string Token, string Scope);
internal sealed record ProfileInput(string? Provider, string? Name);
internal sealed record LocalRequest(string Action, string? Provider = null, string? Name = null, string? Id = null, string? Scope = null);
internal sealed record LocalReply(int Status, object? Data);

internal static class Storage
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static T? Read<T>(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : default;

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
        File.Move(temporary, path, overwrite: true);
    }
}
