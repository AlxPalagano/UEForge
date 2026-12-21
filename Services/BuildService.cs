using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UELauncher.Models;

namespace UELauncher.Services;

public enum LogSeverity
{
    Info,
    Progress,
    Warning,
    Error,
    Success
}

public sealed record BuildLogEntry(string Text, LogSeverity Severity);

public sealed class BuildService
{
    private static readonly Regex UbtStepRegex = new(@"^\s*\[(\d+)/(\d+)\]", RegexOptions.Compiled);
    private static readonly Regex MissingLibRegex = new(
        @"(?:cannot open input file\s+'([^']+\.lib)'|Library\s+'([^']+\.lib)'\s+was not resolvable to a file)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly object _errorLock = new();
    private readonly List<string> _capturedErrors = new();
    private readonly List<string> _missingLibPaths = new();
    private bool _liveCodingBlocked;

    private Process? _activeProcess;
    private CancellationTokenSource? _operationCts;
    private int _operationDepth;

    public bool IsBusy => Volatile.Read(ref _operationDepth) > 0 || _activeProcess is not null;

    public event Action<BuildLogEntry>? LogReceived;
    public event Action<double?, string>? ProgressChanged;

    private bool IsCancelled => _operationCts?.IsCancellationRequested == true;

    private IDisposable BeginOperationScope()
    {
        if (Interlocked.Increment(ref _operationDepth) == 1)
        {
            _operationCts?.Dispose();
            _operationCts = new CancellationTokenSource();
            ClearCapturedDiagnostics();
        }
        return new OperationScope(this);
    }

    private void EndOperationScope()
    {
        if (Interlocked.Decrement(ref _operationDepth) <= 0)
        {
            Volatile.Write(ref _operationDepth, 0);
            _operationCts?.Dispose();
            _operationCts = null;
        }
    }

    private sealed class OperationScope(BuildService owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner.EndOperationScope();
        }
    }

    private void ClearCapturedDiagnostics()
    {
        lock (_errorLock)
        {
            _capturedErrors.Clear();
            _missingLibPaths.Clear();
            _liveCodingBlocked = false;
        }
    }

    public void CancelActiveTask()
    {
        try
        {
            bool wasBusy = IsBusy;
            _operationCts?.Cancel();
            if (_activeProcess is { HasExited: false } proc)
            {
                proc.Kill(entireProcessTree: true);
            }
            if (wasBusy)
            {
                Emit("Build cancelled by user.", LogSeverity.Warning);
                ProgressChanged?.Invoke(0, "Build cancelled.");
            }
        }
        catch { }
    }

    public Process? LaunchEditor(UnrealProject project)
    {
        if (project.EffectiveEngine is null)
        {
            Emit($"Cannot launch {project.Name}: no matching Unreal Engine installation.", LogSeverity.Error);
            return null;
        }

        var exe = project.EffectiveEngine.EditorExePath;
        if (!File.Exists(exe))
        {
            Emit($"UnrealEditor.exe not found at {exe}", LogSeverity.Error);
            return null;
        }

        try
        {
            Emit($"Launching {project.Name} with {project.EffectiveEngine.DisplayName}...", LogSeverity.Success);
            return Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"\"{project.UProjectPath}\"",
                WorkingDirectory = project.ProjectDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Emit($"Failed to launch {project.Name}: {ex.Message}", LogSeverity.Error);
            return null;
        }
    }

    public async Task<bool> RunPreBuildHookIfPresentAsync(UnrealProject project)
    {
        if (!project.HasPreBuildTonemapper || project.EffectiveEngine is null)
            return true;

        var script = Path.Combine(project.ProjectDir, "Setup-Tonemapper.ps1");
        if (!File.Exists(script)) return true;

        Emit("Running project pre-build hook: Setup-Tonemapper.ps1...", LogSeverity.Progress);
        var code = await RunProcessAsync(
            "powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -EngineRoot \"{project.EffectiveEngine.RootPath}\"",
            project.ProjectDir);

        if (code != 0)
            Emit("Setup-Tonemapper.ps1 reported a warning (continuing build).", LogSeverity.Warning);
        return true;
    }

