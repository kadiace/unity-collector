using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using UnityCollector;

var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["urls"] is null) builder.WebHost.UseUrls("http://0.0.0.0:8080");
var options = builder.Configuration.GetSection("Collector").Get<CollectorOptions>() ?? new();
options.Validate();
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = Math.Max(options.MaxBatchBytes, options.MaxBuildBytes + 65536));
builder.Services.Configure<FormOptions>(form =>
{
    form.MultipartBodyLengthLimit = options.MaxBuildBytes;
    form.ValueLengthLimit = 4096;
    form.ValueCountLimit = 8;
    form.MultipartHeadersLengthLimit = 8192;
});
builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
builder.Services.AddSingleton(options);
var autoBuildOptions = builder.Configuration.GetSection("AutoBuild").Get<AutoBuildOptions>() ?? new();
builder.Services.AddSingleton(autoBuildOptions);
builder.Services.AddSingleton<FileStore>();
builder.Services.AddSingleton<AutoBuildService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AutoBuildService>());
builder.Services.AddRateLimiter(limiter =>
{
    limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var peer = context.Connection.RemoteIpAddress;
        if (peer?.IsIPv4MappedToIPv6 == true) peer = peer.MapToIPv4();
        return RateLimitPartition.GetFixedWindowLimiter(peer?.ToString() ?? "unknown", _ => new()
        {
            PermitLimit = options.RequestsPerMinutePerIp,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
    limiter.OnRejected = async (context, cancellation) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        await Error(context.HttpContext, 429, "rate_limited", "Per-IP request limit reached; retry after 60 seconds.");
    };
});
var app = builder.Build();
_ = app.Services.GetRequiredService<FileStore>();
using var capacity = new SemaphoreSlim(options.MaxConcurrentRequests);

app.Use(async (context, next) =>
{
    try
    {
        var ingress = context.Request.Path == "/api/v1/logs/batches" && HttpMethods.IsPost(context.Request.Method);
        var peer = context.Connection.RemoteIpAddress;
        if (!(ingress ? options.AllowsIngress(peer) : Contract.IsLoopback(peer)))
            throw new ApiException(403, "forbidden_peer", ingress ? "Ingestion requires a peer in AllowedCidr or loopback." : "Management requires a loopback peer.");
        if (!ingress && context.Request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1"))
            throw new ApiException(403, "forbidden_host", "Management requires a localhost Host header.");
        if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers.ContainsKey("Sec-Fetch-Site"))
            throw new ApiException(403, "browser_request_denied", "Direct browser-origin requests are not allowed; use a localhost backend proxy.");
        if (!await capacity.WaitAsync(0, context.RequestAborted))
            throw new ApiException(429, "busy", "Collector request capacity reached; retry later.");
        try { await next(context); }
        finally { capacity.Release(); }
    }
    catch (ApiException exception)
    {
        await Error(context, exception.Status, exception.Code, exception.Message);
    }
    catch (BadHttpRequestException exception)
    {
        await Error(context, exception.StatusCode, "invalid_request", "Malformed request or request body limit exceeded.");
    }
    catch (InvalidDataException exception) when (exception.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
    {
        await Error(context, 413, "request_limit_exceeded", "Multipart request exceeds a configured form limit.");
    }
    catch (Exception exception) when (exception is JsonException or InvalidDataException or DecoderFallbackException)
    {
        await Error(context, 400, "invalid_body", "Malformed JSON, UTF-8, gzip or multipart body.");
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception exception)
    {
        app.Logger.LogError(exception, "Request failed");
        if (context.Response.HasStarted) context.Abort();
        else await Error(context, 500, "storage_error", "Collector could not complete the request.");
    }
});
app.UseRateLimiter();
app.UseStatusCodePages(async status =>
{
    await status.HttpContext.Response.WriteAsJsonAsync(new { error = "http_error", message = $"HTTP {status.HttpContext.Response.StatusCode}" });
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", schema_version = 1 }));

app.MapPost("/api/v1/logs/batches", async (HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var project = Header(request, "X-Project-Id");
    var build = Header(request, "X-Build-Id");
    var batch = Header(request, "X-Batch-Id");
    var mediaType = request.ContentType?.Split(';')[0].Trim();
    if (mediaType is not ("application/x-ndjson" or "application/ndjson"))
        throw new ApiException(415, "unsupported_media_type", "Use application/x-ndjson.");
    var encoding = request.Headers.ContentEncoding.ToString();
    if (encoding is not ("" or "identity" or "gzip"))
        throw new ApiException(415, "unsupported_encoding", "Only identity or gzip Content-Encoding is supported.");
    var bodyLimit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = options.MaxBatchBytes;
    if (request.ContentLength > options.MaxBatchBytes)
        throw new ApiException(413, "batch_too_large", "Batch exceeds MaxBatchBytes.");
    var wire = await ReadBounded(request.Body, options.MaxBatchBytes, cancellation);
    using var compressed = new MemoryStream(wire);
    using var gzip = encoding == "gzip" ? new GZipStream(compressed, CompressionMode.Decompress) : null;
    var payload = gzip is null ? wire : await ReadBounded(gzip, options.MaxBatchBytes, cancellation);
    if (gzip is not null) ValidateGzip(wire, payload);
    var text = new UTF8Encoding(false, true).GetString(payload);
    var logs = new List<LogRecord>();
    var sequences = new HashSet<(string, string, long)>();
    using var lines = new StringReader(text);
    while (lines.ReadLine() is { } line)
    {
        if (string.IsNullOrWhiteSpace(line)) throw new ApiException(400, "empty_line", "NDJSON cannot contain blank lines.");
        if (logs.Count >= options.MaxBatchRecords) throw new ApiException(413, "too_many_records", "Batch exceeds MaxBatchRecords.");
        var log = JsonSerializer.Deserialize<LogRecord>(line, Contract.Json)
            ?? throw new ApiException(400, "invalid_log", "Each line must be a log object.");
        Contract.Validate(log, project, build);
        if (!sequences.Add((log.ClientId, log.SessionId, log.Seq)))
            throw new ApiException(400, "duplicate_sequence", "A batch cannot repeat a client_id/session_id/seq tuple.");
        logs.Add(log);
    }
    if (logs.Count == 0) throw new ApiException(400, "empty_batch", "A batch must contain at least one log.");
    var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
    var created = await store.SaveBatch(new(project, build, batch, digest, DateTimeOffset.UtcNow, logs.ToArray()), payload, cancellation);
    return Results.Json(new { batch_id = batch, accepted = logs.Count, duplicate = !created, sha256 = digest }, statusCode: created ? 201 : 200);
});

app.MapPost("/api/v1/builds", async (HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    if (request.ContentType?.StartsWith("multipart/form-data;", StringComparison.OrdinalIgnoreCase) != true)
        throw new ApiException(415, "unsupported_media_type", "Use multipart/form-data.");
    var form = await request.ReadFormAsync(cancellation);
    var project = Contract.Id(form["project_id"].Count == 1 ? form["project_id"].ToString() : null, "project_id");
    var build = Contract.Id(form["build_id"].Count == 1 ? form["build_id"].ToString() : null, "build_id");
    var version = Contract.Text(form["version"].Count == 1 ? form["version"].ToString() : null, "version", 256);
    var commit = Contract.Text(form["git_commit_sha"].Count == 1 ? form["git_commit_sha"].ToString() : null, "git_commit_sha", 128);
    if (form.Files.Count != 1 || form.Files[0].Name != "file")
        throw new ApiException(400, "missing_file", "Exactly one file part named file is required.");
    if (form.Files[0].Length > options.MaxBuildBytes)
        throw new ApiException(413, "build_too_large", "Build exceeds MaxBuildBytes.");
    var result = await store.SaveBuild(project, version, build, commit, form.Files[0], options.MaxBuildBytes, cancellation);
    return Results.Json(new { build = result.Build, duplicate = !result.Created }, statusCode: result.Created ? 201 : 200);
});

app.MapGet("/api/v1/builds", async (HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var project = QueryId(request, "project_id", false);
    return Results.Ok(new { builds = (await store.Builds(project, cancellation)).OrderByDescending(build => build.UploadedUtc) });
});
app.MapGet("/api/v1/builds/{id}", async (string id, HttpRequest request, FileStore store, CancellationToken cancellation) =>
    Results.Ok(await store.Build(QueryId(request, "project_id")!, Contract.Id(id, "build_id"), cancellation)));
app.MapGet("/api/v1/builds/{id}/download", async (string id, HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var build = await store.Build(QueryId(request, "project_id")!, Contract.Id(id, "build_id"), cancellation);
    return Results.File(store.Artifact(build), "application/octet-stream", build.FileName, enableRangeProcessing: true);
});

app.MapGet("/api/v1/projects", async (FileStore store, CancellationToken cancellation) =>
{
    var projects = new HashSet<string>(StringComparer.Ordinal);
    await foreach (var batch in store.Batches(null, cancellation)) projects.Add(batch.ProjectId);
    foreach (var build in await store.Builds(null, cancellation)) projects.Add(build.ProjectId);
    return Results.Ok(new { projects = projects.Order().Select(project => new { project_id = project }) });
});
app.MapGet("/api/v1/sessions", async (HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var project = QueryId(request, "project_id")!;
    var build = QueryId(request, "build_id", false);
    var sessions = new Dictionary<string, SessionSummary>(StringComparer.Ordinal);
    await foreach (var batch in store.Batches(project, cancellation))
    {
        if (build is not null && batch.BuildId != build) continue;
        foreach (var log in batch.Logs)
        {
            if (!sessions.TryGetValue(log.SessionId, out var summary))
                sessions.Add(log.SessionId, summary = new(log.SessionId, project, log.TimestampUtc));
            summary.Add(log);
        }
    }
    return Results.Ok(new { sessions = sessions.Values.OrderByDescending(session => session.LastTimestampUtc) });
});
app.MapGet("/api/v1/sessions/{id}/logs", async (string id, HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var skip = QueryNumber(request, "offset", 0, int.MaxValue);
    var limit = QueryNumber(request, "limit", Math.Min(100, options.MaxQueryRecords), options.MaxQueryRecords);
    if (limit == 0) throw new ApiException(400, "invalid_query", "limit must be positive.");
    var logs = await SessionLogs(id, request, store, cancellation);
    return Results.Ok(new { logs = logs.Skip(skip).Take(limit), total = logs.Count, offset = skip, limit });
});
app.MapGet("/api/v1/sessions/{id}/export", async (string id, HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var logs = await SessionLogs(id, request, store, cancellation);
    return Results.Stream(async output =>
    {
        foreach (var log in logs)
        {
            await JsonSerializer.SerializeAsync(output, log, Contract.Json, cancellation);
            await output.WriteAsync("\n"u8.ToArray(), cancellation);
        }
    }, "application/x-ndjson", $"{id}.ndjson");
});

app.MapGet("/api/v1/autobuild/status", (AutoBuildService autoBuild) => Results.Ok(autoBuild.GetStatus()));
app.MapPost("/api/v1/autobuild/sync", (HttpRequest request, AutoBuildService autoBuild) =>
{
    var force = string.Equals(request.Query["force"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
    var started = autoBuild.TriggerSync(force);
    return Results.Accepted(value: new { started, status = autoBuild.GetStatus() });
});
app.MapGet("/api/v1/autobuild/develop/commits", async (HttpRequest request, AutoBuildService autoBuild, CancellationToken cancellation) =>
{
    var limit = QueryNumber(request, "limit", 30, 100);
    if (limit == 0) throw new ApiException(400, "invalid_query", "limit must be positive.");
    var refresh = string.Equals(request.Query["refresh"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
    var commits = await autoBuild.GetDevelopCommitsAsync(limit, refresh, cancellation);
    return Results.Ok(new { branch = autoBuild.GetStatus().DevelopBranch, commits });
});
app.MapPost("/api/v1/autobuild/develop/build", async (HttpRequest request, AutoBuildService autoBuild, CancellationToken cancellation) =>
{
    var body = await JsonSerializer.DeserializeAsync<DevelopBuildRequest>(request.Body, Contract.Json, cancellation)
        ?? throw new ApiException(400, "invalid_body", "Expected JSON body with commit_sha.");
    var started = autoBuild.TriggerDevelopBuild(body.CommitSha);
    return Results.Accepted(value: new { started, status = autoBuild.GetStatus() });
});
app.MapGet("/api/v1/dashboard/layout", async (HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var project = QueryId(request, "project_id")!;
    var layout = await store.ReadLayoutAsync(project, cancellation);
    return Results.Ok(new { project_id = project, layout });
});
app.MapPut("/api/v1/dashboard/layout", async (HttpRequest request, FileStore store, CancellationToken cancellation) =>
{
    var project = QueryId(request, "project_id")!;
    using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellation);
    await store.SaveLayoutAsync(project, document.RootElement.Clone(), cancellation);
    return Results.Ok(new { project_id = project, saved = true });
});

app.Run();

static async Task Error(HttpContext context, int status, string code, string message)
{
    if (context.Response.HasStarted) { context.Abort(); return; }
    if (status == 413 && context.Request.Protocol.StartsWith("HTTP/1.", StringComparison.Ordinal))
        context.Response.Headers.Connection = "close";
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { error = code, message }, context.RequestAborted);
}

static string Header(HttpRequest request, string name) => Contract.Id(
    request.Headers[name].Count == 1 ? request.Headers[name].ToString() : null, name);

static string? QueryId(HttpRequest request, string name, bool required = true)
{
    if (!required && !request.Query.ContainsKey(name)) return null;
    return Contract.Id(request.Query[name].Count == 1 ? request.Query[name].ToString() : null, name);
}

static int QueryNumber(HttpRequest request, string name, int fallback, int maximum)
{
    if (!request.Query.ContainsKey(name)) return fallback;
    if (request.Query[name].Count != 1 || !int.TryParse(request.Query[name], out var value) || value < 0 || value > maximum)
        throw new ApiException(400, "invalid_query", $"{name} must be between 0 and {maximum}.");
    return value;
}

static async Task<byte[]> ReadBounded(Stream input, long limit, CancellationToken cancellation)
{
    using var output = new MemoryStream();
    var buffer = new byte[65536];
    int count;
    while ((count = await input.ReadAsync(buffer, cancellation)) > 0)
    {
        if (output.Length + count > limit) throw new ApiException(413, "batch_too_large", "Decoded batch exceeds MaxBatchBytes.");
        await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
    }
    return output.ToArray();
}

static void ValidateGzip(byte[] wire, byte[] payload)
{
    if (wire.Length < 18 || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(wire.Length - 4)) != payload.Length)
        throw new ApiException(400, "invalid_gzip", "Expected one complete gzip member.");
    uint checksum = uint.MaxValue;
    foreach (var octet in payload)
    {
        checksum ^= octet;
        for (var bit = 0; bit < 8; bit++)
            checksum = (checksum >> 1) ^ ((checksum & 1) == 0 ? 0u : 0xedb88320u);
    }
    if (~checksum != System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(wire.Length - 8)))
        throw new ApiException(400, "invalid_gzip", "Invalid gzip checksum.");
}

static async Task<List<LogRecord>> SessionLogs(string id, HttpRequest request, FileStore store, CancellationToken cancellation)
{
    Contract.Id(id, "session_id");
    var project = QueryId(request, "project_id")!;
    var build = QueryId(request, "build_id", false);
    var logs = new List<LogRecord>();
    await foreach (var batch in store.Batches(project, cancellation))
        if (build is null || batch.BuildId == build)
            logs.AddRange(batch.Logs.Where(log => log.SessionId == id));
    if (logs.Count == 0) throw new ApiException(404, "session_not_found", "Session not found.");
    var levels = request.Query["levels"].Concat(request.Query["level"])
        .SelectMany(value => (value ?? "").Split(',')).Select(value => value.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (levels.Contains("")) throw new ApiException(400, "invalid_query", "Level filters must be nonblank.");
    var from = QueryTimestamp(request, "from_utc");
    var to = QueryTimestamp(request, "to_utc");
    if (from > to) throw new ApiException(400, "invalid_query", "from_utc must not exceed to_utc.");
    foreach (var name in new[] { "version", "client_id", "kind", "category", "scene", "event_name", "search" })
        if (request.Query.ContainsKey(name) && (request.Query[name].Count != 1 || string.IsNullOrWhiteSpace(request.Query[name])))
            throw new ApiException(400, "invalid_query", $"{name} must have one nonblank value.");
    logs = logs.Where(log =>
        (levels.Count == 0 || levels.Contains(log.Level)) &&
        (from is null || log.TimestampUtc >= from) && (to is null || log.TimestampUtc <= to) &&
        Matches("version", log.Version) && Matches("client_id", log.ClientId) && Matches("kind", log.Kind) &&
        Matches("category", log.Category) && Matches("scene", log.Scene) && Matches("event_name", log.EventName) &&
        (!request.Query.ContainsKey("search") || log.Message.Contains(request.Query["search"].ToString(), StringComparison.OrdinalIgnoreCase) ||
         log.StackTrace?.Contains(request.Query["search"].ToString(), StringComparison.OrdinalIgnoreCase) == true)).ToList();
    return logs.OrderBy(log => log.TimestampUtc).ThenBy(log => log.ClientId, StringComparer.Ordinal).ThenBy(log => log.Seq).ToList();

    bool Matches(string name, string? value) => !request.Query.ContainsKey(name) || value == request.Query[name].ToString();
}

static DateTimeOffset? QueryTimestamp(HttpRequest request, string name)
{
    if (!request.Query.ContainsKey(name)) return null;
    var text = request.Query[name].ToString();
    if (request.Query[name].Count != 1 || !(text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal)) ||
        !DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var timestamp))
        throw new ApiException(400, "invalid_query", $"{name} must be an explicit UTC timestamp.");
    return timestamp;
}

sealed class SessionSummary(string sessionId, string projectId, DateTimeOffset timestamp)
{
    public string SessionId { get; } = sessionId;
    public string ProjectId { get; } = projectId;
    public HashSet<string> BuildIds { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Versions { get; } = new(StringComparer.Ordinal);
    public HashSet<string> ClientIds { get; } = new(StringComparer.Ordinal);
    public DateTimeOffset FirstTimestampUtc { get; private set; } = timestamp;
    public DateTimeOffset LastTimestampUtc { get; private set; } = timestamp;
    public long LogCount { get; private set; }
    public long ErrorCount { get; private set; }

    public void Add(LogRecord log)
    {
        BuildIds.Add(log.BuildId);
        Versions.Add(log.Version);
        ClientIds.Add(log.ClientId);
        if (log.TimestampUtc < FirstTimestampUtc) FirstTimestampUtc = log.TimestampUtc;
        if (log.TimestampUtc > LastTimestampUtc) LastTimestampUtc = log.TimestampUtc;
        LogCount++;
        if (log.Level is "error" or "fatal") ErrorCount++;
    }
}
