# Unity Collector

File-backed ASP.NET Core Minimal API MVP for the telemetry SDK and a localhost dashboard backend. Requires the .NET 10 SDK to build; no NuGet dependencies beyond the shared ASP.NET Core framework. No LogKit code is used.

## Run

From `unity-collector`:

```powershell
dotnet build
dotnet run --no-build
```

Default listener: `http://0.0.0.0:8080`. Use `http://127.0.0.1:8080/health` locally. Override binding with `ASPNETCORE_URLS` or `--urls`. The default is IPv4; configure an IPv6 listener explicitly if needed. Relative data paths resolve from the process working directory. Run the smoke suite with:

```powershell
dotnet run --project tests/Smoke.csproj
# Optionally exercise the production port (must be free):
dotnet run --project tests/Smoke.csproj -- 8080
```

The dependency-free suite starts and kills its own server, uses isolated temporary storage, checks HTTP success/error paths, concurrent retries, a process restart, and the peer-address policy. When a private IPv4 interface exists it also checks ingestion and management through that interface. It deletes only its own temporary data and leaves no server running.

## Network Boundary

Only `POST /api/v1/logs/batches` accepts LAN peers, restricted to the configured `Collector:AllowedCidr` IPv4 /24 (default `192.168.1.0/24`) plus loopback. IPv4-mapped IPv6 addresses are normalized. Other subnets, including other private networks and IPv6 LAN addresses, receive 403. Every other route, including `/health`, requires a loopback peer and a `localhost`, `127.0.0.1` or `[::1]` Host header. `AllowedCidr` must be a canonical private or link-local IPv4 /24; wider, public, or malformed ranges prevent startup.

Binding and authorization are separate: `--urls http://0.0.0.0:8080 --Collector:AllowedCidr 10.20.30.0/24` listens on all IPv4 interfaces but allows ingestion only from that subnet or loopback. Match the firewall rule to this CIDR. All authorized requests, including health and management, share a per-socket-IP fixed-window rate limit; excess requests receive 429 `rate_limited` and `Retry-After: 60`. The window resets after one minute and counters reset on process restart. This is separate from the active-request capacity limit.

Peer checks use the socket address, never `X-Forwarded-For`. Do not place an untrusted/public reverse proxy in front of the collector: a localhost proxy becomes a trusted peer. This is a trusted-LAN MVP, not authentication or encryption. Restrict the listener using the host firewall and do not port-forward it to the Internet. Other local processes can manage the collector.

Requests with `Origin` or `Sec-Fetch-Site` are rejected. There is deliberately no CORS support. The dashboard must use its localhost server-side backend to call this API; do not forward browser-origin headers. Browser-side direct fetches are unsupported. Localhost management also checks Host to resist DNS rebinding.

## Configuration

Settings are under `Collector` in `appsettings.json`, overrideable with environment variables such as `Collector__DataDirectory` or command-line `--Collector:MaxBatchBytes 1048576`.

| Setting | Default | Meaning |
| --- | ---: | --- |
| `DataDirectory` | `data` | Private local store, outside any web root |
| `MaxBatchBytes` | 4194304 | Both compressed wire and expanded UTF-8 payload byte caps |
| `MaxBatchRecords` | 10000 | Records accepted in one batch |
| `MaxBuildBytes` | 536870912 | Uploaded artifact byte cap |
| `MaxQueryRecords` | 1000 | Maximum logs page size |
| `MaxConcurrentRequests` | 8 | Active requests; excess receives 429, no unbounded request queue |
| `AllowedCidr` | `192.168.1.0/24` | Authorized ingestion subnet, independent of listener binding; loopback remains allowed |
| `RequestsPerMinutePerIp` | 120 | Fixed one-minute request window per normalized socket IP; no queue |
| `MaxStorageBytes` | 10737418240 | Combined log, artifact, and manifest file-byte quota, including existing legacy data |

Kestrel caps request bodies at `max(MaxBatchBytes, MaxBuildBytes + 65536)`. Multipart parsing also limits body-part length, field count, field size and header length. ASP.NET Core can spool multipart input to its temporary directory; provision free space there as well as in `DataDirectory`. Config values are checked at startup. Batch storage and parsing are memory-bounded per accepted request, but queries scan stored files and full session exports sort in memory. There is no automatic retention, indexing, or unlimited-scale query guarantee. Use this for small local datasets and monitor disk space.

The quota counts actual file lengths, not filesystem allocation overhead. Writes and quota checks are serialized; staged artifact bytes plus committed bytes cannot exceed the quota, and manifests count too. The empty lock file, directory overhead, and framework multipart temporary files outside the store are excluded. A full store returns 507 `storage_quota_exceeded` without committing partial data. Exact batch/build retries remain successful at the cap. Existing data is counted at startup; lowering the cap below current usage blocks new writes, not reads or exact retries. There are no automatic deletions; stop the collector before operator cleanup, then restart to recount. Do not modify the store while running.

## Log Contract

`POST /api/v1/logs/batches` requires four single-value headers:

