using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using SmartX.Api.Data;
using SmartX.Api.Services;
using SmartX.Core.Contracts;
using SmartX.Core.Engagement;
using SmartX.Core.Insights;
using SmartX.Core.Models;
using SmartX.Core.Streaming;
using SmartX.Core.Graph;
using SmartX.Core.Topology;

// Container healthcheck: `dotnet SmartX.Api.dll --healthcheck` asks the running gateway for its
// health and exits 0 or 1. The aspnet runtime image ships with neither curl nor wget, and this
// avoids installing either just to make one request.
if (args.Contains("--healthcheck"))
{
    try
    {
        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var port = Environment.GetEnvironmentVariable("HEALTHCHECK_PORT") ?? "8080";
        using var response = await probe.GetAsync($"http://127.0.0.1:{port}/api/health");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return 1;
    }
}

// The gateway's messages carry numbers ("processed in 0.68 ms"). Formatting them in the host
// machine's culture would give "0,68" on a South African or European server, so the API runs
// under the invariant culture and reads the same wherever it is deployed.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
});

var connectionString = builder.Configuration.GetConnectionString("Gateway")
                       ?? "Data Source=App_Data/smartx.db";

builder.Services.AddDbContextFactory<GatewayDbContext>(options => options.UseSqlite(connectionString));

builder.Services.AddSingleton<GatewayStore>();
builder.Services.AddSingleton<SensorRegistry>();
builder.Services.AddSingleton<AttachmentCipher>();
builder.Services.AddSingleton<AttachmentStore>();
builder.Services.AddSingleton<OperatorLedger>();
builder.Services.AddSingleton<IssueTracker>();
builder.Services.AddSingleton<ShiftSummaryService>();

// Part 2: the real-time command stream.
builder.Services.AddSingleton<StreamHub>();
builder.Services.AddSingleton<CommandCenter>();
builder.Services.AddSingleton<TelemetryPipeline>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelemetryPipeline>());
builder.Services.AddHostedService<AlertMonitor>();

builder.Services.AddHostedService<TelemetryArchiveWriter>();
// Part 3: fills each node's history tree from the archive, in the background.
builder.Services.AddHostedService<HistoryPreloader>();
builder.Services.AddHostedService<TelemetrySimulator>();

const string ClientCors = "smartx-client";
builder.Services.AddCors(options => options.AddPolicy(ClientCors, policy =>
{
    var origins = builder.Configuration.GetSection("AllowedClientOrigins").Get<string[]>()
                  ?? ["http://localhost:5080"];
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();

// Create the schema and replay what was persisted, before any hosted service starts. The
// simulator checks the registry on startup, so this ordering is what stops it re-seeding
// nodes that already exist.
{
    var startupLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

    try
    {
        Directory.CreateDirectory(Path.Combine(app.Environment.ContentRootPath, "App_Data"));

        var gatewayStore = app.Services.GetRequiredService<GatewayStore>();
        var registry = app.Services.GetRequiredService<SensorRegistry>();
        var attachments = app.Services.GetRequiredService<AttachmentStore>();

        await gatewayStore.InitialiseAsync();

        foreach (var profile in await gatewayStore.LoadProfilesAsync())
        {
            registry.Restore(profile);
        }

        await attachments.RestoreIndexAsync();
        var scores = await registry.RestoreScoresAsync();
        await app.Services.GetRequiredService<OperatorLedger>().RestoreAsync();
        await app.Services.GetRequiredService<IssueTracker>().RestoreAsync();

        var archived = await gatewayStore.CountTelemetryAsync();

        // Fix the history load's cut-off now, before anything can post a reading: rows up to
        // here come from the archive, later ones reach the history trees live.
        app.Services.GetRequiredService<StreamHub>().HistoryLoad.CutoffId = await gatewayStore.MaxTelemetryIdAsync();
        startupLog.LogInformation(
            "Restored {Devices} device registrations and {Scores} node scores; the archive holds {Rows} telemetry rows.",
            registry.Profiles.Count, scores, archived);
    }
    catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or IOException)
    {
        // Without its database the gateway cannot keep a single promise it makes, so stop
        // here with the reason rather than serving requests that will all fail later.
        startupLog.LogCritical(ex, "Could not open the gateway database at '{ConnectionString}'.", connectionString);
        throw;
    }
}

// Last line of defence. Anything an endpoint did not handle itself still comes back as the
// same { error } shape the client reads, instead of an HTML stack trace or an empty 500.
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    var feature = context.Features.Get<IExceptionHandlerFeature>();
    var log = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Unhandled");
    log.LogError(feature?.Error, "Unhandled exception on {Method} {Path}.", context.Request.Method, context.Request.Path);

    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new
    {
        error = "The gateway hit an unexpected error handling that request. It has been logged."
    });
}));

