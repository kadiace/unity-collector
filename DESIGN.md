# Unity Collector 설계 문서

## 1. 개요

`unity-collector`는 외부 데이터베이스나 서드파티 패키지 없이 파일시스템 기반으로 동작하는 **ASP.NET Core Minimal API** 백엔드 서버입니다.

1. **텔레메트리 수집 (LAN / Loopback)**: Unity 클라이언트(`unity-telemetry-sdk`)가 전송하는 NDJSON(선택적 Gzip 압축) 로그 배치를 검증하고 멱등적으로 디스크에 저장합니다.
2. **빌드 아티팩트 관리 및 로그 조회 (Loopback 전용)**: 로컬 대시보드(`unity-dashboard`)를 위해 빌드 ZIP 업로드/다운로드, 프로젝트·세션 목록 집계, 로그 필터링 조회 및 NDJSON 내보내기 API를 제공합니다.

---

## 2. 기술 스택 및 의존성

- **런타임 / 프레임워크**: `.NET 10` (`net10.0`), ASP.NET Core Minimal API (`Microsoft.NET.Sdk.Web`)
- **의존성**: 서드파티 NuGet 패키지 **0개** (`.NET 10` BCL 및 ASP.NET Core 공유 프레임워크만 사용: `System.Text.Json`, `System.IO.Compression`, `System.Security.Cryptography`, `Microsoft.AspNetCore.RateLimiting`)
- **컴파일 옵션**: `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`

---

## 3. 디렉터리 및 모듈 구조

```text
unity-collector/
├── Collector.csproj          # 메인 웹 앱 프로젝트 (tests/** 제외)
├── appsettings.json          # 기본 Collector 설정 및 로깅 레벨
├── Program.cs                # 앱 부트스트랩, Kestrel/Form/RateLimit 설정, 미들웨어, 모든 HTTP 라우트 및 세션 집계
├── Models.cs                 # CollectorOptions, LogRecord, UtcTimestampConverter, Batch, BuildInfo, ApiException, Contract
├── FileStore.cs              # 파일시스템 저장소(IDisposable): 배타적 락, 쿼터, 경로 안전 인코딩, 원자적 쓰기, 듀얼 레이아웃 읽기
├── README.md                 # 운영 및 API 계약 문서
└── tests/
    ├── Smoke.csproj          # 의존성 없는 E2E 스모크 테스트 프로젝트
    └── Program.cs            # Collector.dll을 임시 저장소로 실행해 HTTP 계약·동시성·재시작 내구성·쿼터·CIDR·레이트리밋 검증
```

---

## 4. 핵심 기능 및 API 엔드포인트

모든 JSON 응답은 `snake_case`를 사용하며, 오류는 일관되게 `{"error":"<code>","message":"<description>"}` 형식으로 반환합니다.

### 4.1 헬스체크 (Loopback 전용)
- `GET /health` -> `200` `{"status":"ok","schema_version":1}`

### 4.2 텔레메트리 수집 (LAN `AllowedCidr` 또는 Loopback)
- `POST /api/v1/logs/batches`
  - **필수 단일 헤더**: `X-Project-Id`, `X-Build-Id`, `X-Session-Id`, `X-Batch-Id`
  - **Content-Type**: `application/x-ndjson` 또는 `application/ndjson` (그 외 `415`)
  - **Content-Encoding**: 없음, `identity`, `gzip` (그 외 `415`)
  - **응답**: 신규 `201 Created`, 동일 내용 재시도 `200 OK`, 동일 `project_id`+`batch_id`에 다른 SHA-256 또는 헤더 충돌 시 `409 batch_conflict`
  - **본문**: `{"batch_id":"...","accepted":<count>,"duplicate":<bool>,"sha256":"<64-hex>"}`

