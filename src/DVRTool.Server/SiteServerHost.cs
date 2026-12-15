using System.Text.Json;
using DVRTool.Core.Site;
using DVRTool.Core.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DVRTool.Server;

/// <summary>
/// The on-site server: one HTTPS listener in front of a <see cref="SiteServerStorage"/>.
/// </summary>
/// <remarks>
/// Four routes and no framework magic, so the whole trust story is readable here: every
/// request needs a workstation key; a read-only key cannot write; a write must name the
/// revision it was built from and is validated by the same <see cref="SiteData.Validated"/>
/// rules the clients use. The server never talks to a door controller — it holds what the
/// controllers cannot (names and groups), and the workstations do the rest.
/// </remarks>
public static class SiteServerHost
{
    private const long MaxBodyBytes = 16 * 1024 * 1024;

    /// <param name="bind">
    /// The one address to listen on, or null for every interface. The tests bind loopback so
    /// that running them never raises a Windows Firewall prompt.
    /// </param>
    public static WebApplication Build(SiteServerStorage storage, int port, System.Net.IPAddress? bind = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            // As a service the working directory is System32; never look for config there.
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // A no-op unless the process was started by the service control manager.
        builder.Services.AddWindowsService(options => options.ServiceName = SiteServerDefaults.ServiceName);

        var certificate = storage.LoadCertificate();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxBodyBytes;
            if (bind is null)
                kestrel.ListenAnyIP(port, listen => listen.UseHttps(certificate));
            else
                kestrel.Listen(bind, port, listen => listen.UseHttps(certificate));
        });

        var app = builder.Build();
        Map(app, storage);
        app.Lifetime.ApplicationStarted.Register(() =>
            storage.Log($"started on port {port}, DVRTool {ProductVersion.Display}, data in {storage.DataDir}"));
        app.Lifetime.ApplicationStopping.Register(() => storage.Log("stopping"));
        return app;
    }

    /// <summary>Runs the server until <paramref name="ct"/> is canceled or the service is stopped.</summary>
    public static async Task RunAsync(SiteServerStorage storage, int port, CancellationToken ct,
        System.Net.IPAddress? bind = null)
    {
        await using var app = Build(storage, port, bind);
        await app.StartAsync(ct).ConfigureAwait(false);
        await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
    }

    private static void Map(WebApplication app, SiteServerStorage storage)
    {
        // Something friendly for a technician who points a browser at it.
        app.MapGet("/", () => Results.Text(
            "DVRTool Site Server. Pair a workstation from DVRTool: Home → Site server."));

        app.MapGet("/api/v1/info", (HttpContext http) =>
        {
            if (Authenticate(http, storage) is not { } key)
                return Unauthorized();
            var data = storage.Read();
            return Json(new SiteServerInfo
            {
                Version = ProductVersion.Display,
                SiteName = data.SiteName,
                ServerId = storage.ServerId,
                Revision = data.Revision,
                KeyName = key.Name,
                Role = key.Role,
            });
        });

        app.MapGet("/api/v1/site", (HttpContext http) =>
        {
            if (Authenticate(http, storage) is not { } key)
                return Unauthorized();
            var data = storage.Read();
            http.Response.Headers.ETag = $"\"{data.Revision}\"";
            http.Response.Headers["X-DVRTool-Role"] = key.Role;
            return Json(data);
        });

        app.MapPut("/api/v1/site", async (HttpContext http) =>
        {
            if (Authenticate(http, storage) is not { } key)
                return Unauthorized();
            if (key.Role != SiteRoles.Edit)
                return Error(StatusCodes.Status403Forbidden, "This computer's key is read-only.");

            // A write that does not say what it was built from could silently undo somebody
            // else's change, so it is refused rather than assumed to be current.
            string ifMatch = http.Request.Headers.IfMatch.ToString().Trim().Trim('"');
            if (!long.TryParse(ifMatch, out long expected))
                return Error(StatusCodes.Status428PreconditionRequired, "If-Match with the revision is required.");

            SiteData proposed;
            try
            {
                using var reader = new StreamReader(http.Request.Body);
                proposed = SiteJson.Deserialize(await reader.ReadToEndAsync(http.RequestAborted)).Validated();
            }
            catch (SiteDataException ex)
            {
                return Error(StatusCodes.Status422UnprocessableEntity, ex.Message);
            }

            try
            {
                if (!storage.TryWrite(proposed, expected, key.Name, out var stored))
                    return Error(StatusCodes.Status409Conflict,
                        $"The site data is at revision {stored.Revision}, not {expected}.");
                storage.Log($"saved revision {stored.Revision} by \"{key.Name}\" from {Remote(http)}: " +
                            $"{stored.People.Count} people, {stored.Groups.Count} groups, {stored.Panels.Count} panels");
                http.Response.Headers.ETag = $"\"{stored.Revision}\"";
                return Json(stored);
            }
            catch (SiteDataException ex)
            {
                return Error(StatusCodes.Status422UnprocessableEntity, ex.Message);
            }
        });

        app.MapGet("/api/v1/history", (HttpContext http) =>
            Authenticate(http, storage) is null ? Unauthorized() : Json(storage.History()));

        app.MapGet("/api/v1/history/{revision:long}", (HttpContext http, long revision) =>
        {
            if (Authenticate(http, storage) is null)
                return Unauthorized();
            return storage.ReadRevision(revision) is { } data
                ? Json(data)
                : Error(StatusCodes.Status404NotFound, $"Revision {revision} is no longer kept.");
        });
    }

    private static SiteServerKey? Authenticate(HttpContext http, SiteServerStorage storage)
    {
        string header = http.Request.Headers.Authorization.ToString();
        string? token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : null;
        var key = storage.Authenticate(token);
        if (key is null)
            storage.Log($"refused {http.Request.Method} {http.Request.Path} from {Remote(http)}: " +
                        (token is null ? "no key" : "unknown key"));
        return key;
    }

    private static string Remote(HttpContext http) =>
        http.Connection.RemoteIpAddress?.ToString() ?? "?";

    private static IResult Json(object value) =>
        Results.Text(JsonSerializer.Serialize(value, SiteJson.Options), "application/json");

    private static IResult Unauthorized() =>
        Error(StatusCodes.Status401Unauthorized, "A valid workstation key is required.");

    private static IResult Error(int status, string message) =>
        Results.Text(JsonSerializer.Serialize(new { error = message }), "application/json",
            statusCode: status);
}
