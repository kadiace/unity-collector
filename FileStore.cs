using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UnityCollector;

public sealed class FileStore : IDisposable
{
    private readonly string root;
    private readonly FileStream ownership;
    private readonly SemaphoreSlim writer = new(1, 1);
    private ConcurrentDictionary<string, Batch>? batchCache;
    private ConcurrentDictionary<string, Batch> BatchCache =>
        LazyInitializer.EnsureInitialized(ref batchCache, () => new(StringComparer.OrdinalIgnoreCase));
    private readonly long maxStorageBytes;
    private long storedBytes;

    public FileStore(CollectorOptions options)
    {
        root = Path.GetFullPath(options.DataDirectory);
        maxStorageBytes = options.MaxStorageBytes;
        Directory.CreateDirectory(root);
        ownership = new FileStream(Path.Combine(root, "collector.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        Directory.CreateDirectory(Path.Combine(root, "batches"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(Path.Combine(root, "builds"));
        Directory.CreateDirectory(Path.Combine(root, "staging"));
        foreach (var path in Directory.EnumerateFileSystemEntries(Path.Combine(root, "staging")))
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
        }
        storedBytes = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => path != Path.Combine(root, "collector.lock")).Sum(path => new FileInfo(path).Length);
    }

    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private string Key(string project, string id) => Hash(project) + "-" + Hash(id);

    private static string Segment(string value)
    {
        if (value.Length <= 128 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-') && value.Any(char.IsAsciiLetterUpper))
        {
            var mask = new byte[(value.Length + 7) / 8];
            for (var index = 0; index < value.Length; index++)
                if (char.IsAsciiLetterUpper(value[index])) mask[index / 8] |= (byte)(1 << (index % 8));
            return "~" + value.ToLowerInvariant() + "~" + Convert.ToHexStringLower(mask);
        }
        var result = new StringBuilder();
        var bytes = Encoding.UTF8.GetBytes(value);
        var stem = value.Split('.')[0];
        var reserved = new[] { "con", "prn", "aux", "nul", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
            "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9" }.Contains(stem, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < bytes.Length; index++)
        {
            var octet = bytes[index];
            if (!(reserved && index == 0) && (octet is >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'_' or (byte)'-' ||
                octet == (byte)'.' && index > 0 && index < bytes.Length - 1)) result.Append((char)octet);
            else result.Append('%').Append(octet.ToString("X2"));
        }
        return result.Length > 180 ? "~" + Hash(value) : result.ToString();
    }

    private static string DecodeIdentifier(string segment)
    {
        if (!segment.StartsWith('~')) return Uri.UnescapeDataString(segment);
        var separator = segment.LastIndexOf('~');
        var characters = segment[1..separator].ToCharArray();
        var mask = Convert.FromHexString(segment[(separator + 1)..]);
        for (var index = 0; index < characters.Length; index++)
            if ((mask[index / 8] & (1 << (index % 8))) != 0) characters[index] = char.ToUpperInvariant(characters[index]);
        return new string(characters);
    }

    private string BuildDirectory(BuildInfo build) => Path.Combine(root, "builds", Segment(build.ProjectId), Segment(build.Version), Segment(build.BuildId));

    private void CheckQuota(long additional)
    {
        if (additional > maxStorageBytes - storedBytes)
            throw new ApiException(507, "storage_quota_exceeded", "Collector MaxStorageBytes would be exceeded.");
    }

    public async Task<bool> SaveBatch(Batch batch, byte[] payload, CancellationToken cancellation)
    {
        await writer.WaitAsync(cancellation);
        try
        {
            await foreach (var existing in Batches(batch.ProjectId, cancellation))
            {
                if (existing.BatchId != batch.BatchId) continue;
                if (existing.Sha256 != batch.Sha256 || existing.BuildId != batch.BuildId)
                    throw new ApiException(409, "batch_conflict", "batch_id already exists with different content or headers.");
                return false;
            }
            if (batch.Logs.Any(log => log.Version != batch.Logs[0].Version))
                throw new ApiException(400, "mixed_versions", "All records in a new batch must have the same version.");
            CheckQuota(payload.LongLength);
            var destination = Path.Combine(root, "logs", Segment(batch.ProjectId), Segment(batch.Logs[0].Version),
                Segment(batch.BuildId), Segment(batch.BatchId) + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = Path.Combine(root, "staging", Guid.NewGuid() + ".jsonl");
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await output.WriteAsync(payload, cancellation);
                    await output.FlushAsync(cancellation);
                    output.Flush(true);
                }
                File.Move(temporary, destination);
                BatchCache[destination] = batch;
                storedBytes += payload.LongLength;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return true;
        }
        finally { writer.Release(); }
    }

    public async Task<(BuildInfo Build, bool Created)> SaveBuild(string project, string version,
        string buildId, string commit, IFormFile file, long limit, CancellationToken cancellation)
    {
        await writer.WaitAsync(cancellation);
        var temporary = Path.Combine(root, "staging", Guid.NewGuid().ToString());
        try
        {
            Directory.CreateDirectory(temporary);
            var existing = (await Builds(project, cancellation)).SingleOrDefault(build => build.BuildId == buildId);
            string digest;
            long size = 0;
            await using (var input = file.OpenReadStream())
            await using (Stream output = existing is not null ? Stream.Null : new FileStream(Path.Combine(temporary, "build.zip"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, cancellation)) > 0)
                {
                    size += count;
                    if (size > limit) throw new ApiException(413, "build_too_large", "Build exceeds MaxBuildBytes.");
                    if (existing is null) CheckQuota(size);
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
                }
                await output.FlushAsync(cancellation);
                if (output is FileStream fileOutput) fileOutput.Flush(true);
                digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            if (size == 0) throw new ApiException(400, "empty_build", "Build file cannot be empty.");
            var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl))
                throw new ApiException(400, "invalid_filename", "Invalid download filename.");
            var info = new BuildInfo(project, version, buildId, commit, name, size, digest, DateTimeOffset.UtcNow);
            if (existing is not null)
            {
                if (existing.Sha256 != digest || existing.Version != version || existing.GitCommitSha != commit || existing.FileName != name)
                    throw new ApiException(409, "build_conflict", "build_id already exists with different content or metadata.");
                return (existing, false);
            }
            var manifest = JsonSerializer.SerializeToUtf8Bytes(info, Contract.Json);
            CheckQuota(size + manifest.LongLength);
            await Write(Path.Combine(temporary, "manifest.json"), info, cancellation);
            var destination = BuildDirectory(info);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Directory.Move(temporary, destination);
            storedBytes += size + manifest.LongLength;
            return (info, true);
        }
        finally
        {
            try { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            finally { writer.Release(); }
        }
    }

