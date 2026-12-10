using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace UnityCollector;

public sealed class AutoBuildService(
    AutoBuildOptions options,
    FileStore store,
    ILogger<AutoBuildService> logger) : BackgroundService
{
    private readonly SemaphoreSlim syncLock = new(1, 1);
    private readonly Lock stateLock = new();
    private readonly List<AutoBuildRun> recentRuns = [];

    private string state = "idle";
    private DateTimeOffset? lastCheckedUtc;
    private string? latestRemoteTag;
    private string? latestRemoteCommit;
    private string? activeStep;
    private string? lastError;

    public AutoBuildStatus GetStatus()
    {
        lock (stateLock)
        {
            return new AutoBuildStatus(
                options.Enabled,
                state,
                options.ProjectId,
                options.ResolveRepoPath(),
                options.Branch,
                options.TagPrefix,
                options.PollIntervalSeconds,
                lastCheckedUtc,
                latestRemoteTag,
                latestRemoteCommit,
                activeStep,
                lastError,
                [.. recentRuns]);
        }
    }

    public bool TriggerSync(bool forceRebuild = false)
    {
        if (syncLock.CurrentCount == 0) return false;
        _ = Task.Run(() => RunSyncAsync(forceRebuild, CancellationToken.None));
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("AutoBuild is disabled.");
            return;
        }

        // Brief startup delay so Kestrel is ready first.
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunSyncAsync(false, stoppingToken);
            var delay = TimeSpan.FromSeconds(Math.Clamp(options.PollIntervalSeconds, 15, 86400));
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunSyncAsync(bool forceRebuild, CancellationToken cancellation)
    {
        if (!await syncLock.WaitAsync(0, cancellation)) return;
        try
        {
            SetState("checking", "Fetching remote tags...", null);
            var repoPath = options.ResolveRepoPath();
            if (!Directory.Exists(repoPath))
            {
                SetState("error", null, $"Repository path not found: {repoPath}");
                return;
            }

            await RunProcessAsync("git", ["fetch", options.RemoteName, "--tags", "--prune"], repoPath, cancellation);

            var remoteRef = $"{options.RemoteName}/{options.Branch}";
            var tagPattern = $"{options.TagPrefix}*";
            var tagOutput = await RunProcessAsync(
                "git",
                ["tag", "--merged", remoteRef, "--list", tagPattern, "--sort=-v:refname"],
                repoPath,
                cancellation);

            var latestTag = tagOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            lock (stateLock)
            {
                lastCheckedUtc = DateTimeOffset.UtcNow;
                latestRemoteTag = latestTag;
            }

            if (string.IsNullOrWhiteSpace(latestTag))
            {
                lock (stateLock) { latestRemoteCommit = null; }
                SetState("idle", null, null);
                return;
            }

            var commitSha = (await RunProcessAsync("git", ["rev-parse", $"{latestTag}^{{commit}}"], repoPath, cancellation)).Trim();
            lock (stateLock) { latestRemoteCommit = commitSha; }

            var existingBuilds = await store.Builds(options.ProjectId, cancellation);
            var alreadyBuilt = existingBuilds.Any(b =>
                string.Equals(b.Version, latestTag, StringComparison.Ordinal) &&
                string.Equals(b.GitCommitSha, commitSha, StringComparison.OrdinalIgnoreCase));

            if (alreadyBuilt && !forceRebuild)
            {
                SetState("idle", null, null);
                return;
            }

            await ExecuteBuildAsync(repoPath, latestTag, commitSha, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetState("idle", null, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "AutoBuild sync failed.");
            SetState("error", null, ex.Message);
        }
        finally
        {
            syncLock.Release();
        }
    }

    private async Task ExecuteBuildAsync(string repoPath, string tag, string commitSha, CancellationToken cancellation)
    {
        var started = DateTimeOffset.UtcNow;
        var shortSha = commitSha.Length >= 8 ? commitSha[..8] : commitSha;
        var sanitizedTag = new string(tag.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-').ToArray());
        var buildId = $"{sanitizedTag}-{shortSha}-{started:yyyyMMddHHmmss}";
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var scratchRoot = Path.Combine(Path.GetTempPath(), "uc-ab");
        var worktreeDir = Path.Combine(scratchRoot, $"wt-{shortId}");
        var buildOutputDir = Path.Combine(scratchRoot, $"out-{shortId}");
        var stagingZip = Path.Combine(scratchRoot, $"{buildId}.zip");
        var logFile = Path.Combine(store.DataRoot, "staging", $"unity-{buildId}.log");

        var run = new AutoBuildRun(tag, commitSha, "building", started, null, buildId, null);
        UpsertRun(run);

        try
        {
            SetState("building", $"Creating worktree for {tag} ({shortSha})...", null);
            Directory.CreateDirectory(scratchRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
            await RunProcessAsync("git", ["-c", "core.longpaths=true", "worktree", "add", "--detach", worktreeDir, commitSha], repoPath, cancellation);

            StampBundleVersion(worktreeDir, tag);

            var unityExe = ResolveUnityEditorPath(worktreeDir);
            if (unityExe is null || !File.Exists(unityExe))
                throw new InvalidOperationException($"Unity Editor executable not found. Configure AutoBuild:UnityEditorPath in appsettings.json.");

            Directory.CreateDirectory(buildOutputDir);
            var exePath = Path.Combine(buildOutputDir, "TheyTookNothing.exe");

            SetState("building", $"Building {tag} with Unity ({options.BuildTarget})...", null);
            await RunProcessAsync(
                unityExe,
                [
                    "-batchmode",
                    "-quit",
                    "-nographics",
                    "-projectPath", worktreeDir,
                    "-buildWindows64Player", exePath,
                    "-logFile", logFile
                ],
                worktreeDir,
                cancellation);

            if (!File.Exists(exePath))
                throw new InvalidOperationException($"Unity build finished but output executable was not found at {exePath}.");

            SetState("building", $"Compressing {tag} build artifact...", null);
            ZipFile.CreateFromDirectory(buildOutputDir, stagingZip, CompressionLevel.Optimal, includeBaseDirectory: false);

            var fileInfo = new FileInfo(stagingZip);
            string sha256;
            await using (var fs = File.OpenRead(stagingZip))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, cancellation));
            }

            var buildInfo = new BuildInfo(
                options.ProjectId,
                tag,
                buildId,
                commitSha,
                $"{options.ProjectId}-{sanitizedTag}-{shortSha}.zip",
                fileInfo.Length,
                sha256,
                DateTimeOffset.UtcNow);

            SetState("building", $"Registering {tag} in Collector...", null);
            await store.SaveBuildFromFileAsync(buildInfo, stagingZip, cancellation);

            UpsertRun(run with { Status = "succeeded", FinishedUtc = DateTimeOffset.UtcNow });
            SetState("idle", null, null);
            logger.LogInformation("AutoBuild succeeded for {Tag} ({BuildId})", tag, buildId);
        }
        catch (Exception ex)
        {
            UpsertRun(run with { Status = "failed", FinishedUtc = DateTimeOffset.UtcNow, Error = ex.Message });
            SetState("error", null, ex.Message);
            logger.LogError(ex, "AutoBuild failed for {Tag}", tag);
        }
        finally
        {
            try
            {
                if (Directory.Exists(worktreeDir))
                    await RunProcessAsync("git", ["-c", "core.longpaths=true", "worktree", "remove", "--force", worktreeDir], repoPath, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "git worktree remove failed for {Worktree}; falling back to direct delete + prune", worktreeDir);
                try
                {
                    if (Directory.Exists(worktreeDir))
                        Directory.Delete(worktreeDir, recursive: true);
                    await RunProcessAsync("git", ["worktree", "prune"], repoPath, CancellationToken.None);
                }
                catch (Exception fallbackEx)
                {
                    logger.LogWarning(fallbackEx, "Fallback cleanup failed for worktree {Worktree}", worktreeDir);
                }
            }

            try { if (Directory.Exists(buildOutputDir)) Directory.Delete(buildOutputDir, true); } catch { }
            try { if (File.Exists(stagingZip)) File.Delete(stagingZip); } catch { }
        }
    }

    private static void StampBundleVersion(string projectPath, string version)
    {
        var settingsPath = Path.Combine(projectPath, "ProjectSettings", "ProjectSettings.asset");
        if (!File.Exists(settingsPath)) return;
        var lines = File.ReadAllLines(settingsPath);
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("bundleVersion:", StringComparison.Ordinal))
            {
                var indent = lines[i][..lines[i].IndexOf("bundleVersion:", StringComparison.Ordinal)];
                lines[i] = $"{indent}bundleVersion: {version}";
                File.WriteAllLines(settingsPath, lines);
                return;
            }
        }
    }

    private string? ResolveUnityEditorPath(string projectPath)
    {
        if (!string.IsNullOrWhiteSpace(options.UnityEditorPath))
            return options.UnityEditorPath;

        var versionFile = Path.Combine(projectPath, "ProjectSettings", "ProjectVersion.txt");
        if (!File.Exists(versionFile)) return null;
        var versionLine = File.ReadLines(versionFile)
            .FirstOrDefault(line => line.StartsWith("m_EditorVersion:", StringComparison.Ordinal));
        if (versionLine is null) return null;
        var version = versionLine["m_EditorVersion:".Length..].Trim();
        var hubPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Unity", "Hub", "Editor", version, "Editor", "Unity.exe");
        return File.Exists(hubPath) ? hubPath : null;
    }

    private static async Task<string> RunProcessAsync(
        string fileName,
        string[] arguments,
        string workingDirectory,
        CancellationToken cancellation)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process: {fileName}");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellation);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellation);
        await process.WaitForExitAsync(cancellation);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException($"{fileName} exited with code {process.ExitCode}: {detail.Trim()}");
        }
        return stdout;
    }

    private void SetState(string nextState, string? step, string? error)
    {
        lock (stateLock)
        {
            state = nextState;
            activeStep = step;
            lastError = error;
        }
    }

    private void UpsertRun(AutoBuildRun run)
    {
        lock (stateLock)
        {
            var index = recentRuns.FindIndex(r => r.BuildId == run.BuildId);
            if (index >= 0) recentRuns[index] = run;
            else recentRuns.Insert(0, run);
            if (recentRuns.Count > 10) recentRuns.RemoveRange(10, recentRuns.Count - 10);
        }
    }
}