### 4.3 관리 및 조회 API (Loopback + `localhost`/`127.0.0.1`/`[::1]` Host 헤더 전용)
- `GET /api/v1/projects`: 저장된 모든 배치와 빌드에서 고유 `project_id` 목록 반환
- `POST /api/v1/builds`: `multipart/form-data` 업로드 (`project_id`, `build_id`, `version`, `git_commit_sha`, 단일 `file` 파트). 신규 `201` / 멱등 재시도 `200` / 충돌 `409 build_conflict`
- `GET /api/v1/builds?project_id=...`: `UploadedUtc` 내림차순 빌드 목록
- `GET /api/v1/builds/{id}?project_id=...`: 단일 빌드 메타데이터 조회 (`404 build_not_found`)
- `GET /api/v1/builds/{id}/download?project_id=...`: Range 요청을 지원하는 바이너리 스트리밍 다운로드
- `GET /api/v1/sessions?project_id=...&build_id=...`: 세션별 `SessionSummary` 집계 (`LastTimestampUtc` 내림차순)
- `GET /api/v1/sessions/{id}/logs`: 페이지네이션(`offset`, `limit`) 및 AND 조건 필터(`levels`/`level`, `version`, `client_id`, `kind`, `category`, `scene`, `event_name`, `search`, `from_utc`, `to_utc`) 지원. `(TimestampUtc, ClientId, Seq)` 순 정렬
- `GET /api/v1/sessions/{id}/export`: `/logs`와 동일한 필터로 페이지네이션 없이 `application/x-ndjson` 첨부 파일 스트리밍

---

## 5. 내부 아키텍처 및 데이터 흐름

```mermaid
flowchart TD
    Req["HTTP Request"]
    Net["Outer Middleware<br/>Network Boundary + Anti-CORS + Concurrency Cap"]
    RL["Fixed-Window Rate Limiter<br/>(Per Socket IP, Queue=0)"]
    Ingest["POST /api/v1/logs/batches<br/>Bounded Read -> Gzip -> Strict UTF-8 -> NDJSON Parse"]
    BuildUp["POST /api/v1/builds<br/>Multipart -> Incremental SHA-256 -> Quota Check"]
    Query["GET /projects, /builds, /sessions, /logs, /export<br/>Disk Scan & In-Memory Filter/Aggregate"]
    Lock["FileStore.writer<br/>SemaphoreSlim(1,1)"]
    Staging["staging/ Atomic Write + Flush(true)"]
    Store["Hierarchical Disk Store<br/>logs/ & builds/"]

    Req --> Net --> RL
    RL --> Ingest --> Lock --> Staging --> Store
    RL --> BuildUp --> Lock
    RL --> Query --> Store
```

### 5.1 미들웨어 파이프라인 (`Program.cs`)
1. **네트워크 경계 & 보안**: 소켓 `RemoteIpAddress`를 직접 검사하며(`X-Forwarded-For` 무시), 수집 엔드포인트는 Loopback 또는 IPv4 `/24` `AllowedCidr`만 허용합니다. 관리 API는 Loopback + 허용된 `Host` 헤더만 허용해 DNS Rebinding을 차단합니다.
2. **브라우저 직접 접근 차단**: `Origin` 또는 `Sec-Fetch-Site` 헤더가 존재하면 `403 browser_request_denied`로 거부합니다(CORS 미지원, 로컬 대시보드 프록시를 통해서만 접근).
3. **동시성 제한 & 레이트 리밋**: `SemaphoreSlim(MaxConcurrentRequests)`로 큐잉 없이 즉시 `429 busy`를 반환하고, IP당 분당 고정 윈도우 레이트 리미터로 초과 시 `429 rate_limited` (`Retry-After: 60`)를 반환합니다.

### 5.2 배치 수집 파이프라인 (`FileStore.SaveBatch`)
1. `ReadBounded`로 와이어 크기 및 Gzip 압축 해제 크기 모두 `MaxBatchBytes` 이하로 제한하고, `ValidateGzip`으로 단일 멤버·CRC32·ISIZE를 검증합니다.
2. BOM과 잘못된 시퀀스를 거부하는 엄격한 UTF-8 디코딩 후, 줄 단위 NDJSON 파싱, `Contract.Validate`, 배치 내 `(ClientId, Seq)` 중복 검사, 단일 `Version` 검증을 수행합니다.
3. 압축 해제된 원문 바이트의 SHA-256을 계산하고 `FileStore.writer` 락 아래에서 기존 배치와 비교(멱등 재시도/충돌 판별), 쿼터 확인(`507`), `staging/{guid}.jsonl` 쓰기·플러시 후 최종 경로로 원자적 `File.Move`를 수행합니다.

---