    public async Task SaveBuildFromFileAsync(BuildInfo info, string stagingZipPath, CancellationToken cancellation)
    {
        var temporary = Path.Combine(root, "staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        await writer.WaitAsync(cancellation);
        try
        {
            var manifest = JsonSerializer.SerializeToUtf8Bytes(info, Contract.Json);
            CheckQuota(info.SizeBytes + manifest.LongLength);
            File.Move(stagingZipPath, Path.Combine(temporary, "build.zip"));
            await Write(Path.Combine(temporary, "manifest.json"), info, cancellation);
            var destination = BuildDirectory(info);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Directory.Move(temporary, destination);
            storedBytes += info.SizeBytes + manifest.LongLength;
        }
        finally
        {
            try { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            finally { writer.Release(); }
        }
    }

    public async IAsyncEnumerable<Batch> Batches(string? project, [EnumeratorCancellation] CancellationToken cancellation)
    {
        var cache = BatchCache;
        var pattern = project is null ? "*.json" : Hash(project) + "-*.json";
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "batches"), pattern))
        {
            if (cache.TryGetValue(file, out var cached))
            {
                yield return cached;
                continue;
            }
            var loaded = await Read<Batch>(file, cancellation);
            cache[file] = loaded;
            yield return loaded;
        }
        var logsRoot = project is null ? Path.Combine(root, "logs") : Path.Combine(root, "logs", Segment(project));
        if (!Directory.Exists(logsRoot)) yield break;

