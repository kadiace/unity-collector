using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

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
                options.DevelopBranch,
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

    public bool TriggerDevelopBuild(string commitSha)
    {
        if (string.IsNullOrWhiteSpace(commitSha) || !Regex.IsMatch(commitSha.Trim(), "^[0-9a-fA-F]{7,40}$"))
            throw new ApiException(400, "invalid_commit_sha", "commit_sha must be a 7-40 character hexadecimal Git commit hash.");
        if (syncLock.CurrentCount == 0) return false;
        var trimmed = commitSha.Trim();
        _ = Task.Run(() => RunDevelopBuildAsync(trimmed, CancellationToken.None));
        return true;
    }

    public async Task<DevelopCommit[]> GetDevelopCommitsAsync(int limit, bool refresh, CancellationToken cancellation)
    {
        var repoPath = options.ResolveRepoPath();
        if (!Directory.Exists(repoPath))
            throw new ApiException(404, "repo_not_found", $"Repository path not found: {repoPath}");

        var remoteRef = $"{options.RemoteName}/{options.DevelopBranch}";
        if (refresh)
        {
            await RunProcessAsync("git", ["fetch", options.RemoteName, options.DevelopBranch, "--prune"], repoPath, cancellation);
        }
        else
        {
            try
            {
                await RunProcessAsync("git", ["rev-parse", "--verify", remoteRef], repoPath, cancellation);
            }
            catch
            {
                await RunProcessAsync("git", ["fetch", options.RemoteName, options.DevelopBranch, "--prune"], repoPath, cancellation);
            }
        }

        var clampedLimit = Math.Clamp(limit, 1, 100);
        var output = await RunProcessAsync(
            "git",
            ["log", remoteRef, "-n", clampedLimit.ToString(), "--format=%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%s"],
            repoPath,
            cancellation);

        var commits = new List<DevelopCommit>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\x1f');
            if (parts.Length < 6) continue;
            var sha = parts[0].Trim();
            var shortSha = parts[1].Trim();
            var authorName = parts[2].Trim();
            var authorEmail = parts[3].Trim();
            var authoredRaw = parts[4].Trim();
            var message = parts[5].Trim();
            if (!DateTimeOffset.TryParse(authoredRaw, out var authoredUtc))
                authoredUtc = DateTimeOffset.UtcNow;

            commits.Add(new DevelopCommit(
                sha,
                shortSha,
                message,
                authorName,
                authorEmail,
                ResolveAvatarUrl(authorName, authorEmail),
                authoredUtc.ToUniversalTime()));
        }

        return [.. commits];
    }

    private static string? ResolveAvatarUrl(string authorName, string authorEmail)
    {
        if (!string.IsNullOrWhiteSpace(authorEmail))
        {
            var noreplyMatch = Regex.Match(authorEmail, @"^(?:(?<id>\d+)\+)?(?<login>[^@]+)@users\.noreply\.github\.com$", RegexOptions.IgnoreCase);
            if (noreplyMatch.Success)
            {
                if (noreplyMatch.Groups["id"].Success)
                    return $"https://avatars.githubusercontent.com/u/{noreplyMatch.Groups["id"].Value}?s=64";
                return $"https://github.com/{Uri.EscapeDataString(noreplyMatch.Groups["login"].Value)}.png?size=64";
            }
        }

        if (!string.IsNullOrWhiteSpace(authorName) && Regex.IsMatch(authorName, @"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$"))
            return $"https://github.com/{Uri.EscapeDataString(authorName)}.png?size=64";

        return null;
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
            var tagPrefix = options.TagPrefix ?? "";
            var tagPattern = string.IsNullOrEmpty(tagPrefix) ? "*" : $"{tagPrefix}*";
            var tagOutput = await RunProcessAsync(
                "git",
                ["tag", "--merged", remoteRef, "--list", tagPattern, "--sort=-v:refname"],
                repoPath,
                cancellation);

            var versionRegex = new Regex($"^{Regex.Escape(tagPrefix)}(\\d+)\\.(\\d+)\\.(\\d+)$", RegexOptions.CultureInvariant);
            var latestTag = tagOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => (Tag: t, Match: versionRegex.Match(t)))
                .Where(x => x.Match.Success)
                .OrderByDescending(x => int.Parse(x.Match.Groups[1].Value))
                .ThenByDescending(x => int.Parse(x.Match.Groups[2].Value))
                .ThenByDescending(x => int.Parse(x.Match.Groups[3].Value))
                .Select(x => x.Tag)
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

            await ExecuteBuildAsync(repoPath, latestTag, commitSha, isDevelopment: false, cancellation);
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

    private async Task RunDevelopBuildAsync(string commitSha, CancellationToken cancellation)
    {
        if (!await syncLock.WaitAsync(0, cancellation)) return;
        try
        {
            SetState("checking", $"Fetching {options.DevelopBranch} branch...", null);
            var repoPath = options.ResolveRepoPath();
            if (!Directory.Exists(repoPath))
            {
                SetState("error", null, $"Repository path not found: {repoPath}");
                return;
            }

            await RunProcessAsync("git", ["fetch", options.RemoteName, options.DevelopBranch, "--prune"], repoPath, cancellation);
            var fullSha = (await RunProcessAsync("git", ["rev-parse", "--verify", $"{commitSha}^{{commit}}"], repoPath, cancellation)).Trim();
            var shortSha = fullSha.Length >= 8 ? fullSha[..8] : fullSha;
            var versionTag = $"dev-{shortSha}";

            await ExecuteBuildAsync(repoPath, versionTag, fullSha, isDevelopment: true, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetState("idle", null, null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Development build failed for commit {CommitSha}.", commitSha);
            SetState("error", null, ex.Message);
        }
        finally
        {
            syncLock.Release();
        }
    }

    private async Task ExecuteBuildAsync(string repoPath, string tag, string commitSha, bool isDevelopment, CancellationToken cancellation)
    {
        var channel = isDevelopment ? "dev" : "prod";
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

        var run = new AutoBuildRun(tag, commitSha, "building", started, null, buildId, null, channel);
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

            if (isDevelopment)
            {
                WriteDevelopmentBuildScript(worktreeDir);
                SetState("building", $"Building {tag} (Development Build) with Unity ({options.BuildTarget})...", null);
                await RunProcessAsync(
                    unityExe,
                    [
                        "-batchmode",
                        "-quit",
                        "-nographics",
                        "-projectPath", worktreeDir,
                        "-executeMethod", "__UnityCollectorDevBuild.Build",
                        "-collectorBuildOutput", exePath,
                        "-logFile", logFile
                    ],
                    worktreeDir,
                    cancellation);
            }
            else
            {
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
            }

            if (!File.Exists(exePath))
                throw new InvalidOperationException($"Unity build finished but output executable was not found at {exePath}.");

            if (!string.IsNullOrWhiteSpace(options.SteamAppId))
            {
                var steamAppIdPath = Path.Combine(buildOutputDir, "steam_appid.txt");
                await File.WriteAllTextAsync(steamAppIdPath, options.SteamAppId.Trim(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellation);
            }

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
                DateTimeOffset.UtcNow,
                channel);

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

    private static void WriteDevelopmentBuildScript(string projectPath)
    {
        var editorDir = Path.Combine(projectPath, "Assets", "Editor");
        Directory.CreateDirectory(editorDir);
        var scriptPath = Path.Combine(editorDir, "__UnityCollectorDevBuild.cs");
        const string source = """
using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;

public static class __UnityCollectorDevBuild
{
    public static void Build()
    {
        var args = Environment.GetCommandLineArgs();
        var outIdx = Array.IndexOf(args, "-collectorBuildOutput");
        if (outIdx < 0 || outIdx + 1 >= args.Length)
            throw new InvalidOperationException("Missing -collectorBuildOutput argument.");

        var outputPath = args[outIdx + 1];
        var scenes = EditorBuildSettings.scenes
            .Where(s => s.enabled)
            .Select(s => s.path)
            .ToArray();

        var buildOptions = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = outputPath,
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.Development | BuildOptions.AllowDebugging
        };

        var report = BuildPipeline.BuildPlayer(buildOptions);
        if (report.summary.result != BuildResult.Succeeded)
            throw new Exception($"Development build failed: {report.summary.result} ({report.summary.totalErrors} errors)");
    }
}
""";
        File.WriteAllText(scriptPath, source);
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
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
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