    public async Task<bool> RegenerateProjectFilesAsync(UnrealProject project)
    {
        using var scope = BeginOperationScope();

        if (project.EffectiveEngine is null)
        {
            Emit("No engine associated with this project.", LogSeverity.Error);
            return false;
        }

        var ubt = project.EffectiveEngine.UbtExePath;
        if (!File.Exists(ubt))
        {
            Emit($"UnrealBuildTool.exe not found at {ubt}", LogSeverity.Error);
            return false;
        }

        ClearCapturedDiagnostics();
        ProgressChanged?.Invoke(null, $"Generating project files for {project.Name}...");
        Emit($"=== Regenerating VS Project Files ({project.Name}) ===", LogSeverity.Progress);
        var code = await RunProcessAsync(
            ubt,
            $"-projectfiles -project=\"{project.UProjectPath}\" -game -progress",
            project.ProjectDir);

        if (code == 0)
        {
            project.SolutionPath = ProjectDiscoveryService.FindSolutionPath(project.ProjectDir, project.Name);
            Emit("Project files regenerated successfully.", LogSeverity.Success);
            ProgressChanged?.Invoke(100, "Project files up to date.");
            return true;
        }

        if (!IsCancelled)
        {
            EmitFailureSummary();
            Emit($"Project file generation failed (exit code {code}).", LogSeverity.Error);
            ProgressChanged?.Invoke(0, BuildFailureStatusText("Project file generation failed", code));
        }
        return false;
    }

    public async Task<bool> BuildEditorAsync(UnrealProject project, bool regenerateFirst = false)
    {
        using var scope = BeginOperationScope();

        if (project.EffectiveEngine is null)
        {
            Emit("No engine associated with this project.", LogSeverity.Error);
            return false;
        }

        var buildBat = project.EffectiveEngine.BuildBatPath;
        if (!File.Exists(buildBat))
        {
            Emit($"Build.bat not found at {buildBat}", LogSeverity.Error);
            return false;
        }

        await RunPreBuildHookIfPresentAsync(project);
        if (IsCancelled) return false;

        project.SolutionPath ??= ProjectDiscoveryService.FindSolutionPath(project.ProjectDir, project.Name);
        if (regenerateFirst || (project.IsCpp && project.HasRootSource && string.IsNullOrEmpty(project.SolutionPath)))
        {
            if (!await RegenerateProjectFilesAsync(project))
                return false;
            if (IsCancelled) return false;
        }

        ClearCapturedDiagnostics();
        ProgressChanged?.Invoke(null, $"Building {project.EditorTarget} ({project.EffectiveEngine.DisplayName})...");
        Emit($"=== Building {project.EditorTarget} (Win64 Development) ===", LogSeverity.Progress);
        Emit($"Engine: {project.EffectiveEngine.RootPath}", LogSeverity.Info);

        var code = await RunProcessAsync(
            buildBat,
            $"{project.EditorTarget} Win64 Development -Project=\"{project.UProjectPath}\" -WaitMutex -NoHotReload",
            project.ProjectDir);

        var status = await Task.Run(() => ProjectDiscoveryService.ComputeBuildStatus(project));
        ProjectDiscoveryService.ApplyBuildStatus(project, status);

        if (code == 0)
        {
            Emit($"Build succeeded for {project.Name}!", LogSeverity.Success);
            ProgressChanged?.Invoke(100, "Build succeeded.");
            return true;
        }

        if (!IsCancelled)
        {
            EmitFailureSummary();
            Emit($"Build failed for {project.Name} (exit code {code}).", LogSeverity.Error);
            ProgressChanged?.Invoke(0, BuildFailureStatusText("Build failed", code));
        }
        return false;
    }