app.UseCors(ClientCors);

app.MapGet("/", () => Results.Redirect("/api/health"));

app.MapGet("/api/health", (SensorRegistry registry) => Results.Ok(new
{
    status = "online",
    service = "Smart-X Ingestion Gateway",
    devices = registry.Profiles.Count,
    packets = registry.TotalPackets,
    utc = DateTimeOffset.UtcNow
}));

// ---------------------------------------------------------------- sensor profiles

app.MapGet("/api/sensors", (SensorRegistry registry) =>
{
    // One tree build for the whole list, not one per profile.
    var root = DeploymentProfileBuilder.Build(registry.Profiles);

    return Results.Ok(registry.Profiles
        .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
        .Select(p => ToProfileDto(p, DeploymentValidator.FindPathToDevice(root, p.MacAddress)))
        .ToList());
});

app.MapGet("/api/sensors/{mac}", (string mac, SensorRegistry registry) =>
    registry.TryGet(mac, out var profile)
        ? Results.Ok(ToProfileDto(profile, PathFor(registry, profile.MacAddress)))
        : Results.NotFound(new { error = $"No sensor registered with MAC '{mac}'." }));

app.MapPost("/api/sensors", async (
    SensorRegistrationRequest request, SensorRegistry registry, ILogger<Program> log, CancellationToken token) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    if (registry.TryGet(request.MacAddress, out _))
    {
        return Results.Conflict(new { error = $"MAC '{request.MacAddress}' is already registered." });
    }

    if (request.ExpectedMin >= request.ExpectedMax)
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [nameof(request.ExpectedMax)] = ["The upper envelope must be greater than the lower envelope."]
        });
    }

    try
    {
        var profile = await registry.RegisterAsync(request, token);
        return Results.Created($"/api/sensors/{profile.MacAddress}", ToProfileDto(profile, PathFor(registry, profile.MacAddress)));
    }
    catch (DbUpdateException ex)
    {
        log.LogError(ex, "Could not save the registration for {Mac}.", request.MacAddress);
        return Error(StatusCodes.Status503ServiceUnavailable,
            "The node could not be saved, so it was not registered. Try again in a moment.");
    }
});

app.MapPut("/api/sensors/{mac}", async (
    string mac, SensorUpdateRequest request, SensorRegistry registry, ILogger<Program> log, CancellationToken token) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    if (request.ExpectedMin >= request.ExpectedMax)
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [nameof(request.ExpectedMax)] = ["The upper envelope must be greater than the lower envelope."]
        });
    }

    try
    {
        var profile = await registry.UpdateAsync(mac, request, token);
        return profile is null
            ? Results.NotFound(new { error = $"MAC '{mac}' is not registered." })
            : Results.Ok(ToProfileDto(profile, PathFor(registry, profile.MacAddress)));
    }
    catch (DbUpdateException ex)
    {
        log.LogError(ex, "Could not save the edit to {Mac}.", mac);
        return Error(StatusCodes.Status503ServiceUnavailable,
            "The change was applied but could not be saved; it will be lost on restart. Try saving again.");
    }
});

