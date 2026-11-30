using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIUsageService;

var command = args.FirstOrDefault() ?? "serve";
var options = ServiceOptions.Parse(args);
if (command != "serve")
    return await LocalControl.RunAsync(args, options);

Directory.CreateDirectory(options.Root);
using var instance = new FileStream(Path.Combine(options.Root, "instance.lock"), FileMode.OpenOrCreate,
    FileAccess.ReadWrite, FileShare.None);
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = [],
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<Collector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Collector>());
builder.Services.AddHostedService<LocalControl>();
if (options.Http)
{
    builder.WebHost.ConfigureKestrel(server =>
    {
        server.Listen(System.Net.IPAddress.Loopback, options.Port);
        server.Limits.MaxRequestBodySize = 16 * 1024;
        server.AddServerHeader = false;
    });
}
else
{
    using var host = Host.CreateDefaultBuilder()
        .ConfigureServices(services =>
        {
            services.AddSingleton(options);
            services.AddSingleton<Collector>();
            services.AddHostedService(sp => sp.GetRequiredService<Collector>());
            services.AddHostedService<LocalControl>();
        }).Build();
    await host.RunAsync();
    return 0;
}

var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Host.Host is not ("127.0.0.1" or "localhost") ||
        context.Request.Headers.Origin.Count != 0)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    var auth = context.Request.Headers.Authorization.ToString();
    var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : null;
    var manage = !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method));
    if (!context.RequestServices.GetRequiredService<Collector>().Authorized(token, manage))
    {
        context.Response.StatusCode = string.IsNullOrEmpty(token) ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});
app.MapGet("/v1/profiles", (Collector collector) => Response(collector, new("profiles")));
app.MapGet("/v1/usage", (Collector collector) => Response(collector, new("usage")));
app.MapGet("/v1/profiles/{id}", (string id, Collector collector) => Response(collector, new("profile", Id: id)));
app.MapGet("/v1/profiles/{id}/history", (string id, Collector collector) => Response(collector, new("history", Id: id)));
app.MapPost("/v1/profiles", (ProfileInput input, Collector collector) =>
    Response(collector, new("add", input.Provider, input.Name)));
app.MapPatch("/v1/profiles/{id}", (string id, ProfileInput input, Collector collector) =>
    Response(collector, new("rename", Name: input.Name, Id: id)));
app.MapPost("/v1/profiles/{id}/login", (string id, Collector collector) => Response(collector, new("login", Id: id)));
app.MapPost("/v1/profiles/{id}/refresh", (string id, Collector collector) => Response(collector, new("refresh", Id: id)));
app.MapDelete("/v1/profiles/{id}", async (string id, Collector collector, CancellationToken token) =>
{
    var reply = await collector.RemoveAsync(id, token);
    return reply.Status == 204 ? Results.NoContent() : Results.Json(reply.Data, Storage.Json, statusCode: reply.Status);
});
app.MapGet("/openapi.json", () => Results.File(Path.Combine(AppContext.BaseDirectory, "openapi.json"), "application/json"));
await app.RunAsync();
return 0;

static IResult Response(Collector collector, LocalRequest request)
{
    var reply = collector.Dispatch(request);
    return Results.Json(reply.Data, Storage.Json, statusCode: reply.Status);
}
