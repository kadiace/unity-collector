using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using UnityCollector;

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
var data = Path.Combine(Path.GetTempPath(), "opencode", "collector-smoke-" + Guid.NewGuid());
var port = args.Length == 1 ? int.Parse(args[0]) : FreePort();
using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(15) };
Process? server = null;
Task<string>? serverOutput = null;
Task<string>? serverErrors = null;
var passed = 0;
var lan = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
    .SelectMany(network => network.GetIPProperties().UnicastAddresses)
    .Select(address => address.Address)
    .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && Contract.IsLan(address) && !Contract.IsLoopback(address));
var allowedCidr = lan is null ? "192.168.1.0/24" : string.Join('.', lan.GetAddressBytes().Take(3)) + ".0/24";
try
{
    Start();
    await Ready();
    foreach (var address in new[] { "127.0.0.1", "::1", "::ffff:192.168.1.2", "10.0.0.1", "172.16.0.1", "172.31.255.255", "192.168.0.1", "169.254.1.1", "fd00::1", "fe80::1" })
        Check(Contract.IsLan(IPAddress.Parse(address)), "private peer allowed: " + address);
    foreach (var address in new[] { "8.8.8.8", "172.15.0.1", "172.32.0.1", "100.64.0.1", "2001:4860:4860::8888", "::", "0.0.0.0" })
        Check(!Contract.IsLan(IPAddress.Parse(address)), "public/unspecified peer denied: " + address);
    var policy = new CollectorOptions { AllowedCidr = "10.20.30.0/24" };
    policy.Validate();
    foreach (var address in new[] { "10.20.30.0", "10.20.30.255", "::ffff:10.20.30.42", "::1" })
        Check(policy.AllowsIngress(IPAddress.Parse(address)), "configured CIDR allows: " + address);
    foreach (var address in new[] { "10.20.29.255", "10.20.31.0", "192.168.1.2", "fd00::1", "8.8.8.8" })
        Check(!policy.AllowsIngress(IPAddress.Parse(address)), "configured CIDR denies: " + address);
    foreach (var cidr in new[] { "10.0.0.0/8", "8.8.8.0/24", "not-cidr", "fd00::/24" })
    {
        policy.AllowedCidr = cidr;
        try { policy.Validate(); throw new Exception("Invalid CIDR accepted: " + cidr); }
        catch (InvalidOperationException) { Check(true, "invalid CIDR rejected: " + cidr); }
    }

    await Expect("health", await http.GetAsync("/health"), 200);
    var payload = Log(1);
    await Expect("ingest", await SendBatch(payload), 201, "\"accepted\":1");
    await Expect("idempotent retry", await SendBatch(payload), 200, "\"duplicate\":true");
    await Expect("conflicting content", await SendBatch(Log(2)), 409, "batch_conflict");
    await Expect("gzip retry", await SendBatch(Zip(payload), gzip: true), 200, "\"duplicate\":true");
    if (lan is not null)
    {
        await Expect("LAN management denied", await http.GetAsync($"http://{lan}:{port}/health"), 403, "forbidden_peer");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{lan}:{port}/api/v1/logs/batches");
        request.Headers.Add("X-Project-Id", "demo");
        request.Headers.Add("X-Build-Id", "build-1");
        request.Headers.Add("X-Session-Id", "session-1");
        request.Headers.Add("X-Batch-Id", "batch-1");
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
        await Expect("LAN ingestion allowed", await http.SendAsync(request), 200, "\"duplicate\":true");
    }
    await Expect("truncated gzip", await SendBatch(Zip(payload)[..^4], "truncated", gzip: true), 400);
    await Expect("invalid gzip", await SendBatch("not gzip"u8.ToArray(), "gzip-bad", gzip: true), 400);
    await Expect("gzip expansion cap", await SendBatch(Zip(Encoding.UTF8.GetBytes(new string('a', 40000))), "bomb", gzip: true), 413);
    await Expect("wire cap", await SendBatch(new byte[40000], "big"), 413);
    await Expect("invalid JSON", await SendBatch("{broken"u8.ToArray(), "bad"), 400);
    await Expect("missing required field", await SendBatch(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload).Replace("\"seq\":1,", "")), "missing"), 400);
    await Expect("unsupported schema", await SendBatch(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload).Replace("\"schema_version\":1", "\"schema_version\":2")), "schema"), 400);
    await Expect("explicit UTC required", await SendBatch(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload).Replace("12:00:00Z", "12:00:00")), "timestamp"), 400);
    await Expect("null required field", await SendBatch(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload).Replace("\"message\":\"hello\"", "\"message\":null")), "null"), 400);
    await Expect("header mismatch", await SendBatch(payload, "mismatch", project: "other"), 400, "header_mismatch");
    await Expect("unsafe ID", await SendBatch(payload, "../escape"), 400, "invalid_identifier");
    await Expect("all or nothing", await SendBatch(payload.Concat("bad\n"u8.ToArray()).ToArray(), "atomic"), 400);
    await Expect("record cap", await SendBatch(Log(2).Concat(Log(3)).Concat(Log(4)).ToArray(), "records"), 413);
    await Expect("sequence validation", await SendBatch(payload.Concat(payload).ToArray(), "sequences"), 400, "duplicate_sequence");
    await Expect("missing project query", await http.GetAsync("/api/v1/sessions"), 400);
    await Expect("sessions", await http.GetAsync("/api/v1/sessions?project_id=demo"), 200, "\"log_count\":1");
    await Expect("filtered sessions", await http.GetAsync("/api/v1/sessions?project_id=demo&build_id=other"), 200, "\"sessions\":[]");
    await Expect("logs", await http.GetAsync("/api/v1/sessions/session-1/logs?project_id=demo"), 200, "\"total\":1");
    await Expect("query limit", await http.GetAsync("/api/v1/sessions/session-1/logs?project_id=demo&limit=9999"), 400);
    await Expect("project isolation", await http.GetAsync("/api/v1/sessions/session-1/logs?project_id=other"), 404);
    await Expect("export", await http.GetAsync("/api/v1/sessions/session-1/export?project_id=demo"), 200, "hello");
    await Expect("projects", await http.GetAsync("/api/v1/projects"), 200, "\"project_id\":\"demo\"");
    using (var request = new HttpRequestMessage(HttpMethod.Get, "/health"))
    {
        request.Headers.Add("Origin", "https://evil.example");
        await Expect("browser origin denied", await http.SendAsync(request), 403);
    }
    using (var request = new HttpRequestMessage(HttpMethod.Get, "/health"))
    {
        request.Headers.Host = "evil.example";
        await Expect("DNS rebinding host denied", await http.SendAsync(request), 403);
    }
    await Expect("upload build", await Upload("artifact"u8.ToArray()), 201, "\"duplicate\":false");
    await Expect("retry build", await Upload("artifact"u8.ToArray()), 200, "\"duplicate\":true");
    await Expect("conflict build", await Upload("changed"u8.ToArray()), 409, "build_conflict");
    await Expect("oversized build", await Upload(new byte[70000]), 413);
    await Expect("builds list", await http.GetAsync("/api/v1/builds?project_id=demo"), 200, "build-1");
    await Expect("build detail", await http.GetAsync("/api/v1/builds/build-1?project_id=demo"), 200, "\"size_bytes\":8");
    await Expect("download", await http.GetAsync("/api/v1/builds/build-1/download?project_id=demo"), 200, "artifact");
    await Expect("build isolation", await http.GetAsync("/api/v1/builds/build-1?project_id=other"), 404);
    await Expect("JSON fallback", await http.GetAsync("/not-found"), 404, "http_error");
    var minimal = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Log(11))
        .Replace(",\"event_name\":null", "").Replace(",\"stack_trace\":null", "").Replace(",\"data_json\":{\"score\":42}", ""));
    await Expect("optional fields can be omitted", await SendBatch(minimal, "optional-fields"), 201);
    var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SendBatch(Log(10), "concurrent")));
    Check(concurrent.Count(response => response.StatusCode == HttpStatusCode.Created) == 1 &&
        concurrent.Count(response => response.StatusCode == HttpStatusCode.OK) == 3, "concurrent retry commits once");
    foreach (var response in concurrent) response.Dispose();
    await Stop();
    Start();
    await Ready();
    await Expect("retry after restart", await SendBatch(payload), 200, "\"duplicate\":true");
    await Expect("logs survive restart", await http.GetAsync("/api/v1/sessions/session-1/logs?project_id=demo"), 200, "\"total\":3");
    await Expect("build survives restart", await http.GetAsync("/api/v1/builds/build-1/download?project_id=demo"), 200, "artifact");
    var jsonl = Path.Combine(data, "logs", "demo", "1.0", "build-1", "batch-1.jsonl");
    Check(File.Exists(jsonl) && (await File.ReadAllBytesAsync(jsonl)).SequenceEqual(payload), "hierarchical JSONL preserves exact payload bytes");
    Check(File.Exists(Path.Combine(data, "builds", "demo", "1.0", "build-1", "manifest.json")) &&
        File.Exists(Path.Combine(data, "builds", "demo", "1.0", "build-1", "build.zip")), "manifest and build.zip layout");
    var events = Log(20, "error", "event", "boss", "2026-10-23T13:00:00Z").Concat(Log(21, "warning")).ToArray();
    await Expect("filter fixture", await SendBatch(events, "events"), 201);
    var query = "/api/v1/sessions/session-1/logs?project_id=demo";
    await Expect("combined filters", await http.GetAsync(query + "&levels=ERROR,critical&event_name=boss&kind=event&category=game&scene=main&client_id=client-1&version=1.0&search=HELLO&from_utc=2026-10-23T13:00:00Z&to_utc=2026-10-23T13:00:00Z"), 200, "\"total\":1");
    await Expect("filter before pagination", await http.GetAsync(query + "&levels=warning,error&offset=1&limit=1"), 200, "\"seq\":20");
    await Expect("no filter matches", await http.GetAsync(query + "&event_name=absent"), 200, "\"total\":0");
    await Expect("invalid time", await http.GetAsync(query + "&from_utc=yesterday"), 400, "invalid_query");
    await Expect("inverted time range", await http.GetAsync(query + "&from_utc=2026-10-24T00:00:00Z&to_utc=2026-10-23T00:00:00Z"), 400);
    await Expect("export filter", await http.GetAsync("/api/v1/sessions/session-1/export?project_id=demo&level=error&event_name=boss"), 200, "\"seq\":20");
    var unsafeVersion = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Log(22)).Replace("\"version\":\"1.0\"", "\"version\":\"../CON/test\""));
    await Expect("path-safe opaque version", await SendBatch(unsafeVersion, "CON"), 201);
    await Expect("case-sensitive batch identity", await SendBatch(Log(23), "con"), 201);
    var longId = new string('A', 128);
    await Expect("maximum uppercase batch ID", await SendBatch(Log(24), longId), 201);
    await Expect("maximum uppercase batch retry", await SendBatch(Log(24), longId), 200);
    await Expect("mixed batch versions", await SendBatch(Log(25).Concat(unsafeVersion).ToArray(), "mixed"), 400, "mixed_versions");
    await Stop();
    var legacyPayload = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload).Replace("\"project_id\":\"demo\"", "\"project_id\":\"legacy\""));
    var legacyRecord = JsonSerializer.Deserialize<LogRecord>(legacyPayload, Contract.Json)!;
    var legacyBatch = new Batch("legacy", "build-1", "legacy-batch",
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(legacyPayload)), DateTimeOffset.UtcNow, [legacyRecord]);
    await File.WriteAllTextAsync(Path.Combine(data, "batches", FileStore.Hash("legacy") + "-" + FileStore.Hash("legacy-batch") + ".json"),
        JsonSerializer.Serialize(legacyBatch, Contract.Json));
    var legacyBuildDirectory = Path.Combine(data, "builds", FileStore.Hash("legacy") + "-" + FileStore.Hash("build-1"));
    Directory.CreateDirectory(legacyBuildDirectory);
    await File.WriteAllTextAsync(Path.Combine(legacyBuildDirectory, "metadata.json"), JsonSerializer.Serialize(
        new BuildInfo("legacy", "1.0", "build-1", "abcdef", "old.zip", 3, "unused", DateTimeOffset.UtcNow), Contract.Json));
    await File.WriteAllTextAsync(Path.Combine(legacyBuildDirectory, "artifact"), "old");
    Start(storageCap: Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length));
    await Ready();
    await Expect("legacy batch retry", await SendBatch(legacyPayload, "legacy-batch", project: "legacy"), 200, "\"duplicate\":true");
    await Expect("legacy batch query", await http.GetAsync("/api/v1/sessions/session-1/logs?project_id=legacy"), 200, "\"total\":1");
    await Expect("legacy artifact download", await http.GetAsync("/api/v1/builds/build-1/download?project_id=legacy"), 200, "old");
    await Expect("encoded identity survives restart", await SendBatch(Log(24), longId), 200);
    await Expect("quota permits batch retry", await SendBatch(payload), 200);
    await Expect("quota permits build retry", await Upload("artifact"u8.ToArray()), 200);
    await Expect("quota rejects batch", await SendBatch(Log(26), "over-quota"), 507, "storage_quota_exceeded");
    await Expect("quota rejects new build", await Upload("artifact"u8.ToArray(), "build-2"), 507, "storage_quota_exceeded");
    Check(!Directory.EnumerateFileSystemEntries(Path.Combine(data, "staging")).Any(), "quota failure cleans staging");
    await Stop();
    var racePayload = Log(30);
    var raceCap = Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) + racePayload.Length;
    Start(storageCap: raceCap);
    await Ready();
    var quotaRace = await Task.WhenAll(SendBatch(racePayload, "quota-race-1"), SendBatch(racePayload, "quota-race-2"));
    Check(quotaRace.Count(response => response.StatusCode == HttpStatusCode.Created) == 1 &&
        quotaRace.Count(response => (int)response.StatusCode == 507) == 1, "concurrent writes cannot overrun remaining quota");
    foreach (var response in quotaRace) response.Dispose();
    Check(Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) == raceCap,
        "quota accounts exact committed bytes");
    await Stop();
    Start(rate: 2, cidr: allowedCidr.StartsWith("10.") ? "192.168.250.0/24" : "10.250.250.0/24");
    await Ready();
    if (lan is not null)
    {
        using var denied = new HttpRequestMessage(HttpMethod.Post, $"http://{lan}:{port}/api/v1/logs/batches");
        denied.Headers.Add("X-Forwarded-For", "127.0.0.1");
        await Expect("configured CIDR rejects real LAN socket despite forwarded header", await http.SendAsync(denied), 403, "forbidden_peer");
    }
    await Expect("per-IP remaining permit", await http.GetAsync("/health"), 200);
    await Expect("per-IP rate cap", await http.GetAsync("/health"), 429, "rate_limited");
    Console.WriteLine($"PASS: {passed} checks, real HTTP at {http.BaseAddress}");
}
finally
{
    await Stop();
    if (Directory.Exists(data)) Directory.Delete(data, true);
}