app.MapDelete("/api/sensors/{mac}", async (
    string mac, SensorRegistry registry, AttachmentStore store, IssueTracker issues,
    StreamHub stream, CommandCenter commands, ILogger<Program> log, CancellationToken token) =>
{
    try
    {
        var deletion = await registry.RemoveAsync(mac, store, token);
        if (deletion is null) return Results.NotFound(new { error = $"MAC '{mac}' is not registered." });

        // The issue rows went with the cascade; this clears them from the live board, and the
        // node's timeline, alert state and switch state from the command stream.
        var normalised = SensorRegistry.Normalise(mac);
        var issuesRemoved = issues.ForgetDevice(normalised);
        stream.Forget(normalised);
        commands.Forget(normalised);

        // Reporting what the cascade removed makes the deletion verifiable from the client
        // instead of the caller having to trust a bare 204.
        return Results.Ok(new
        {
            macAddress = SensorRegistry.Normalise(mac),
            attachmentsRemoved = deletion.AttachmentRows,
            telemetryRowsRemoved = deletion.TelemetryRows,
            bufferedReadingsDiscarded = deletion.DiscardedBufferedReadings,
            issuesRemoved
        });
    }
    catch (DbUpdateException ex)
    {
        log.LogError(ex, "Could not delete {Mac} from the database.", mac);
        return Error(StatusCodes.Status503ServiceUnavailable,
            "The node was removed from the live registry but its stored rows could not be deleted.");
    }
});

// ---------------------------------------------------------------- attachments

// The body is read section by section with MultipartReader rather than bound to IFormFile.
// Binding IFormFile makes ASP.NET buffer the whole upload first — to a plaintext temp file once
// it passes 64 KB — before the handler runs. Reading the section stream directly means the
// bytes go from the socket through the cipher to disk and are never stored unencrypted.
app.MapPost("/api/sensors/{mac}/attachments", async (
    string mac, HttpRequest request, SensorRegistry registry, AttachmentStore store,
    ILogger<Program> log, CancellationToken token) =>
{
    if (!registry.TryGet(mac, out var profile)) return Results.NotFound(new { error = "Unknown device." });

    if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
        !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
        HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary)
    {
        return Results.BadRequest(new { error = "Send the file as multipart/form-data." });
    }

    if (request.ContentLength > AttachmentStore.MaxUploadBytes + 64 * 1024)
    {
        return Results.BadRequest(new { error = $"Attachments are capped at {AttachmentStore.MaxUploadBytes / (1024 * 1024)} MB." });
    }

    try
    {
        var reader = new MultipartReader(boundary, request.Body);

        while (await reader.ReadNextSectionAsync(token) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                !disposition.IsFileDisposition())
            {
                continue;
            }

            var fileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue
                ? disposition.FileNameStar
                : disposition.FileName).Value;

            // Refused on the name alone, before a byte of the file is read.
            if (!AttachmentStore.IsAccepted(fileName, out var reason)) return Results.BadRequest(new { error = reason });

            var attachment = await store.SaveAsync(profile, section.Body, fileName, token);
            return Results.Ok(ToAttachmentDto(attachment));
        }

        return Results.BadRequest(new { error = "The request did not contain a file." });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (Exception ex) when (ex is IOException or DbUpdateException or CryptographicException)
    {
        log.LogError(ex, "Could not store an attachment for {Mac}.", mac);
        return Error(StatusCodes.Status503ServiceUnavailable, "The file could not be stored. Try the upload again.");
    }
}).DisableAntiforgery();

app.MapGet("/api/sensors/attachments/{id}", async (
    string id, AttachmentStore store, ILogger<Program> log, CancellationToken token) =>
{
    try
    {
        var opened = await store.TryOpenAsync(id, token);
        return opened is null
            ? Results.NotFound()
            : Results.File(opened.Value.Stream, opened.Value.Meta.ContentType, opened.Value.Meta.FileName);
    }
    catch (CryptographicException ex)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
    }
    catch (IOException ex)
    {
        log.LogError(ex, "Could not read attachment {Id}.", id);
        return Error(StatusCodes.Status503ServiceUnavailable, "The stored file could not be read.");
    }
});