        var uncached = new List<string>();
        foreach (var file in Directory.EnumerateFiles(logsRoot, "*.jsonl", SearchOption.AllDirectories))
        {
            if (cache.TryGetValue(file, out var cached))
                yield return cached;
            else
                uncached.Add(file);
        }

        if (uncached.Count == 0) yield break;

        var newlyLoaded = new ConcurrentBag<Batch>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount * 2, 4, 32),
            CancellationToken = cancellation
        };
        await Parallel.ForEachAsync(uncached, parallelOptions, async (file, ct) =>
        {
            var payload = await File.ReadAllBytesAsync(file, ct);
            var logs = new List<LogRecord>();
            using var lines = new StringReader(new UTF8Encoding(false, true).GetString(payload));
            while (lines.ReadLine() is { } line) logs.Add(JsonSerializer.Deserialize<LogRecord>(line, Contract.Json)!);
            var first = logs[0];
            var batchId = DecodeIdentifier(Path.GetFileNameWithoutExtension(file));
            var batch = new Batch(first.ProjectId, first.BuildId, batchId,
                Convert.ToHexStringLower(SHA256.HashData(payload)), File.GetLastWriteTimeUtc(file), logs.ToArray());
            cache[file] = batch;
            newlyLoaded.Add(batch);
        });

        foreach (var batch in newlyLoaded)
            yield return batch;
    }

    public async Task<List<BuildInfo>> Builds(string? project, CancellationToken cancellation)
    {
        var result = new List<BuildInfo>();
        var pattern = project is null ? "*" : Hash(project) + "-*";
        foreach (var directory in Directory.EnumerateDirectories(Path.Combine(root, "builds"), pattern))
            if (File.Exists(Path.Combine(directory, "metadata.json")))
                result.Add(await Read<BuildInfo>(Path.Combine(directory, "metadata.json"), cancellation));
        var buildsRoot = project is null ? Path.Combine(root, "builds") : Path.Combine(root, "builds", Segment(project));
        if (Directory.Exists(buildsRoot))
            foreach (var file in Directory.EnumerateFiles(buildsRoot, "manifest.json", SearchOption.AllDirectories))
                result.Add(await Read<BuildInfo>(file, cancellation));
        return result;
    }

    public async Task<BuildInfo> Build(string project, string build, CancellationToken cancellation)
    {
        return (await Builds(project, cancellation)).SingleOrDefault(info => info.BuildId == build)
            ?? throw new ApiException(404, "build_not_found", "Build not found.");
    }

    public string DataRoot => root;

    public string Artifact(BuildInfo build)
    {
        var path = Path.Combine(BuildDirectory(build), "build.zip");
        return File.Exists(path) ? path : Path.Combine(root, "builds", Key(build.ProjectId, build.BuildId), "artifact");
    }

    public async Task<JsonElement?> ReadLayoutAsync(string project, CancellationToken cancellation)
    {
        var path = Path.Combine(root, $"dashboard-layout-{Segment(project)}.json");
        if (!File.Exists(path)) return null;
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
        return document.RootElement.Clone();
    }

    public async Task SaveLayoutAsync(string project, JsonElement layout, CancellationToken cancellation)
    {
        var target = Path.Combine(root, $"dashboard-layout-{Segment(project)}.json");
        var staging = Path.Combine(root, "staging", $"{Guid.NewGuid():N}.json");
        await writer.WaitAsync(cancellation);
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, layout, cancellationToken: cancellation);
                await stream.FlushAsync(cancellation);
                stream.Flush(true);
            }
            File.Move(staging, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
            writer.Release();
        }
    }

    private static async Task<T> Read<T>(string path, CancellationToken cancellation)
    {
        await using var stream = File.OpenRead(path);
        return (await JsonSerializer.DeserializeAsync<T>(stream, Contract.Json, cancellation))!;
    }

    private static async Task Write<T>(string path, T value, CancellationToken cancellation)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 65536, FileOptions.Asynchronous);
        await JsonSerializer.SerializeAsync(stream, value, Contract.Json, cancellation);
        await stream.FlushAsync(cancellation);
        stream.Flush(true);
    }

    public void Dispose()
    {
        ownership.Dispose();
        writer.Dispose();
    }
}