## 6. 데이터 모델 및 파일시스템 저장 스키마

### 6.1 주요 모델 (`Models.cs`)
- **`LogRecord`**: `schema_version(1)`, `timestamp_utc`(명시적 `Z` 또는 `+00:00` 필수), `project_id`, `version`, `build_id`, `client_id`, `session_id`, `seq(>=0)`, `kind`, `level`, `category`, `scene`, `message`, 선택 필드(`event_name`, `stack_trace`, `data_json`)
- **`BuildInfo`**: `project_id`, `version`, `build_id`, `git_commit_sha`, `file_name`, `size_bytes`, `sha256`, `uploaded_utc`
- **`SessionSummary`**: `session_id`, `project_id`, `build_ids`, `client_ids`, `first_timestamp_utc`, `last_timestamp_utc`, `log_count`, `error_count`(`error`/`fatal` 집계)

### 6.2 디스크 레이아웃 (`FileStore.cs`)
루트 디렉터리(`Collector:DataDirectory`, 기본 `data/`):
- `collector.lock`: 프로세스 수명 동안 유지되는 배타적 락(`FileShare.None`)
- `staging/`: 임시 쓰기 영역 (시작 시 자동 정리)
- **계층형 레이아웃 (현재)**:
  - `logs/{project}/{version}/{build}/{session}/{batch}.jsonl`
  - `builds/{project}/{version}/{build}/manifest.json` 및 `build.zip`
- **레거시 플랫 레이아웃 (읽기 호환)**:
  - `batches/{sha256(project)}-{sha256(batchId)}.json`
  - `builds/{sha256(project)}-{sha256(buildId)}/metadata.json` 및 `artifact`
- **경로 안전 세그먼트 인코딩 (`Segment` / `DecodeIdentifier`)**: Windows/macOS의 대소문자 비구분 파일시스템에서 식별자 대소문자를 보존하기 위해 대문자 포함 ASCII는 `~{lowercase}~{hex_bitmask}`로 가역 인코딩하며, 예약 장치명(`CON`, `NUL` 등)과 특수 문자는 퍼센트 인코딩합니다.

---

## 7. 설정 및 실행

- **리스너**: 기본 `http://0.0.0.0:8080` (`ASPNETCORE_URLS` 또는 `--urls`로 재정의)
- **`appsettings.json` (`Collector` 섹션, `Collector__*` 환경 변수 재정의 가능)**:
  - `DataDirectory` (`"data"`), `AllowedCidr` (`"192.168.1.0/24"` — 사설/링크로컬 IPv4 `/24` 필수)
  - `MaxBatchBytes` (`4 MiB`), `MaxBatchRecords` (`10000`), `MaxBuildBytes` (`512 MiB`), `MaxQueryRecords` (`1000`)
  - `MaxConcurrentRequests` (`8`), `RequestsPerMinutePerIp` (`120`), `MaxStorageBytes` (`10 GiB`)
- **실행**: Dockerfile 없이 `dotnet build` / `dotnet run --no-build`로 직접 실행합니다.

---

## 8. 주요 설계 결정 및 제약 사항

- **인덱스/DB 없는 디스크 스캔**: 모든 조회·집계·멱등성 검사가 디스크의 JSONL/매니페스트를 순회하므로, 프로젝트 이력이 커질수록 조회 및 수집 지연이 선형으로 증가합니다.
- **별도 멱등성 사이드카 없음**: 파일명(`DecodeIdentifier`), 첫 레코드 헤더, 본문 SHA-256으로 멱등성을 판별해 사이드카 불일치 문제를 원천 제거했습니다.
- **단일 쓰기 직렬화**: `FileStore.writer`(`SemaphoreSlim(1, 1)`)로 모든 배치·빌드 쓰기를 직렬화해 쿼터와 충돌 검사의 정확성을 보장합니다.
- **Append-only 저장소**: 삭제/보존 정책 API가 없으며, 용량 정리는 서버 중지 후 수동 삭제 및 재시작으로 수행합니다.
- **신뢰된 LAN 보안 모델**: TLS, 인증 토큰, 리버스 프록시, CORS를 의도적으로 제외하고 호스트 방화벽 + `AllowedCidr` + Loopback 전용 관리 경계에 의존합니다.
