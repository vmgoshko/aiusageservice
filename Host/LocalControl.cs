using System.IO.Pipes;
using System.Text.Json;

namespace AIUsageService;

internal sealed class LocalControl(Collector collector, ServiceOptions options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(options.Pipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                var requestLine = await reader.ReadLineAsync(timeout.Token);
                if (requestLine is null) continue;
                var request = JsonSerializer.Deserialize<LocalRequest>(requestLine, Storage.Json);
                var reply = request is null ? new LocalReply(400, new { error = "Invalid request." }) : collector.Dispatch(request);
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply, Storage.Json).AsMemory(), timeout.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) when (error is IOException or JsonException or OperationCanceledException)
            { Console.Error.WriteLine($"Local request failed: {error.GetType().Name}."); }
        }
    }

    public static async Task<int> RunAsync(string[] args, ServiceOptions options)
    {
        string? Arg(int index) => args.ElementAtOrDefault(index);
        LocalRequest? request = (Arg(0), Arg(1)) switch
        {
            ("status", _) => new("profiles"),
            ("usage", _) => new("usage"),
            ("profile", "list") => new("profiles"),
            ("profile", "add") => new("add", Arg(2), ServiceOptions.Value(args, "--name") ?? Arg(2)),
            ("profile", "login") => new("login", Id: Arg(2)),
            ("profile", "rename") => new("rename", Id: Arg(2), Name: ServiceOptions.Value(args, "--name")),
            ("profile", "refresh") => new("refresh", Id: Arg(2)),
            ("access", "create") => new("access", Name: ServiceOptions.Value(args, "--name"),
                Scope: ServiceOptions.Value(args, "--scope") ?? "read"),
            _ => null,
        };
        if (request is null)
        {
            Console.WriteLine("AIUsageService serve | status | usage | profile add <codex|claude> --name <name> | profile login <id> | access create --name <name> [--scope read|manage]");
            return Arg(0) is "help" or "--help" or "-h" ? 0 : 2;
        }

        try
        {
            var response = await SendAsync(request, options);
            if (response.Status is < 200 or >= 300)
            {
                Console.Error.WriteLine(response.Data);
                return 1;
            }
            Console.WriteLine(response.Data);
            if (request.Action == "add" && response.Data is JsonElement profile)
            {
                var id = profile.GetProperty("id").GetString();
                var login = await SendAsync(new("login", Id: id), options);
                if (login.Status is < 200 or >= 300)
                {
                    Console.Error.WriteLine(login.Data);
                    return 1;
                }
                Console.Error.WriteLine("Complete sign-in in the opened window, then run AIUsageService status.");
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine("Could not reach the local AI Usage Service. Start it and try again.");
            return 1;
        }
    }

    private static async Task<LocalReply> SendAsync(LocalRequest request, ServiceOptions options)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var pipe = new NamedPipeClientStream(".", options.Pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, Storage.Json).AsMemory(), timeout.Token);
        var response = await reader.ReadLineAsync(timeout.Token);
        return response is null ? throw new IOException("No reply.") :
            JsonSerializer.Deserialize<LocalReply>(response, Storage.Json) ?? throw new IOException("Invalid reply.");
    }
}