    public async Task<bool> CleanRebuildAsync(UnrealProject project)
    {
        using var scope = BeginOperationScope();

        if (project.EffectiveEngine is null)
        {
            Emit("No engine associated with this project.", LogSeverity.Error);
            return false;
        }

        ProgressChanged?.Invoke(null, $"Cleaning {project.Name}...");
        Emit($"=== Clean Rebuild ({project.Name}) ===", LogSeverity.Progress);

        await Task.Run(() =>
        {
            void SafeDeleteDir(string path)
            {
                if (IsCancelled || !Directory.Exists(path)) return;
                try
                {
                    Directory.Delete(path, true);
                    Emit($"Deleted {path}", LogSeverity.Info);
                }
                catch (Exception ex)
                {
                    Emit($"Could not delete {path}: {ex.Message}", LogSeverity.Warning);
                }
            }

            void SafeCleanBinariesPreservingThirdParty(string binariesDir)
            {
                if (IsCancelled || !Directory.Exists(binariesDir)) return;
                var thirdPartyDir = Path.Combine(binariesDir, "ThirdParty");
                if (!Directory.Exists(thirdPartyDir))
                {
                    SafeDeleteDir(binariesDir);
                    return;
                }

                // Preserve Binaries\ThirdParty (e.g. DLSS nvngx_dlss.dll, SDK runtime DLLs)
                Emit($"Preserving vendored third-party binaries: {thirdPartyDir}", LogSeverity.Info);
                try
                {
                    foreach (var subDir in Directory.EnumerateDirectories(binariesDir))
                    {
                        if (Path.GetFileName(subDir).Equals("ThirdParty", StringComparison.OrdinalIgnoreCase))
                            continue;
                        SafeDeleteDir(subDir);
                    }
                    foreach (var file in Directory.EnumerateFiles(binariesDir))
                    {
                        if (IsCancelled) return;
                        try { File.Delete(file); }
                        catch (Exception ex) { Emit($"Could not delete {file}: {ex.Message}", LogSeverity.Warning); }
                    }
                }
                catch (Exception ex)
                {
                    Emit($"Could not clean {binariesDir}: {ex.Message}", LogSeverity.Warning);
                }
            }

            SafeCleanBinariesPreservingThirdParty(Path.Combine(project.ProjectDir, "Binaries"));
            SafeDeleteDir(Path.Combine(project.ProjectDir, "Intermediate"));
            SafeDeleteDir(Path.Combine(project.ProjectDir, ".vs"));

            var pluginsDir = Path.Combine(project.ProjectDir, "Plugins");
            if (!IsCancelled && Directory.Exists(pluginsDir))
            {
                foreach (var upluginPath in ProjectDiscoveryService.EnumeratePluginDescriptors(pluginsDir))
                {
                    if (IsCancelled) break;
                    var pDir = Path.GetDirectoryName(upluginPath)!;
                    var pName = Path.GetFileNameWithoutExtension(upluginPath);
                    if (ProjectDiscoveryService.IsPrecompiledPlugin(pDir))
                    {
                        Emit($"Skipped precompiled plugin (preserving binaries): {pName}", LogSeverity.Info);
                        continue;
                    }

                    SafeCleanBinariesPreservingThirdParty(Path.Combine(pDir, "Binaries"));
                    SafeDeleteDir(Path.Combine(pDir, "Intermediate"));
                }
            }

            if (!IsCancelled)
            {
                foreach (var sln in Directory.EnumerateFiles(project.ProjectDir, "*.sln*", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(sln); } catch { }
                }
            }
        });

        if (IsCancelled) return false;

        project.SolutionPath = null;

        if (project.HasRootSource && !await RegenerateProjectFilesAsync(project))
            return false;
        if (IsCancelled) return false;

        return await BuildEditorAsync(project, regenerateFirst: false);
    }

    public async Task<bool> PackageWin64Async(UnrealProject project, string archiveDir, string config = "Development")
    {
        using var scope = BeginOperationScope();

        if (project.EffectiveEngine is null)
        {
            Emit("No engine associated with this project.", LogSeverity.Error);
            return false;
        }

        var uat = project.EffectiveEngine.RunUatBatPath;
        if (!File.Exists(uat))
        {
            Emit($"RunUAT.bat not found at {uat}", LogSeverity.Error);
            return false;
        }

        ClearCapturedDiagnostics();
        ProgressChanged?.Invoke(null, $"Packaging {project.Name} (Win64 {config})...");
        Emit($"=== Packaging {project.Name} -> {archiveDir} ===", LogSeverity.Progress);

        var gameTarget = ProjectDiscoveryService.DetectDefaultGameTarget(project.ProjectDir);
        var targetArg = !string.IsNullOrEmpty(gameTarget) ? $"-target={gameTarget} " : "";

        var args = $"BuildCookRun -project=\"{project.UProjectPath}\" {targetArg}-noP4 -platform=Win64 " +
                   $"-clientconfig={config} -serverconfig={config} -cook -allmaps -build -stage -pak -archive " +
                   $"-archivedirectory=\"{archiveDir}\" -utf8output -unattended";

        var code = await RunProcessAsync(uat, args, project.ProjectDir);
        if (code == 0)
        {
            Emit($"Packaging succeeded! Output: {archiveDir}", LogSeverity.Success);
            ProgressChanged?.Invoke(100, "Package succeeded.");
            return true;
        }

        if (!IsCancelled)
        {
            EmitFailureSummary();
            Emit($"Packaging failed (exit code {code}).", LogSeverity.Error);
            ProgressChanged?.Invoke(0, BuildFailureStatusText("Packaging failed", code));
        }
        return false;
    }