app.MapDelete("/api/sensors/{mac}/attachments/{id}", async (
    string mac, string id, SensorRegistry registry, AttachmentStore store,
    ILogger<Program> log, CancellationToken token) =>
{
    if (!registry.TryGet(mac, out var profile)) return Results.NotFound();

    try
    {
        return await store.DeleteAsync(profile, id, token) ? Results.NoContent() : Results.NotFound();
    }
    catch (Exception ex) when (ex is IOException or DbUpdateException)
    {
        log.LogError(ex, "Could not delete attachment {Id}.", id);
        return Error(StatusCodes.Status503ServiceUnavailable, "The attachment could not be deleted.");
    }
});

// ---------------------------------------------------------------- telemetry

// Every packet is queued — FIFO, or the priority lane if it is outside its envelope — and the
// response is sent once the single consumer has scored it. See TelemetryPipeline.
app.MapPost("/api/telemetry/ingest", async (
    TelemetryIngestRequest request, SensorRegistry registry, TelemetryPipeline pipeline, CancellationToken token) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    if (!registry.TryGet(request.MacAddress, out var profile))
    {
        return Results.NotFound(new { error = $"MAC '{request.MacAddress}' is not registered." });
    }

    try
    {
        return Results.Ok(await pipeline.SubmitAsync(profile, request, token));
    }
    catch (ArgumentException ex)
    {
        // A reading the domain types refuse is the sender's problem, not a server fault.
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (PipelineFullException ex)
    {
        // Back-pressure: tell the device to retry rather than queueing without limit.
        return Error(StatusCodes.Status503ServiceUnavailable, ex.Message);
    }
});

