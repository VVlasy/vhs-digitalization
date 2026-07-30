using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Vhs.Api.Capture;
using Vhs.Api.Data;
using Vhs.Api.Deck;
using Vhs.Api.Domain;
using Vhs.Api.Endpoints;
using Vhs.Api.Hubs;
using Vhs.Api.Orchestration;

var builder = WebApplication.CreateBuilder(args);

// Host-specific settings and secrets (the Home Assistant token, the real device
// paths) live outside the deployed tree so that an upgrade — which replaces the
// application directory wholesale — cannot overwrite them. See deploy/lxc.
var configFile = Environment.GetEnvironmentVariable("VHS_CONFIG_FILE");
if (!string.IsNullOrWhiteSpace(configFile))
{
    // Deliberately not optional. If an operator points at a config file, running
    // without it is never the right outcome: the defaults drive real hardware,
    // and a file that exists but is unreadable (wrong owner on /etc, say) would
    // otherwise start the app silently talking to a deck it was told not to.
    // Probed by reading rather than File.Exists, which reports false for a
    // permission error and would hide exactly that case.
    try
    {
        using var probe = File.OpenRead(configFile);
    }
    catch (Exception ex)
    {
        throw new InvalidOperationException(
            $"VHS_CONFIG_FILE points at '{configFile}', which could not be read: {ex.Message} " +
            "Refusing to start on defaults — check the file exists and that the service " +
            "account can traverse its directory.", ex);
    }

    builder.Configuration.AddJsonFile(configFile, optional: false, reloadOnChange: true);
}

// ----- Paths. In the LXC these live on the container's own disk, except the
// destination root, which is the mounted TrueNAS share. -----
// ".localdata" and not "data": on a case-insensitive filesystem a runtime "data"
// directory here is indistinguishable from the source "Data" folder, and a
// .gitignore entry for one silently swallows the other.
var dataDir = builder.Configuration["DataDir"]
              ?? Path.Combine(builder.Environment.ContentRootPath, ".localdata");
Directory.CreateDirectory(dataDir);

var dbPath = Path.Combine(dataDir, "vhs.db");

builder.Services.AddDbContext<VhsDbContext>(o => o.UseSqlite($"Data Source={dbPath}"));

// ----- Options -----
builder.Services.Configure<DeckOptions>(builder.Configuration.GetSection(DeckOptions.Section));
builder.Services.Configure<CaptureOptions>(builder.Configuration.GetSection(CaptureOptions.Section));
builder.Services.Configure<OrchestratorOptions>(builder.Configuration.GetSection(OrchestratorOptions.Section));

// Defaults for the two directories that must exist somewhere writable, if the
// operator has not pinned them explicitly.
builder.Services.PostConfigure<CaptureOptions>(o =>
{
    if (string.IsNullOrWhiteSpace(o.PreviewDirectory))
        o.PreviewDirectory = Path.Combine(dataDir, "preview");
    Directory.CreateDirectory(o.PreviewDirectory);
});

builder.Services.PostConfigure<OrchestratorOptions>(o =>
{
    if (string.IsNullOrWhiteSpace(o.StagingDirectory))
        o.StagingDirectory = Path.Combine(dataDir, "staging");
    Directory.CreateDirectory(o.StagingDirectory);
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient();

// Which capture input is selected. Seeded from configuration, then overridden by
// the operator's last choice (restored from the database below) — it describes
// how the rig is physically wired, so it belongs with the operator rather than
// in a config file the application cannot write.
builder.Services.AddSingleton(sp => new CaptureInputState(
    sp.GetRequiredService<IOptions<CaptureOptions>>().Value.V4l2InputIndex));
builder.Services.AddSingleton<CaptureInputService>();

// ----- Deck. Simulated unless real hardware is configured, so the app runs on a
// dev box with no ESP32 and no relay board attached. -----
var simulateDeck = builder.Configuration.GetValue($"{DeckOptions.Section}:Simulate", false);
if (simulateDeck)
    builder.Services.AddSingleton<IDeckController, SimulatedDeckController>();
else
    builder.Services.AddSingleton<IDeckController, HomeAssistantDeckController>();

// ----- Capture engine. Same reasoning: no dongle, no ffmpeg, still runnable. -----
var simulateCapture = builder.Configuration.GetValue($"{CaptureOptions.Section}:Simulate", false);
if (simulateCapture)
    builder.Services.AddSingleton<ICaptureEngine, SimulatedCaptureEngine>();
else
    builder.Services.AddSingleton<ICaptureEngine, FfmpegCaptureEngine>();

// ----- Orchestration -----
builder.Services.AddSingleton<IJobJournal, JobJournal>();
builder.Services.AddSingleton<ICaptureStatusPublisher, CaptureStatusPublisher>();
builder.Services.AddSingleton<CaptureStateMachine>();
builder.Services.AddSingleton<PostProcessor>();

// Keeps a live view of the capture device whenever no job is running, so the UI
// always has a picture. Registered before the queue, which suspends it to take
// exclusive access of the device for a capture.
builder.Services.AddSingleton<IdlePreviewService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IdlePreviewService>());

// One instance serving three roles: the background loop, the operator control
// surface, and the thing endpoints call Wake() on.
builder.Services.AddSingleton<CaptureQueueService>();
builder.Services.AddSingleton<IQueueController>(sp => sp.GetRequiredService<CaptureQueueService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<CaptureQueueService>());

builder.Services.AddSignalR();

// Behind the Rancher/Traefik ingress, so honour the forwarded headers.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

app.UseForwardedHeaders();

// ----- Database -----
// EnsureCreated rather than migrations: this is a single-appliance database with
// one writer. If the schema starts evolving in anger, switch to EF migrations.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();
    await db.Database.EnsureCreatedAsync();

    // EnsureCreated does nothing once a database exists, so an entity added in a
    // later version would be queried against a table that was never created.
    await SchemaGuard.EnsureTablesAsync(
        db, scope.ServiceProvider.GetRequiredService<ILogger<VhsDbContext>>());

    if (!await db.DestinationProfiles.AnyAsync())
    {
        var root = app.Configuration["DefaultDestinationRoot"] ?? Path.Combine(dataDir, "captures");
        db.DestinationProfiles.Add(new DestinationProfile
        {
            Name = "Default",
            RootPath = root,
            PathTemplate = "{Collection}/{TapeId}_{Date}_{Label}.mkv",
        });
        await db.SaveChangesAsync();
    }

    // Restore the last-chosen capture input before anything opens the device.
    await scope.ServiceProvider.GetRequiredService<CaptureInputService>().LoadPersistedAsync();
}

// ----- SPA + live preview -----
app.UseDefaultFiles();
app.UseStaticFiles();

var captureOptions = app.Services.GetRequiredService<IOptions<CaptureOptions>>().Value;
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(captureOptions.PreviewDirectory),
    RequestPath = "/preview",
    ServeUnknownFileTypes = true,
    ContentTypeProvider = new FileExtensionContentTypeProvider(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".m3u8"] = "application/vnd.apple.mpegurl",
            [".ts"] = "video/mp2t",
        }),
    OnPrepareResponse = ctx =>
    {
        // The playlist is rewritten every couple of seconds; a cached copy would
        // freeze the live preview.
        ctx.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
    },
});

app.MapInventory();
app.MapOperations();
app.MapHub<CaptureHub>("/hub/capture");

// SPA fallback — anything not matched above is a client-side route.
app.MapFallbackToFile("index.html");

app.Run();

/// <summary>Exposed so the integration tests can spin the app up with WebApplicationFactory.</summary>
public partial class Program { }