void Start(long storageCap = 10737418240, int rate = 1000, string? cidr = null)
{
    var start = new ProcessStartInfo("dotnet") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
    start.ArgumentList.Add(Path.Combine(root, "bin", "Debug", "net10.0", "Collector.dll"));
    start.Environment["ASPNETCORE_URLS"] = $"http://0.0.0.0:{port}";
    start.Environment["Collector__DataDirectory"] = data;
    start.Environment["Collector__MaxBatchBytes"] = "16384";
    start.Environment["Collector__MaxBatchRecords"] = "2";
    start.Environment["Collector__MaxBuildBytes"] = "32768";
    start.Environment["Collector__AllowedCidr"] = cidr ?? allowedCidr;
    start.Environment["Collector__RequestsPerMinutePerIp"] = rate.ToString();
    start.Environment["Collector__MaxStorageBytes"] = storageCap.ToString();
    server = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch collector.");
    serverOutput = server.StandardOutput.ReadToEndAsync();
    serverErrors = server.StandardError.ReadToEndAsync();
}

async Task Stop()
{
    if (server is null) return;
    if (!server.HasExited) server.Kill(entireProcessTree: true);
    await server.WaitForExitAsync();
    var output = await serverOutput!;
    var errors = await serverErrors!;
    if (!string.IsNullOrWhiteSpace(errors)) Console.Error.WriteLine(output + errors);
    server.Dispose();
    server = null;
}