app.MapPost("/api/telemetry/batch", (TelemetryBatchRequest request, SensorRegistry registry) =>
{
    // Validation covers the samples' range and the timestamp too (TelemetryBatchRequest.Validate).
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    if (!registry.TryGet(request.MacAddress, out var profile))
    {
        return Results.NotFound(new { error = $"MAC '{request.MacAddress}' is not registered." });
    }

    try
    {
        return Results.Ok(registry.IngestBatch(profile, request.Samples, request.CapturedAt ?? DateTimeOffset.UtcNow));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/archive/stats", async (GatewayStore store, SensorRegistry registry, CancellationToken token) =>
{
    var total = await store.CountTelemetryAsync(token);
    var byDevice = await store.CountByDeviceAsync(token);
    var (foreignKeysEnforced, tables) = await store.IntegrityAsync(token);

    return Results.Ok(new
    {
        archivedRows = total,
        pendingWrites = store.PendingWrites,
        packetsThisRun = registry.TotalPackets,
        devices = registry.Profiles.Count,
        foreignKeysEnforced,
        tables,
        perDevice = byDevice.OrderByDescending(kv => kv.Value)
            .Select(kv => new { macAddress = kv.Key, rows = kv.Value })
    });
});

app.MapGet("/api/telemetry/pulse-grid", (SensorRegistry registry) => Results.Ok(registry.BuildPulseGrid()));

app.MapGet("/api/telemetry/{mac}/recent", (string mac, SensorRegistry registry, int take = 40) =>
    Results.Ok(registry.RecentReadings(mac, Math.Clamp(take, 1, 200))
        .Select(r => new { value = r.Value, unit = r.Unit, capturedAt = r.CapturedAt })));

app.MapGet("/api/telemetry/aggregate", (string left, string right, SensorRegistry registry) =>
{
    var result = registry.Aggregate(left, right);
    return result is null
        ? Results.NotFound(new { error = "One or both MAC addresses are not registered." })
        : Results.Ok(result);
});

// ---------------------------------------------------------------- topology validation

app.MapGet("/api/topology/validate", (SensorRegistry registry) =>
{
    var root = DeploymentProfileBuilder.Build(registry.Profiles);
    var report = DeploymentValidator.Validate(root);

    return Results.Ok(new DeploymentValidationDto(
        report.IsValid,
        report.NodesVisited,
        report.MaxDepthReached,
        DeploymentValidator.CountDevices(root),
        DeploymentValidator.Render(root),
        report.Issues.Select(i => new ValidationIssueDto(i.Path, i.Rule, i.Detail, i.IsFatal)).ToList(),
        report.LeafPaths));
});

app.MapGet("/api/topology/path/{mac}", (string mac, SensorRegistry registry) =>
{
    var root = DeploymentProfileBuilder.Build(registry.Profiles);
    var path = DeploymentValidator.FindPathToDevice(root, SensorRegistry.Normalise(mac));
    return path is null
        ? Results.NotFound(new { error = "No deployment path resolves to that MAC address." })
        : Results.Ok(new { macAddress = SensorRegistry.Normalise(mac), path });
});

// Part 3: the historical telemetry log. A window of one sensor's readings, found by an AVL tree
// range query, with the same window found by a linear scan for comparison. Times without an
// offset are read as operator time (UTC+2), so "14:00 to 16:00" means what the operator meant.
app.MapGet("/api/topology/{mac}/history", (
    string mac, string? from, string? to, int? offset, int? limit, SensorRegistry registry, StreamHub stream) =>
{
    if (!registry.TryGet(mac, out var profile)) return Results.NotFound(new { error = $"MAC '{mac}' is not registered." });

    var errors = new Dictionary<string, string[]>();
    var end = DateTimeOffset.UtcNow;
    if (to is not null && !OperatorTime.TryParse(to, out end)) errors["to"] = ["Use a date and time such as 2026-11-13T16:00."];

    var start = end - HistoryDefaultWindow;
    if (from is not null && !OperatorTime.TryParse(from, out start)) errors["from"] = ["Use a date and time such as 2026-11-13T14:00."];

    if (errors.Count == 0 && start > end) errors["from"] = ["The start of the window must be before its end."];
    if (errors.Count == 0 && end - start > HistoryMaxWindow) errors["to"] = [$"A window can be at most {HistoryMaxWindow.TotalDays:0} days."];

    var page = Math.Clamp(limit ?? 500, 1, HistoryMaxPage);
    var skip = Math.Max(0, offset ?? 0);
    if (errors.Count > 0) return Results.ValidationProblem(errors);

    var result = stream.Timelines.Query(profile.MacAddress, start, end, skip, page);
    var load = stream.HistoryLoad;

    return Results.Ok(new HistoryQueryDto(
        profile.MacAddress, profile.DisplayName, profile.Unit, profile.ExpectedMin, profile.ExpectedMax,
        OperatorTime.ToOperator(start), OperatorTime.ToOperator(end),
        result.Total, skip, page,
        result.Points.Select(p => p with { At = OperatorTime.ToOperator(p.At) }).ToList(),
        result.Min, result.Max, result.Average,
        new TreeCostDto(result.Tree.NodesVisited, result.Tree.NodeCount, result.Tree.Height, Math.Round(result.TreeMicroseconds, 1)),
        new ScanCostDto(result.ScanChecked, result.ScanMatched, Math.Round(result.ScanMicroseconds, 1)),
        result.StoredPoints,
        load.Complete && load.Error is null,
        load.Error ?? (load.Complete ? null : $"Still loading archived history ({load.DevicesLoaded} of {registry.Profiles.Count} nodes done).")));
});

// Part 3: the mesh as a graph. ESP32 nodes are vertices and wireless links are edges. BFS gives
// reachability and fewest-hop routes, DFS finds islands and single points of failure, and Prim
// (checked by Kruskal) finds the power-efficient backbone. "failed" is a comma-separated list of
// MACs to treat as down, so an operator can ask "what if" without changing anything for others.
app.MapGet("/api/topology", (string? failed, SensorRegistry registry) =>
{
    var report = BuildMesh(failed, registry, out var errors);
    return report is null
        ? Results.ValidationProblem(errors)
        : Results.Ok(report.ToDto((int)MeshOfflineAfter.TotalSeconds));
});

app.MapGet("/api/topology/{mac}/route", (string mac, string? failed, SensorRegistry registry) =>
{
    var report = BuildMesh(failed, registry, out var errors);
    if (report is null) return Results.ValidationProblem(errors);

    var route = report.Route(SensorRegistry.Normalise(mac));
    return route is null
        ? Results.NotFound(new { error = $"MAC '{mac}' is not in the mesh." })
        : Results.Ok(route);
});

// ---------------------------------------------------------------- operators

app.MapPost("/api/operators/visit", async (
    OperatorVisitRequest request, ShiftSummaryService shifts, ILogger<Program> log, CancellationToken token) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    try
    {
        return Results.Ok(await shifts.StartOrContinueShiftAsync(request.Name, token));
    }
    catch (DbUpdateException ex)
    {
        log.LogError(ex, "Could not record a visit for {Operator}.", request.Name);
        return Error(StatusCodes.Status503ServiceUnavailable, "Your shift could not be recorded. Try again in a moment.");
    }
});

app.MapGet("/api/operators/leaderboard", (OperatorLedger ledger, int take = 5) =>
    Results.Ok(ledger.Leaderboard(Math.Clamp(take, 1, 50))));

app.MapGet("/api/operators/{name}", (string name, OperatorLedger ledger) =>
    ledger.TryGet(name, out var record)
        ? Results.Ok(OperatorLedger.ToDto(record))
        : Results.NotFound(new { error = $"No operator called '{name}' has visited yet." }));

// ---------------------------------------------------------------- issues

app.MapGet("/api/issues", (IssueTracker issues, IssueStatus? status, string? mac) =>
    Results.Ok(issues.List(status, mac)));

app.MapPost("/api/issues", async (
    ReportIssueRequest request, IssueTracker issues, ILogger<Program> log, CancellationToken token) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    try
    {
        var result = await issues.ReportAsync(request, token);
        return Results.Created($"/api/issues/{result.Issue.Id}", result);
    }
    catch (InvalidOperationException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (DbUpdateException ex)
    {
        log.LogError(ex, "Could not save an issue against {Mac}.", request.MacAddress);
        return Error(StatusCodes.Status503ServiceUnavailable, "The issue could not be saved. Try again in a moment.");
    }
});

app.MapPost("/api/issues/{id}/acknowledge", (
    string id, IssueActionRequest request, IssueTracker issues, ILogger<Program> log, CancellationToken token) =>
    IssueActionAsync(request, log, () => issues.AcknowledgeAsync(id, request.OperatorName, token)));

app.MapPost("/api/issues/{id}/resolve", (
    string id, IssueActionRequest request, IssueTracker issues, ILogger<Program> log, CancellationToken token) =>
    IssueActionAsync(request, log, () => issues.ResolveAsync(id, request.OperatorName, request.Resolution, token)));

// ---------------------------------------------------------------- Part 2: real-time command stream

app.MapGet("/api/stream/overview", (TelemetryPipeline pipeline, CommandCenter commands, StreamHub stream, SensorRegistry registry) =>
{
    string Name(string mac) => registry.TryGet(mac, out var p) ? p.DisplayName : mac;

    return Results.Ok(new StreamOverviewDto(
        DateTimeOffset.UtcNow,
        pipeline.Stats(),
        commands.Actuators(),
        commands.History.Snapshot(15),
        stream.Alerts.Disconnected().Select(Name).Order().ToList(),
        stream.Alerts.Faulted().Select(Name).Order().ToList(),
        stream.Alerts.SuppressedDuplicates,
        stream.RecentAlerts(25),
        stream.Predictor.Suggest(stream.AlertingNow().ToList()),
        stream.Insights(6),
        stream.Predictor.Recent(12)));
});

// Search and filter. Lookups by MAC go through the registry's dictionary; the filters run over
// the current snapshot. A settled search (record=true) is learnt by the action predictor.
app.MapGet("/api/stream/devices", (
    SensorRegistry registry, StreamHub stream, CommandCenter commands,
    string? q, SensorCategory? category, string? state, string? operatorName, bool record = false) =>
{
    var query = q?.Trim();
    var devices = registry.BuildPulseGrid().Devices.AsEnumerable();

    if (!string.IsNullOrEmpty(query))
    {
        devices = devices.Where(d =>
            d.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            d.MacAddress.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            d.Location.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            d.Metric.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    if (category is { } wanted) devices = devices.Where(d => d.Category == wanted);

    devices = state?.ToLowerInvariant() switch
    {
        null or "" or "all" => devices,
        "alerting" => devices.Where(d => stream.Alerts.IsAlerting(d.MacAddress)),
        _ when Enum.TryParse<HealthState>(state, ignoreCase: true, out var health) => devices.Where(d => d.State == health),
        _ => devices
    };

    var results = devices
        .OrderByDescending(d => stream.Alerts.IsAlerting(d.MacAddress))
        .ThenByDescending(d => d.Severity)
        .ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
        .Select(d =>
        {
            registry.TryGet(d.MacAddress, out var profile);
            var switchable = profile is not null && CommandCenter.IsSwitchable(profile);
            return new StreamDeviceDto(
                d.MacAddress, d.DisplayName, d.Category, d.Location, d.State, d.LatestValue, d.Unit, d.Headline,
                switchable, switchable ? commands.IsOn(profile!) : null,
                stream.Alerts.IsAlerting(d.MacAddress), d.Sparkline.TakeLast(30).ToArray());
        })
        .ToList();

    // A search that narrows to a few devices says which ones the operator was after.
    if (record && !string.IsNullOrEmpty(query) && !string.IsNullOrWhiteSpace(operatorName) && results.Count is > 0 and <= 3)
    {
        var context = stream.AlertingNow().ToList();
        foreach (var device in results)
        {
            stream.Predictor.Record(new ObservedAction(
                operatorName.Trim(), ObservedActionKind.Search, device.MacAddress, device.DisplayName, null, query,
                DateTimeOffset.UtcNow), context);
        }
    }

    return Results.Ok(new DeviceSearchResultDto(query, results.Count, results));
});

app.MapGet("/api/stream/{mac}/timeline", (string mac, SensorRegistry registry, StreamHub stream, int minutes = 15) =>
{
    if (!registry.TryGet(mac, out var profile)) return Results.NotFound(new { error = $"MAC '{mac}' is not registered." });

    var to = DateTimeOffset.UtcNow;
    var from = to.AddMinutes(-Math.Clamp(minutes, 1, 240));

    return Results.Ok(new TimelineDto(
        profile.MacAddress, profile.DisplayName, profile.Unit, profile.ExpectedMin, profile.ExpectedMax,
        from, to, stream.Timelines.Count(profile.MacAddress),
        stream.Timelines.Range(profile.MacAddress, from, to)));
});

app.MapPost("/api/stream/commands", (CommandRequest request, CommandCenter commands) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    try
    {
        return Results.Ok(commands.Execute(request));
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/stream/commands/undo", (UndoRequest request, CommandCenter commands) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    var undone = commands.Undo(request.OperatorName);
    return undone is null
        ? Results.Conflict(new { error = "There is no command to undo." })
        : Results.Ok(undone);
});

app.MapPost("/api/stream/simulate-alert", async (
    SimulateAlertRequest request, SensorRegistry registry, TelemetryPipeline pipeline, CancellationToken token) =>
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);
    if (!registry.TryGet(request.MacAddress, out var profile)) return Results.NotFound(new { error = "Unknown device." });

    try
    {
        return Results.Ok(await pipeline.SimulateCriticalAsync(profile, request.BackgroundLoad, token));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.Run();
return 0;

static async Task<IResult> IssueActionAsync(
    IssueActionRequest request, ILogger log, Func<Task<IssueActionResultDto>> action)
{
    if (!TryValidate(request, out var errors)) return Results.ValidationProblem(errors);

    try
    {
        return Results.Ok(await action());
    }
    catch (IssueNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        // Acknowledging a resolved issue, resolving one twice: a conflict with its current state.
        return Results.Conflict(new { error = ex.Message });
    }
    catch (DbUpdateException ex)
    {
        log.LogError(ex, "Could not save an issue update.");
        return Error(StatusCodes.Status503ServiceUnavailable, "The update could not be saved, so it was not applied.");
    }
}

static IResult Error(int statusCode, string message) => Results.Json(new { error = message }, statusCode: statusCode);

static SensorProfileDto ToProfileDto(SensorProfile profile, string? deploymentPath) => new(
    profile.MacAddress,
    profile.DisplayName,
    profile.Location,
    profile.Category,
    profile.Metric,
    profile.Unit,
    profile.ExpectedMin,
    profile.ExpectedMax,
    profile.RegisteredAt,
    profile.Notes,
    profile.Attachments.Select(ToAttachmentDto).ToList(),
    deploymentPath);

// Single-profile responses resolve just that one node's path.
static string? PathFor(SensorRegistry registry, string mac) =>
    DeploymentValidator.FindPathToDevice(DeploymentProfileBuilder.Build(registry.Profiles), mac);

static AttachmentDto ToAttachmentDto(DeviceAttachment attachment) => new(
    attachment.Id,
    attachment.FileName,
    attachment.ContentType,
    attachment.SizeBytes,
    attachment.UploadedAt,
    attachment.Sha256,
    attachment.DownloadUrl);

static bool TryValidate(object model, out Dictionary<string, string[]> errors)
{
    var results = new List<ValidationResult>();
    var isValid = Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);

    errors = results
        .SelectMany(r => r.MemberNames.DefaultIfEmpty(string.Empty).Select(m => (Member: m, r.ErrorMessage)))
        .GroupBy(x => x.Member)
        .ToDictionary(g => g.Key, g => g.Select(x => x.ErrorMessage ?? "Invalid value.").ToArray());

    return isValid;
}

public partial class Program
{
    // Historical telemetry log limits: two hours when no window is given, at most a week per
    // query, and at most 2,000 readings per page.
    private static readonly TimeSpan HistoryDefaultWindow = TimeSpan.FromHours(2);
    private static readonly TimeSpan HistoryMaxWindow = TimeSpan.FromDays(7);
    private const int HistoryMaxPage = 2_000;

    // A node that has sent nothing for this long is treated as down. The simulator reports every
    // 1.2 s, so this allows for many missed packets before a node is written off.
    private static readonly TimeSpan MeshOfflineAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Builds the mesh from the registered nodes and runs the graph algorithms over it, with the
    /// requested failures and any nodes gone silent treated as down. Null when "failed" names a
    /// node that is not in the mesh.
    /// </summary>
    private static MeshReport? BuildMesh(string? failed, SensorRegistry registry, out Dictionary<string, string[]> errors)
    {
        errors = [];
        var profiles = registry.Profiles;
        var graph = MeshGraph.FromPositions(SitePlan.Place(profiles), SitePlan.RadioRangeMetres);

        var failedMacs = (failed ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(SensorRegistry.Normalise)
            .Distinct()
            .ToList();

        var unknown = failedMacs.Where(m => !graph.Contains(m)).ToList();
        if (unknown.Count > 0)
        {
            errors["failed"] = [$"Not in the mesh: {string.Join(", ", unknown)}."];
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var offline = profiles
            .Where(p => registry.LatestReading(p.MacAddress) is not { } latest || now - latest.CapturedAt > MeshOfflineAfter)
            .Select(p => p.MacAddress);

        return new MeshReport(graph, SitePlan.GatewayMac, failedMacs, offline);
    }
}
