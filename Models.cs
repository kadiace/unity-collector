using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace UnityCollector;

public sealed class CollectorOptions
{
    public string DataDirectory { get; set; } = "data";
    public long MaxBatchBytes { get; set; } = 4 * 1024 * 1024;
    public int MaxBatchRecords { get; set; } = 10000;
    public long MaxBuildBytes { get; set; } = 512L * 1024 * 1024;
    public int MaxQueryRecords { get; set; } = 1000;
    public int MaxConcurrentRequests { get; set; } = 8;
    public string AllowedCidr { get; set; } = "192.168.1.0/24";
    public int RequestsPerMinutePerIp { get; set; } = 120;
    public long MaxStorageBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    public bool AllowsIngress(IPAddress? address)
    {
        if (Contract.IsLoopback(address)) return true;
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return System.Net.IPNetwork.Parse(AllowedCidr).Contains(address);
    }

    public void Validate()
    {
        if (MaxBatchBytes is < 1 or > int.MaxValue || MaxBatchRecords < 1 ||
            MaxBuildBytes is < 1 or > long.MaxValue - 65536 || MaxQueryRecords < 1 ||
            MaxConcurrentRequests < 1 || RequestsPerMinutePerIp < 1 || MaxStorageBytes < 1 ||
            !System.Net.IPNetwork.TryParse(AllowedCidr, out var network) || network.PrefixLength != 24 ||
            network.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            !Contract.IsLan(network.BaseAddress) || Contract.IsLoopback(network.BaseAddress) ||
            string.IsNullOrWhiteSpace(DataDirectory))
            throw new InvalidOperationException("Invalid Collector configuration.");
    }
}

public sealed record LogRecord(
    int SchemaVersion, [property: JsonConverter(typeof(UtcTimestampConverter))] DateTimeOffset TimestampUtc, string ProjectId, string Version,
    string BuildId, string ClientId, string SessionId, long Seq, string Kind,
    string Level, string Category, string? Scene, string Message, string? EventName = null,
    string? StackTrace = null, JsonElement? DataJson = null);

public sealed class UtcTimestampConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } text ||
            !(text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !reader.TryGetDateTimeOffset(out var timestamp))
            throw new JsonException("timestamp_utc must be an ISO 8601 timestamp with an explicit UTC suffix.");
        return timestamp;
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

public sealed record Batch(string ProjectId, string BuildId,
    string BatchId, string Sha256, DateTimeOffset ReceivedUtc, LogRecord[] Logs);

public sealed record BuildInfo(string ProjectId, string Version, string BuildId,
    string GitCommitSha, string FileName, long SizeBytes, string Sha256,
    DateTimeOffset UploadedUtc, string Channel = "prod");

public sealed class AutoBuildOptions
{
    public bool Enabled { get; set; } = true;
    public string ProjectId { get; set; } = "vanishing-mansion-epic-jungle";
    public string RepoPath { get; set; } = "~/unity/vanishing-mansion-epic-jungle";
    public string RemoteName { get; set; } = "origin";
    public string Branch { get; set; } = "master";
    public string DevelopBranch { get; set; } = "develop";
    public string TagPrefix { get; set; } = "";
    public int PollIntervalSeconds { get; set; } = 120;
    public string UnityEditorPath { get; set; } = "";
    public string BuildTarget { get; set; } = "Win64";
    public string SteamAppId { get; set; } = "5894010";

    public string ResolveRepoPath()
    {
        if (RepoPath.StartsWith("~/", StringComparison.Ordinal) || RepoPath.StartsWith("~\\", StringComparison.Ordinal))
            return Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), RepoPath[2..]));
        return Path.GetFullPath(RepoPath);
    }
}

public sealed record AutoBuildRun(
    string Tag,
    string CommitSha,
    string Status,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    string? BuildId,
    string? Error,
    string Channel = "prod");

public sealed record AutoBuildStatus(
    bool Enabled,
    string State,
    string ProjectId,
    string RepoPath,
    string Branch,
    string DevelopBranch,
    string TagPrefix,
    int PollIntervalSeconds,
    DateTimeOffset? LastCheckedUtc,
    string? LatestRemoteTag,
    string? LatestRemoteCommit,
    string? ActiveStep,
    string? LastError,
    AutoBuildRun[] RecentRuns);

public sealed record DevelopCommit(
    string Sha,
    string ShortSha,
    string Message,
    string AuthorName,
    string AuthorEmail,
    string? AuthorAvatarUrl,
    DateTimeOffset AuthoredUtc);

public sealed record DevelopBuildRequest(string CommitSha);

public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public static partial class Contract
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true
    };

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    public static string Id(string? value, string name)
    {
        if (value is null || !IdentifierPattern().IsMatch(value))
            throw new ApiException(400, "invalid_identifier", $"{name} must be 1-128 ASCII letters, digits, '.', '_' or '-', starting with a letter or digit.");
        return value;
    }

    public static string Text(string? value, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
            throw new ApiException(400, "invalid_field", $"{name} must be nonempty and at most {maxLength} characters.");
        return value;
    }

    public static void Validate(LogRecord log, string project, string build)
    {
        if (log.SchemaVersion != 1 || log.TimestampUtc == default || log.TimestampUtc.Offset != TimeSpan.Zero || log.Seq < 0)
            throw new ApiException(400, "invalid_log", "schema_version must be 1, timestamp_utc must be a nonzero UTC timestamp, and seq must be nonnegative.");
        if (log.ProjectId != project || log.BuildId != build)
            throw new ApiException(400, "header_mismatch", "Log project_id and build_id must match the batch headers.");
        Id(log.SessionId, "session_id");
        Id(log.ClientId, "client_id");
        Text(log.Version, "version", 256);
        Text(log.Kind, "kind", 128);
        if (log.Kind is not ("log" or "event" or "metric"))
            throw new ApiException(400, "invalid_log", "kind must be log, event or metric.");
        Text(log.Level, "level", 128);
        Text(log.Category, "category", 256);
        if (log.Message is null)
            throw new ApiException(400, "invalid_log", "message cannot be null.");
    }

    public static bool IsLan(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
              (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 169 && bytes[1] == 254)
            : address.IsIPv6LinkLocal || (bytes[0] & 0xfe) == 0xfc;
    }

    public static bool IsLoopback(IPAddress? address) => address is not null &&
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
}