async Task Ready()
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (!deadline.IsCancellationRequested)
    {
        if (server!.HasExited) throw new InvalidOperationException(await serverOutput! + await serverErrors!);
        try
        {
            using var response = await http.GetAsync("/health", deadline.Token);
            if (response.IsSuccessStatusCode) return;
        }
        catch (HttpRequestException) { }
        await Task.Delay(100, deadline.Token);
    }
    throw new TimeoutException("Collector did not become ready.");
}

async Task<HttpResponseMessage> SendBatch(byte[] payload, string batch = "batch-1", bool gzip = false, string project = "demo")
{
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/logs/batches");
    request.Headers.Add("X-Project-Id", project);
    request.Headers.Add("X-Build-Id", "build-1");
    request.Headers.Add("X-Session-Id", "session-1");
    request.Headers.Add("X-Batch-Id", batch);
    request.Content = new ByteArrayContent(payload);
    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
    if (gzip) request.Content.Headers.ContentEncoding.Add("gzip");
    return await http.SendAsync(request);
}

async Task<HttpResponseMessage> Upload(byte[] payload, string build = "build-1")
{
    using var form = new MultipartFormDataContent();
    form.Add(new StringContent("demo"), "project_id");
    form.Add(new StringContent("1.0"), "version");
    form.Add(new StringContent(build), "build_id");
    form.Add(new StringContent("abcdef"), "git_commit_sha");
    form.Add(new ByteArrayContent(payload), "file", "../../game.zip");
    return await http.PostAsync("/api/v1/builds", form);
}

async Task Expect(string name, HttpResponseMessage response, int status, string? contains = null)
{
    using (response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Check((int)response.StatusCode == status && (contains is null || body.Contains(contains, StringComparison.Ordinal)),
            $"{name}: {(int)response.StatusCode} {body}");
    }
}

void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    passed++;
    Console.WriteLine("PASS " + description);
}

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static byte[] Zip(byte[] payload)
{
    using var output = new MemoryStream();
    using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true)) gzip.Write(payload);
    return output.ToArray();
}

static byte[] Log(int sequence, string level = "info", string kind = "log", string? eventName = null,
    string timestamp = "2026-10-23T12:00:00Z") => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
{
    schema_version = 1, timestamp_utc = timestamp, project_id = "demo", version = "1.0",
    build_id = "build-1", client_id = "client-1", session_id = "session-1", seq = sequence,
    kind, level, category = "game", scene = "main", event_name = eventName,
    message = "hello", stack_trace = (string?)null, data_json = new { score = 42 }
}) + "\n");