```text
X-Project-Id: demo
X-Build-Id: build-1
X-Session-Id: session-1
X-Batch-Id: batch-1
Content-Type: application/x-ndjson
```

`application/ndjson` is also accepted. Optional `Content-Encoding: gzip` accepts one complete gzip member, with checksum/footer validation and an expansion cap. Uncompressed requests may omit encoding or use `identity`.

Each UTF-8 line is a JSON object. A final newline is optional; blank lines, a BOM, invalid UTF-8, empty batches, missing required fields and null nonnullable values are rejected. The 13 core fields below must be present. `event_name`, `stack_trace` and `data_json` may be omitted and default to null; `scene` is required but may be null. Unknown JSON properties are ignored for forward-compatible producers.

```json
{"schema_version":1,"timestamp_utc":"2026-10-23T12:00:00Z","project_id":"demo","version":"1.0","build_id":"build-1","client_id":"client-1","session_id":"session-1","seq":1,"kind":"log","level":"info","category":"game","scene":"main","event_name":null,"message":"hello","stack_trace":null,"data_json":{"score":42}}
```

`schema_version` is the integer 1. `timestamp_utc` is an ISO 8601 timestamp with explicit `Z` or `+00:00`; outputs can use `+00:00`. `seq` is a nonnegative signed 64-bit integer. IDs are case-sensitive, 1-128 ASCII characters matching `[A-Za-z0-9][A-Za-z0-9._-]{0,127}`. `project_id`, `build_id` and `session_id` must equal the headers. `version`, `category` are nonblank strings up to 256 characters; `kind` is `log`, `event` or `metric`; `level` is a nonblank string up to 128 characters. `message` can be empty, but not null. Other field sizes are bounded by the batch byte cap. `data_json` is normally a JSON-encoded string from the SDK; the collector also accepts legacy JSON values and preserves them without interpreting them.

The batch is validated entirely before publishing anything. All records in a batch must have the same version (`mixed_versions` otherwise), so one batch has one atomic JSONL destination. A repeated `(client_id, seq)` inside a batch is rejected. Across different batch IDs records are not deduplicated; SDK retries must retain the original batch ID and payload bytes.

New batch response: HTTP 201. Exact retry: HTTP 200.

```json
{"batch_id":"batch-1","accepted":1,"duplicate":false,"sha256":"<64 lowercase hexadecimal characters>"}
```

`batch_id` is unique within `project_id`. Its SHA-256 covers the exact decompressed bytes, including whitespace and final newlines. A retry with different bytes, build header or session header returns 409 `batch_conflict`. Recompressing the same bytes is safe; reserializing them may conflict. Batch identity and retry behavior survive restart. A build need not be uploaded before receiving its logs.

Example with an existing `batch.ndjson` file:

```powershell
curl.exe -X POST http://127.0.0.1:8080/api/v1/logs/batches -H "Content-Type: application/x-ndjson" -H "X-Project-Id: demo" -H "X-Build-Id: build-1" -H "X-Session-Id: session-1" -H "X-Batch-Id: batch-1" --data-binary "@batch.ndjson"
```

## Management API

All paths below are prefixed with `/api/v1`. All responses are snake_case JSON except successful artifact download and NDJSON export. Errors have shape `{"error":"machine_code","message":"description"}`. Validation errors use 400, network denials 403, missing resources 404, conflicts 409, limits 413, unsupported media/encoding 415, overload/rate limits 429, exhausted storage quota 507, and storage failures 500. Multipart limits are 413. Oversized HTTP/1 requests close their connection; clients should reconnect and retry appropriately. Protocol-level malformed requests rejected by Kestrel before application middleware may not have JSON bodies.

| Method and path | Query/input | Response |
| --- | --- | --- |
| `GET /projects` | none | `{"projects":[{"project_id":"demo"}]}` from both builds and logs |
| `GET /builds` | optional `project_id` | `{"builds":[Build]}`, newest upload first |
| `GET /builds/{id}` | required `project_id` | `Build` or 404 |
| `POST /builds` | multipart, see below | `{"build":Build,"duplicate":false}`, 201 or 200 on retry |
| `GET /builds/{id}/download` | required `project_id` | attachment, `application/octet-stream`, supports ranges |
| `GET /sessions` | required `project_id`, optional `build_id` | `{"sessions":[Session]}`, latest event first |
| `GET /sessions/{id}/logs` | required `project_id`, optional `build_id`, record filters below, `offset`, `limit` | `{"logs":[Log],"total":1,"offset":0,"limit":100}` |
| `GET /sessions/{id}/export` | required `project_id`, optional `build_id`, same record filters | filtered NDJSON attachment, no pagination |

The health route is `GET /health`, returning `{"status":"ok","schema_version":1}`. It is a liveness check, not a continuous disk integrity probe.

Logs default to `offset=0`, `limit=min(100, MaxQueryRecords)`. Limit must be positive and no larger than `MaxQueryRecords`. Ordering is timestamp, client ID (ordinal), then sequence. A session not present under the requested project/build filter returns 404 for logs/export; session lists return an empty array. Sessions are project-scoped; their summary aggregates build/client IDs across matching batches. Unknown builds may still have sessions.