    private async Task<int> RunProcessAsync(string fileName, string arguments, string workingDir)
    {
        var token = _operationCts?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested) return -1;

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _activeProcess = proc;

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) HandleOutputLine(e.Data, isErrorStream: false);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) HandleOutputLine(e.Data, isErrorStream: true);
        };

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync(token);
            // Parameterless WaitForExit ensures asynchronous stdout/stderr readers flush all trailing lines.
            proc.WaitForExit();
            return proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (Exception ex)
        {
            Emit($"Process error: {ex.Message}", LogSeverity.Error);
            return -1;
        }
        finally
        {
            _activeProcess = null;
        }
    }

    private void HandleOutputLine(string line, bool isErrorStream)
    {
        var m = UbtStepRegex.Match(line);
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out int step) &&
            int.TryParse(m.Groups[2].Value, out int total) &&
            total > 0)
        {
            double pct = Math.Clamp((double)step / total * 100.0, 0, 100);
            ProgressChanged?.Invoke(pct, $"Compiling [{step}/{total}]...");
            Emit(line, LogSeverity.Progress);
            return;
        }

        var missingLibMatch = MissingLibRegex.Match(line);
        if (missingLibMatch.Success)
        {
            var libPath = missingLibMatch.Groups[1].Success ? missingLibMatch.Groups[1].Value : missingLibMatch.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(libPath))
            {
                lock (_errorLock)
                {
                    if (!_missingLibPaths.Contains(libPath, StringComparer.OrdinalIgnoreCase))
                        _missingLibPaths.Add(libPath);
                }
            }
        }

        var lower = line.ToLowerInvariant();
        if (lower.Contains("unable to build while live coding is active"))
        {
            lock (_errorLock) _liveCodingBlocked = true;
        }

        if (isErrorStream || lower.StartsWith("error:") || lower.StartsWith("error executing ") ||
            lower.Contains(" error:") || lower.Contains(": error:") ||
            lower.Contains("error c") || lower.Contains("error cs") || lower.Contains("error lnk") ||
            lower.Contains("error msb") || lower.Contains("fatal error") ||
            lower.Contains("cannot open input file") ||
            lower.Contains("result: failed") || lower.Contains("unhandled exception"))
        {
            CaptureDiagnosticError(line, lower);
            Emit(line, LogSeverity.Error);
        }
        else if (lower.Contains("warning:") || lower.Contains("warning c") || lower.Contains("warning cs") ||
                 lower.Contains("warning lnk") || lower.Contains("warning msb") ||
                 lower.Contains("deprecation:") || lower.Contains("was not resolvable to a file"))
        {
            Emit(line, LogSeverity.Warning);
        }
        else if (lower.Contains("result: succeeded") || lower.Contains("build succeeded"))
        {
            Emit(line, LogSeverity.Success);
        }
        else
        {
            Emit(line, LogSeverity.Info);
        }
    }

    private void CaptureDiagnosticError(string line, string lower)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        // Skip generic UBT wrapper lines so the real compiler/linker errors stay visible in the summary.
        if (lower.StartsWith("result: failed") || lower.StartsWith("error executing "))
            return;

        lock (_errorLock)
        {
            if (_capturedErrors.Count < 12 &&
                !_capturedErrors.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                _capturedErrors.Add(trimmed);
            }
        }
    }

    private void EmitFailureSummary()
    {
        List<string> errors;
        List<string> missingLibs;
        lock (_errorLock)
        {
            errors = _capturedErrors.ToList();
            missingLibs = _missingLibPaths.ToList();
        }

        bool liveCoding;
        lock (_errorLock) liveCoding = _liveCodingBlocked;
        if (liveCoding)
        {
            Emit("Hint: an Unreal Editor of this engine is open with Live Coding (it can be another project, or one opened from the Project Browser). " +
                 "Close every editor of this engine, or press Ctrl+Alt+F11 in it to compile with Live Coding, then build again.", LogSeverity.Warning);
        }

        if (errors.Count == 0 && missingLibs.Count == 0)
            return;

        Emit("--- Error Summary ---", LogSeverity.Error);
        foreach (var err in errors)
        {
            Emit($"  {err}", LogSeverity.Error);
        }

        if (missingLibs.Count > 0)
        {
            var names = string.Join(", ", missingLibs.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase));
            Emit($"Hint: Missing required library file(s): {names}. Check that third-party plugin SDK binaries exist on disk (and are not excluded by .gitignore / .dvignore).", LogSeverity.Warning);
        }
    }

    private string BuildFailureStatusText(string prefix, int exitCode)
    {
        lock (_errorLock)
        {
            if (_liveCodingBlocked)
                return $"{prefix}: an Unreal Editor of this engine is open (Live Coding)";
            if (_missingLibPaths.Count > 0)
            {
                var firstLib = Path.GetFileName(_missingLibPaths[0]);
                return $"{prefix}: missing {firstLib}";
            }
            if (_capturedErrors.Count > 0)
            {
                var first = _capturedErrors[0];
                if (first.Length > 72) first = first[..69] + "...";
                return $"{prefix}: {first}";
            }
        }
        return $"{prefix} (exit code {exitCode}).";
    }

    private void Emit(string text, LogSeverity severity) =>
        LogReceived?.Invoke(new BuildLogEntry(text, severity));
}