Record filters are ANDed and applied before pagination and `total` calculation. `levels=warning,error` (or repeated `level=warning&level=error`) matches any listed level, case-insensitively. `version`, `client_id`, `kind`, `category`, `scene`, and `event_name` match exactly and case-sensitively. `search` matches a case-insensitive substring of message or stack trace. `from_utc` and `to_utc` are inclusive ISO timestamps with explicit `Z` or `+00:00`; URL-encode a literal `+`. Invalid or reversed time ranges return 400. An existing session with no matching records returns an empty page/export, not 404. Session summaries are not affected by these record filters.

Example: `/api/v1/sessions/session-1/logs?project_id=demo&levels=error,exception&kind=event&event_name=boss&from_utc=2026-10-23T12:00:00Z&limit=50`.

`Session` shape:

```json
{"session_id":"session-1","project_id":"demo","build_ids":["build-1"],"client_ids":["client-1"],"first_timestamp_utc":"2026-10-23T12:00:00+00:00","last_timestamp_utc":"2026-10-23T12:00:00+00:00","log_count":1,"error_count":0}
```

`POST /builds` requires exactly one artifact part named `file` and the single-valued text fields `project_id`, `version`, `build_id`, `git_commit_sha`. Commit SHA is a nonblank opaque string up to 128 characters; version is nonblank up to 256. Empty artifacts are rejected. Filename directory components are stripped; filenames are never used as storage paths. File contents are opaque (the collector does not unzip or execute them).

```powershell
curl.exe -X POST http://127.0.0.1:8080/api/v1/builds -F project_id=demo -F version=1.0 -F build_id=build-1 -F git_commit_sha=abcdef -F "file=@game.zip"
```

`Build` shape:

```json
{"project_id":"demo","version":"1.0","build_id":"build-1","git_commit_sha":"abcdef","file_name":"game.zip","size_bytes":8,"sha256":"<64 lowercase hexadecimal characters>","uploaded_utc":"2026-10-23T12:00:00+00:00"}
```

Build IDs are project-scoped. Retry requires identical artifact SHA-256, version, commit and sanitized filename; otherwise 409 `build_conflict`. Upload timestamps remain those of the first commit. List/detail/download share this metadata and cannot cross project boundaries accidentally.

## Persistence and Operations

New data uses the following layout (ordinary lowercase IDs and versions remain readable):

```text
data/logs/{project}/{version}/{build}/{session}/{batch}.jsonl
data/builds/{project}/{version}/{build}/manifest.json
data/builds/{project}/{version}/{build}/build.zip
```

Every path segment is encoded, never used as an unchecked path: unsafe UTF-8 bytes and reserved Windows names are escaped, uppercase ASCII identifiers use a reversible lowercase-plus-case-mask representation, and long opaque version segments use a SHA-256 key. This preserves case-sensitive identity on case-insensitive filesystems, avoids traversal/device names, and bounds segment length. Original values remain in the records/manifests. Artifact upload names only affect download metadata; uploaded bytes remain opaque despite the fixed `build.zip` storage name.

The collector takes a lifetime-exclusive `collector.lock`; a second instance using the same store fails at startup. Only the owning collector may modify this private directory; do not place symlinks/reparse points inside it or share it across hosts.

Batches are immutable JSONL files containing the exact decompressed request bytes, not JSON envelopes. A complete validated payload is written under `staging`, flushed with `Flush(true)`, closed, and atomically renamed to its final log path. Batch ID is recovered from the reversible filename, headers from the records, and the byte digest from the JSONL file, so no separate idempotency sidecar can get out of sync. Artifacts and manifests are both flushed before atomically renaming their staged directory into `builds`. Readers see either the complete committed object or nothing. Publication/conflict checks are serialized; a success response is sent only after publication. Stale staging entries from an interrupted process are discarded after acquiring the exclusive store lock. A killed-process/restart smoke test verifies committed logs, build artifacts, and retry identity survive.

Existing flat `batches/{hashed-key}.json` envelopes and `builds/{hashed-key}/metadata.json` plus `artifact` remain readable and participate in project-scoped retry/conflict checks and quota accounting. They are not rewritten automatically; all new writes use the layout above. Queries and retry checks scan files, so ingestion cost grows with stored project history.

Use a local journaling filesystem on a reliable disk. File flushes request durable data, but hardware controllers and filesystem directory-rename behavior still govern sudden power-loss guarantees; network filesystems are unsupported. This MVP does not claim database-grade power-loss transactions, cross-request snapshots, or tamper protection. Back up while stopped for a consistent snapshot. There are no delete/update endpoints or background migrations.

Protect storage using OS permissions, monitor free disk space, and do not commit captured telemetry or artifacts. The default `data/` and generated build files are ignored. If storage is corrupt or unavailable, requests fail rather than silently dropping records. Request logs intentionally do not include telemetry payloads.
