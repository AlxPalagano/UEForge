using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using UELauncher.Models;

namespace UELauncher.Services;

public sealed record BuildStatusResult(ProjectBuildStatus Status, string Detail);

public sealed record EngineProcessInfo(int Pid, string Name, string CommandLine)
{
    /// <summary>The .uproject the process has open, or a short label when it has none.</summary>
    public string Label
    {
        get
        {
            var m = Regex.Match(CommandLine, "([^\"\\s\\\\/]+)\\.uproject", RegexOptions.IgnoreCase);
            var what = m.Success
                ? m.Groups[1].Value
                : Name.StartsWith("LiveCodingConsole", StringComparison.OrdinalIgnoreCase)
                    ? "Live Coding helper"
                    : "no project / Project Browser";
            return $"{Name} (PID {Pid}): {what}";
        }
    }

    public bool IsEditorWindow => Name.Equals("UnrealEditor.exe", StringComparison.OrdinalIgnoreCase);
}

public static class ProjectDiscoveryService
{
    private static readonly HashSet<string> SkipDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "_Tools", ".git", ".vs", "Binaries", "Intermediate", "Saved", "DerivedDataCache", "Content"
    };

    private static readonly HashSet<string> SkipPluginSearchDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content", "Binaries", "Intermediate", "Saved", "Resources", "Shaders",
        "ThirdParty", "DerivedDataCache", ".git", ".vs", "Source", "Config"
    };

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cpp", ".c", ".cc", ".cxx", ".h", ".hpp", ".inl", ".cs"
    };

    private static readonly HashSet<string> CompilableCodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cpp", ".c", ".cc", ".cxx", ".mm", ".h", ".hpp", ".inl"
    };

    private static readonly Regex PrecompiledRegex = new(@"\bbUsePrecompiled\s*=\s*true\b", RegexOptions.Compiled);
    private static readonly Regex DefaultEditorTargetRegex = new(@"^\s*DefaultEditorTarget\s*=\s*([^\r\n;#]+)", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex DefaultGameTargetRegex = new(@"^\s*DefaultGameTarget\s*=\s*([^\r\n;#]+)", RegexOptions.Multiline | RegexOptions.Compiled);

    private sealed record PluginDescriptorInfo(
        string Name,
        string PluginDir,
        string UPluginPath,
        bool? EnabledByDefault,
        bool CompatibleWithWin64Editor,
        List<string> Win64EditorModules,
        List<string> EnabledDependencies);

    public static List<UnrealProject> DiscoverProjects(AppSettings settings, List<EngineInstall> engines)
    {
        var results = new List<UnrealProject>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in settings.ScanRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            // Check root itself and 1 level of subdirectories
            IEnumerable<string> dirsToScan;
            try
            {
                dirsToScan = Directory.EnumerateDirectories(root)
                    .Where(d => !SkipDirNames.Contains(Path.GetFileName(d)))
                    .Prepend(root);
            }
            catch
            {
                continue;
            }

            foreach (var dir in dirsToScan)
            {
                try
                {
                    foreach (var uproj in Directory.EnumerateFiles(dir, "*.uproject", SearchOption.TopDirectoryOnly))
                    {
                        var full = Path.GetFullPath(uproj);
                        if (!seenPaths.Add(full)) continue;
                        var proj = ParseProject(full, settings, engines);
                        if (proj is not null)
                        {
                            results.Add(proj);
                        }
                    }
                }
                catch { }
            }
        }

        return results;
    }

    /// <summary>
    /// Fast pruned recursive search for *.uplugin descriptors at any depth under a project's Plugins folder
    /// (including nested folders such as Plugins/GameFeatures/&lt;Plugin&gt; or Plugins/Marketplace/&lt;Pack&gt;/&lt;Plugin&gt;).
    /// Skips Content/Binaries/Intermediate/etc. and stops descending once a plugin root is found.
    /// </summary>
    public static IEnumerable<string> EnumeratePluginDescriptors(string pluginsDir)
    {
        if (!Directory.Exists(pluginsDir))
            yield break;

        var stack = new Stack<string>();
        stack.Push(pluginsDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            string[] descriptors;
            try
            {
                descriptors = Directory.GetFiles(current, "*.uplugin", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            if (descriptors.Length > 0)
            {
                foreach (var d in descriptors)
                    yield return d;
                continue;
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                var dirName = Path.GetFileName(sub);
                if (!SkipPluginSearchDirs.Contains(dirName))
                {
                    stack.Push(sub);
                }
            }
        }
    }

    /// <summary>
    /// Returns true if a plugin is precompiled/binary-only (no Source folder, uses bUsePrecompiled=true,
    /// or ships binaries with no compilable C/C++ source files). CleanRebuild must never delete its Binaries/Intermediate.
    /// </summary>
    public static bool IsPrecompiledPlugin(string pluginDir)
    {
        var sourceDir = Path.Combine(pluginDir, "Source");
        if (!Directory.Exists(sourceDir))
            return true;

        bool hasCompilableCode = false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*.*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".Build.cs", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var text = File.ReadAllText(file);
                        if (PrecompiledRegex.IsMatch(text))
                            return true;
                    }
                    catch { }
                }
                else if (CompilableCodeExtensions.Contains(Path.GetExtension(file)))
                {
                    hasCompilableCode = true;
                }
            }
        }
        catch { }

        if (!hasCompilableCode)
        {
            var binDir = Path.Combine(pluginDir, "Binaries", "Win64");
            if (Directory.Exists(binDir))
            {
                try
                {
                    if (Directory.EnumerateFiles(binDir, "*.dll", SearchOption.TopDirectoryOnly)
                        .Any(f => !IsLiveCodingPatchFile(f)))
                    {
                        return true;
                    }
                }
                catch { }
            }
        }

        return false;
    }

    public static string? FindSolutionPath(string projectDir, string projectName)
    {
        var sln = Path.Combine(projectDir, $"{projectName}.sln");
        if (File.Exists(sln)) return sln;
        var slnx = Path.Combine(projectDir, $"{projectName}.slnx");
        if (File.Exists(slnx)) return slnx;
        return null;
    }

    public static UnrealProject? ParseProject(string uprojectPath, AppSettings settings, List<EngineInstall> engines)
    {
        try
        {
            var projectDir = Path.GetDirectoryName(uprojectPath)!;
            var name = Path.GetFileNameWithoutExtension(uprojectPath);
            var engineAssoc = "";
            var description = "";
            var modules = new List<string>();
            int enabledPlugins = 0;

            using (var doc = JsonDocument.Parse(File.ReadAllText(uprojectPath)))
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("EngineAssociation", out var ea))
                    engineAssoc = ea.GetString() ?? "";
                if (root.TryGetProperty("Description", out var desc))
                    description = desc.GetString() ?? "";
                if (root.TryGetProperty("Modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in mods.EnumerateArray())
                    {
                        if (m.TryGetProperty("Name", out var mn) && mn.GetString() is string mName)
                            modules.Add(mName);
                    }
                }
                if (root.TryGetProperty("Plugins", out var plugs) && plugs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in plugs.EnumerateArray())
                    {
                        if (p.TryGetProperty("Enabled", out var en) && en.ValueKind == JsonValueKind.True)
                            enabledPlugins++;
                    }
                }
            }

            // Detect Editor target from Config/DefaultEngine.ini or Source\*Editor.Target.cs (handles LyraEditor, etc.)
            var sourceDir = Path.Combine(projectDir, "Source");
            bool hasRootSource = Directory.Exists(sourceDir);
            string? detectedTarget = DetectEditorTarget(projectDir, sourceDir, name);

            bool hasPluginCpp = false;
            var pluginsDir = Path.Combine(projectDir, "Plugins");
            if (Directory.Exists(pluginsDir))
            {
                foreach (var upluginPath in EnumeratePluginDescriptors(pluginsDir))
                {
                    var pDir = Path.GetDirectoryName(upluginPath)!;
                    var pSrc = Path.Combine(pDir, "Source");
                    if (!Directory.Exists(pSrc)) continue;
                    try
                    {
                        if (Directory.EnumerateFiles(pSrc, "*.Build.cs", SearchOption.AllDirectories).Any())
                        {
                            hasPluginCpp = true;
                            break;
                        }
                    }
                    catch { }
                }
            }

            bool isCpp = modules.Count > 0 || detectedTarget is not null || hasPluginCpp;
            // Blueprint-only projects with C++ plugins (no Source/ target) build against the engine's UnrealEditor target.
            string editorTarget = detectedTarget ?? (hasRootSource || modules.Count > 0 ? $"{name}Editor" : "UnrealEditor");

            settings.EngineOverrides.TryGetValue(uprojectPath, out var overrideRoot);
            var matchedEngine = EngineDiscoveryService.MatchEngine(engineAssoc, overrideRoot, engines);

            // Find best thumbnail
            string? thumbPath = FindThumbnail(projectDir, name);

            // Find solution file (.sln or .slnx)
            string? slnPath = FindSolutionPath(projectDir, name);

            // Compute last modified time across .uproject and Saved/Logs
            var lastMod = File.GetLastWriteTime(uprojectPath);
            var logFile = Path.Combine(projectDir, "Saved", "Logs", $"{name}.log");
            if (File.Exists(logFile))
            {
                var lt = File.GetLastWriteTime(logFile);
                if (lt > lastMod) lastMod = lt;
            }

            var proj = new UnrealProject
            {
                Name = name,
                UProjectPath = uprojectPath,
                ProjectDir = projectDir,
                EngineAssociation = engineAssoc,
                Description = description,
                IsCpp = isCpp,
                HasRootSource = hasRootSource,
                EditorTarget = editorTarget,
                Modules = modules,
                EnabledPluginCount = enabledPlugins,
                LastModified = lastMod,
                ThumbnailPath = thumbPath,
                SolutionPath = slnPath,
                HasPreBuildTonemapper = File.Exists(Path.Combine(projectDir, "Setup-Tonemapper.ps1")),
                IsFavorite = settings.Favorites.Contains(uprojectPath),
                EffectiveEngine = matchedEngine,
                EngineOverrideRoot = overrideRoot
            };

            RefreshBuildStatus(proj);
            return proj;
        }
        catch
        {
            return null;
        }
    }

    public static void RefreshBuildStatus(UnrealProject project)
    {
        var result = ComputeBuildStatus(project);
        ApplyBuildStatus(project, result);
    }

    public static void ApplyBuildStatus(UnrealProject project, BuildStatusResult result)
    {
        project.BuildStatus = result.Status;
        project.StatusDetail = result.Detail;
    }

    /// <summary>
    /// Thread-safe build staleness check. Evaluates:
    ///   1. Root project binaries (DLLs, UnrealEditor.modules, &lt;EditorTarget&gt;.target, BuildId, Source/ files).
    ///   2. Every enabled C++ project plugin at any depth under Plugins/ (including Plugins/GameFeatures/*).
    ///   3. Engine BuildId compatibility across root and plugin UnrealEditor.modules files.
    ///   4. Live Coding temporary *.patch_*.dll files (never treated as valid up-to-date binaries).
    /// </summary>
    public static BuildStatusResult ComputeBuildStatus(UnrealProject project)
    {
        if (project.EffectiveEngine is null)
        {
            return new BuildStatusResult(
                ProjectBuildStatus.MissingEngine,
                $"Engine '{project.EngineAssociation}' not installed on this PC.");
        }

        if (!project.IsCpp)
        {
            return new BuildStatusResult(
                ProjectBuildStatus.Blueprint,
                "Blueprint-only project — ready for instant launch.");
        }

        var engineBuildId = ReadEngineBuildId(project.EffectiveEngine);
        var (rootModules, uprojectPluginOverrides) = ParseUProjectBuildInfo(project.UProjectPath);

        DateTime overallNewestBinary = DateTime.MinValue;
        bool foundAnyBinary = false;

        // 1. Check root project binaries & Source/ when project has root C++ modules or Source/
        if (project.HasRootSource || rootModules.Count > 0)
        {
            var rootBinDir = Path.Combine(project.ProjectDir, "Binaries", "Win64");
            var rootScan = InspectBinariesDir(rootBinDir);

            if (!rootScan.HasAnyBinary)
            {
                return new BuildStatusResult(
                    ProjectBuildStatus.BuildNeeded,
                    "No compiled Editor binaries found yet.");
            }

            foundAnyBinary = true;
            if (rootScan.NewestBinaryUtc > overallNewestBinary)
                overallNewestBinary = rootScan.NewestBinaryUtc;

            var rootModulesPath = Path.Combine(rootBinDir, "UnrealEditor.modules");
            var (rootBuildId, rootModuleMap) = ReadModulesManifest(rootModulesPath);

            if (rootModules.Count > 0)
            {
                if (!File.Exists(rootModulesPath))
                {
                    return new BuildStatusResult(
                        ProjectBuildStatus.BuildNeeded,
                        "Missing Binaries\\Win64\\UnrealEditor.modules.");
                }

                if (!string.IsNullOrEmpty(engineBuildId) &&
                    !string.IsNullOrEmpty(rootBuildId) &&
                    !string.Equals(engineBuildId, rootBuildId, StringComparison.OrdinalIgnoreCase))
                {
                    return new BuildStatusResult(
                        ProjectBuildStatus.BuildNeeded,
                        $"Binaries built for another engine version (BuildId {rootBuildId} != {engineBuildId}).");
                }

                foreach (var modName in rootModules)
                {
                    var expectedDll = ResolveModuleDllPath(rootBinDir, modName, rootModuleMap);
                    if (!File.Exists(expectedDll))
                    {
                        return new BuildStatusResult(
                            ProjectBuildStatus.BuildNeeded,
                            $"Missing compiled binary for module '{modName}'.");
                    }
                }
            }

            if (project.HasRootSource &&
                !string.IsNullOrWhiteSpace(project.EditorTarget) &&
                !project.EditorTarget.Equals("UnrealEditor", StringComparison.OrdinalIgnoreCase))
            {
                var targetReceipt = Path.Combine(rootBinDir, $"{project.EditorTarget}.target");
                if (!File.Exists(targetReceipt))
                {
                    return new BuildStatusResult(
                        ProjectBuildStatus.BuildNeeded,
                        $"Missing {project.EditorTarget}.target build receipt.");
                }
            }

            if (rootScan.NewestPatchUtc > rootScan.NewestBinaryUtc.AddSeconds(2))
            {
                return new BuildStatusResult(
                    ProjectBuildStatus.BuildNeeded,
                    "Live Coding patch detected — offline build required.");
            }

            var rootSourceDir = Path.Combine(project.ProjectDir, "Source");
            var (newestRootSrc, newestRootFile) = ScanNewestCodeFile(rootSourceDir);
            if (newestRootSrc > rootScan.NewestBinaryUtc.AddSeconds(2))
            {
                return new BuildStatusResult(
                    ProjectBuildStatus.BuildNeeded,
                    $"Source changed ({newestRootFile}) since last build.");
            }
        }

        // 2. Check all enabled C++ plugins at ANY nesting depth under Plugins/ (e.g. Plugins/GameFeatures/*)
        var pluginsDir = Path.Combine(project.ProjectDir, "Plugins");
        if (Directory.Exists(pluginsDir))
        {
            var descriptors = LoadAllPluginDescriptors(pluginsDir);
            var enabledPlugins = ResolveEnabledPlugins(descriptors, uprojectPluginOverrides);

            string? stalePluginReason = null;
            DateTime newestStaleTime = DateTime.MinValue;

            foreach (var plugin in enabledPlugins)
            {
                if (!plugin.CompatibleWithWin64Editor || plugin.Win64EditorModules.Count == 0)
                    continue;

                var pluginSourceDir = Path.Combine(plugin.PluginDir, "Source");
                if (!Directory.Exists(pluginSourceDir))
                    continue;

                var pluginBinDir = Path.Combine(plugin.PluginDir, "Binaries", "Win64");
                var pluginScan = InspectBinariesDir(pluginBinDir);

                if (!pluginScan.HasAnyBinary)
                {
                    return new BuildStatusResult(
                        ProjectBuildStatus.BuildNeeded,
                        $"Plugin '{plugin.Name}' has no compiled Editor binaries.");
                }

                foundAnyBinary = true;
                if (pluginScan.NewestBinaryUtc > overallNewestBinary)
                    overallNewestBinary = pluginScan.NewestBinaryUtc;

                var pluginModulesPath = Path.Combine(pluginBinDir, "UnrealEditor.modules");
                var (pluginBuildId, pluginModuleMap) = ReadModulesManifest(pluginModulesPath);

                foreach (var modName in plugin.Win64EditorModules)
                {
                    var expectedDll = ResolveModuleDllPath(pluginBinDir, modName, pluginModuleMap);
                    if (!File.Exists(expectedDll))
                    {
                        return new BuildStatusResult(
                            ProjectBuildStatus.BuildNeeded,
                            $"Missing binary for plugin '{plugin.Name}' ({modName}).");
                    }
                }

                // Single-pass Source/ scan; only check bUsePrecompiled if source looks stale, missing modules file,
                // BuildId mismatches, or there are no compilable C/C++ files.
                var pluginBinaryCutoff = pluginScan.NewestBinaryUtc.AddSeconds(2);
                var (newestPluginSrc, newestPluginFile, hasCompilableCode) = ScanPluginSource(pluginSourceDir);

                bool missingModules = !File.Exists(pluginModulesPath);
                bool buildIdMismatch =
                    !string.IsNullOrEmpty(engineBuildId) &&
                    !string.IsNullOrEmpty(pluginBuildId) &&
                    !string.Equals(engineBuildId, pluginBuildId, StringComparison.OrdinalIgnoreCase);
                bool patchNewer = pluginScan.NewestPatchUtc > pluginBinaryCutoff;
                var upluginTime = File.GetLastWriteTimeUtc(plugin.UPluginPath);
                bool upluginStale = upluginTime > pluginBinaryCutoff;
                bool sourceStale = newestPluginSrc > pluginBinaryCutoff;

                bool needsPrecompiledCheck = !hasCompilableCode || missingModules || buildIdMismatch || patchNewer || upluginStale || sourceStale;
                if (needsPrecompiledCheck && IsPrecompiledPlugin(plugin.PluginDir))
                    continue;

                if (missingModules)
                {
                    return new BuildStatusResult(
                        ProjectBuildStatus.BuildNeeded,
                        $"Plugin '{plugin.Name}' is missing UnrealEditor.modules.");
                }

                if (buildIdMismatch)
                {
                    return new BuildStatusResult(
                        ProjectBuildStatus.BuildNeeded,
                        $"Plugin '{plugin.Name}' built for another engine version (BuildId mismatch).");
                }

                if (patchNewer)
                {
                    return new BuildStatusResult(
                        ProjectBuildStatus.BuildNeeded,
                        $"Live Coding patch in plugin '{plugin.Name}' — offline build required.");
                }

                if (upluginStale && upluginTime > newestStaleTime)
                {
                    newestStaleTime = upluginTime;
                    stalePluginReason = $"Plugin '{plugin.Name}' descriptor updated since last build.";
                }

                if (sourceStale && newestPluginSrc > newestStaleTime)
                {
                    newestStaleTime = newestPluginSrc;
                    stalePluginReason = $"Plugin '{plugin.Name}' changed ({newestPluginFile}) since last build.";
                }
            }

            if (stalePluginReason is not null)
            {
                return new BuildStatusResult(ProjectBuildStatus.BuildNeeded, stalePluginReason);
            }
        }

        if (!foundAnyBinary)
        {
            return new BuildStatusResult(
                ProjectBuildStatus.BuildNeeded,
                "No compiled Editor binaries found yet.");
        }

        var uprojectTime = File.GetLastWriteTimeUtc(project.UProjectPath);
        if (uprojectTime > overallNewestBinary.AddSeconds(2))
        {
            return new BuildStatusResult(
                ProjectBuildStatus.BuildNeeded,
                ".uproject updated since last build.");
        }

        return new BuildStatusResult(
            ProjectBuildStatus.UpToDate,
            $"Binaries up to date ({overallNewestBinary.ToLocalTime():MMM dd HH:mm}).");
    }

    private sealed record BinariesDirScan(bool HasAnyBinary, DateTime NewestBinaryUtc, DateTime NewestPatchUtc);

    private static BinariesDirScan InspectBinariesDir(string binDir)
    {
        if (!Directory.Exists(binDir))
            return new BinariesDirScan(false, DateTime.MinValue, DateTime.MinValue);

        bool hasAny = false;
        DateTime newestBinary = DateTime.MinValue;
        DateTime newestPatch = DateTime.MinValue;

        try
        {
            foreach (var f in Directory.EnumerateFiles(binDir, "*.*", SearchOption.TopDirectoryOnly))
            {
                var ext = Path.GetExtension(f);
                bool isDll = ext.Equals(".dll", StringComparison.OrdinalIgnoreCase);
                bool isTargetOrModules =
                    ext.Equals(".target", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(f).Equals("UnrealEditor.modules", StringComparison.OrdinalIgnoreCase);

                if (!isDll && !isTargetOrModules)
                    continue;

                var wt = File.GetLastWriteTimeUtc(f);
                if (isDll && IsLiveCodingPatchFile(f))
                {
                    if (wt > newestPatch) newestPatch = wt;
                    continue;
                }

                hasAny = true;
                if (wt > newestBinary) newestBinary = wt;
            }
        }
        catch { }

        return new BinariesDirScan(hasAny, newestBinary, newestPatch);
    }

    private static bool IsLiveCodingPatchFile(string filePath) =>
        Path.GetFileName(filePath).Contains(".patch_", StringComparison.OrdinalIgnoreCase);

    private static (DateTime NewestUtc, string? FileName) ScanNewestCodeFile(string dir)
    {
        var (newest, name, _) = ScanPluginSource(dir);
        return (newest, name);
    }

    private static (DateTime NewestUtc, string? FileName, bool HasCompilableCode) ScanPluginSource(string dir)
    {
        if (!Directory.Exists(dir))
            return (DateTime.MinValue, null, false);

        DateTime newest = DateTime.MinValue;
        string? newestName = null;
        bool hasCompilableCode = false;

        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(f);
                if (!CodeExtensions.Contains(ext))
                    continue;

                if (!hasCompilableCode && CompilableCodeExtensions.Contains(ext))
                    hasCompilableCode = true;

                var wt = File.GetLastWriteTimeUtc(f);
                if (wt > newest)
                {
                    newest = wt;
                    newestName = Path.GetFileName(f);
                }
            }
        }
        catch { }

        return (newest, newestName, hasCompilableCode);
    }

    public static string? DetectDefaultGameTarget(string projectDir)
    {
        try
        {
            var defaultEngineIni = Path.Combine(projectDir, "Config", "DefaultEngine.ini");
            if (File.Exists(defaultEngineIni))
            {
                var iniText = File.ReadAllText(defaultEngineIni);
                var m = DefaultGameTargetRegex.Match(iniText);
                if (m.Success)
                {
                    var configured = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(configured))
                        return configured;
                }
            }
        }
        catch { }

        return null;
    }

    private static string? DetectEditorTarget(string projectDir, string sourceDir, string projectName)
    {
        // 1. Respect explicit DefaultEditorTarget in Config/DefaultEngine.ini if present
        try
        {
            var defaultEngineIni = Path.Combine(projectDir, "Config", "DefaultEngine.ini");
            if (File.Exists(defaultEngineIni))
            {
                var iniText = File.ReadAllText(defaultEngineIni);
                var m = DefaultEditorTargetRegex.Match(iniText);
                if (m.Success)
                {
                    var configured = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(configured))
                        return configured;
                }
            }
        }
        catch { }

        // 2. Deterministic scan of Source\*Editor.Target.cs
        if (!Directory.Exists(sourceDir))
            return null;

        try
        {
            var targets = Directory.EnumerateFiles(sourceDir, "*Editor.Target.cs", SearchOption.TopDirectoryOnly)
                .Select(f =>
                {
                    var fn = Path.GetFileName(f);
                    return fn[..^".Target.cs".Length];
                })
                .ToList();

            if (targets.Count == 0)
                return null;

            var exactName = $"{projectName}Editor";
            var exact = targets.FirstOrDefault(t => t.Equals(exactName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;

            // Prefer shortest base target name (e.g. LyraEditor over LyraEditorEOS)
            return targets
                .OrderBy(t => t.Length)
                .ThenBy(t => t, StringComparer.OrdinalIgnoreCase)
                .First();
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadEngineBuildId(EngineInstall engine)
    {
        var (buildId, _) = ReadModulesManifest(engine.EditorModulesPath);
        if (!string.IsNullOrEmpty(buildId))
            return buildId;

        try
        {
            if (File.Exists(engine.BuildVersionPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(engine.BuildVersionPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("CompatibleChangelist", out var compat) && compat.TryGetInt32(out int cc) && cc > 0)
                    return cc.ToString();
                if (root.TryGetProperty("Changelist", out var cl) && cl.TryGetInt32(out int c) && c > 0)
                    return c.ToString();
            }
        }
        catch { }

        return null;
    }

    private static (string? BuildId, Dictionary<string, string> Modules) ReadModulesManifest(string modulesJsonPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(modulesJsonPath))
            return (null, map);

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(modulesJsonPath));
            var root = doc.RootElement;
            string? buildId = root.TryGetProperty("BuildId", out var bid) ? bid.GetString() : null;
            if (root.TryGetProperty("Modules", out var mods) && mods.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in mods.EnumerateObject())
                {
                    if (prop.Value.GetString() is string dllName && !string.IsNullOrEmpty(dllName))
                        map[prop.Name] = dllName;
                }
            }
            return (buildId, map);
        }
        catch
        {
            return (null, map);
        }
    }

    private static string ResolveModuleDllPath(string binDir, string moduleName, Dictionary<string, string> moduleMap)
    {
        if (moduleMap.TryGetValue(moduleName, out var mappedName) && !string.IsNullOrEmpty(mappedName))
            return Path.Combine(binDir, mappedName);

        return Path.Combine(binDir, $"UnrealEditor-{moduleName}.dll");
    }

    private static (List<string> RootModules, Dictionary<string, (bool Enabled, bool Compatible)> PluginOverrides)
        ParseUProjectBuildInfo(string uprojectPath)
    {
        var rootModules = new List<string>();
        var overrides = new Dictionary<string, (bool Enabled, bool Compatible)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(uprojectPath));
            var root = doc.RootElement;

            if (root.TryGetProperty("Modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mods.EnumerateArray())
                {
                    if (m.TryGetProperty("Name", out var mn) && mn.GetString() is string mName &&
                        IsModuleBuiltForWin64Editor(m))
                    {
                        rootModules.Add(mName);
                    }
                }
            }

            if (root.TryGetProperty("Plugins", out var plugs) && plugs.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in plugs.EnumerateArray())
                {
                    if (p.TryGetProperty("Name", out var pn) && pn.GetString() is string pName &&
                        p.TryGetProperty("Enabled", out var en) &&
                        (en.ValueKind == JsonValueKind.True || en.ValueKind == JsonValueKind.False))
                    {
                        overrides[pName] = (en.GetBoolean(), IsPluginCompatibleWithWin64Editor(p));
                    }
                }
            }
        }
        catch { }

        return (rootModules, overrides);
    }

    private static List<PluginDescriptorInfo> LoadAllPluginDescriptors(string pluginsDir)
    {
        var list = new List<PluginDescriptorInfo>();
        foreach (var upluginPath in EnumeratePluginDescriptors(pluginsDir))
        {
            try
            {
                var pluginDir = Path.GetDirectoryName(upluginPath)!;
                var name = Path.GetFileNameWithoutExtension(upluginPath);
                bool? enabledByDefault = null;
                var modules = new List<string>();
                var deps = new List<string>();
                bool compatible = true;

                using (var doc = JsonDocument.Parse(File.ReadAllText(upluginPath)))
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("EnabledByDefault", out var ebd) &&
                        (ebd.ValueKind == JsonValueKind.True || ebd.ValueKind == JsonValueKind.False))
                    {
                        enabledByDefault = ebd.GetBoolean();
                    }

                    compatible = IsPluginCompatibleWithWin64Editor(root);

                    if (root.TryGetProperty("Modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in mods.EnumerateArray())
                        {
                            if (m.TryGetProperty("Name", out var mn) && mn.GetString() is string mName &&
                                IsModuleBuiltForWin64Editor(m))
                            {
                                modules.Add(mName);
                            }
                        }
                    }

                    if (root.TryGetProperty("Plugins", out var plugs) && plugs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in plugs.EnumerateArray())
                        {
                            if (p.TryGetProperty("Name", out var pn) && pn.GetString() is string depName &&
                                p.TryGetProperty("Enabled", out var en) && en.ValueKind == JsonValueKind.True &&
                                IsPluginCompatibleWithWin64Editor(p))
                            {
                                deps.Add(depName);
                            }
                        }
                    }
                }

                list.Add(new PluginDescriptorInfo(name, pluginDir, upluginPath, enabledByDefault, compatible, modules, deps));
            }
            catch { }
        }
        return list;
    }

    private static List<PluginDescriptorInfo> ResolveEnabledPlugins(
        List<PluginDescriptorInfo> descriptors,
        Dictionary<string, (bool Enabled, bool Compatible)> uprojectOverrides)
    {
        var byName = new Dictionary<string, PluginDescriptorInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in descriptors)
            byName.TryAdd(d.Name, d);

        var enabledSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explicitlyDisabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in descriptors)
        {
            if (uprojectOverrides.TryGetValue(d.Name, out var ov))
            {
                if (!ov.Enabled || !ov.Compatible)
                    explicitlyDisabled.Add(d.Name);
                else if (d.CompatibleWithWin64Editor)
                    enabledSet.Add(d.Name);
            }
            else
            {
                // In Unreal Engine, project plugins default to enabled unless EnabledByDefault is explicitly false.
                if ((d.EnabledByDefault ?? true) && d.CompatibleWithWin64Editor)
                    enabledSet.Add(d.Name);
            }
        }

        // Transitive closure of enabled plugin dependencies (unless explicitly disabled in .uproject)
        var queue = new Queue<string>(enabledSet);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!byName.TryGetValue(cur, out var info)) continue;
            foreach (var dep in info.EnabledDependencies)
            {
                if (explicitlyDisabled.Contains(dep)) continue;
                if (byName.TryGetValue(dep, out var depInfo) && depInfo.CompatibleWithWin64Editor && enabledSet.Add(dep))
                {
                    queue.Enqueue(dep);
                }
            }
        }

        return descriptors.Where(d => enabledSet.Contains(d.Name)).ToList();
    }

    private static bool IsModuleBuiltForWin64Editor(JsonElement elem)
    {
        if (elem.TryGetProperty("Type", out var typeProp) && typeProp.GetString() is string modType)
        {
            if (modType.Equals("ServerOnly", StringComparison.OrdinalIgnoreCase) ||
                modType.Equals("Program", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!PassesAllowDenyList(elem, "PlatformAllowList", "WhitelistPlatforms", "PlatformDenyList", "BlacklistPlatforms", "Win64"))
            return false;

        if (!PassesAllowDenyList(elem, "TargetAllowList", "WhitelistTargets", "TargetDenyList", "BlacklistTargets", "Editor"))
            return false;

        if (!PassesAllowDenyList(elem, "TargetConfigurationAllowList", "WhitelistTargetConfigurations",
            "TargetConfigurationDenyList", "BlacklistTargetConfigurations", "Development"))
        {
            return false;
        }

        return true;
    }

    private static bool IsPluginCompatibleWithWin64Editor(JsonElement elem)
    {
        if (elem.TryGetProperty("NeverBuild", out var nb) && nb.ValueKind == JsonValueKind.True)
            return false;

        if (!PassesAllowDenyList(elem, "SupportedTargetPlatforms", null, null, null, "Win64"))
            return false;

        if (!PassesAllowDenyList(elem, "PlatformAllowList", "WhitelistPlatforms", "PlatformDenyList", "BlacklistPlatforms", "Win64"))
            return false;

        if (!PassesAllowDenyList(elem, "TargetAllowList", "WhitelistTargets", "TargetDenyList", "BlacklistTargets", "Editor"))
            return false;

        return true;
    }

    private static bool PassesAllowDenyList(
        JsonElement elem,
        string? allowProp,
        string? legacyAllowProp,
        string? denyProp,
        string? legacyDenyProp,
        string requiredValue)
    {
        foreach (var prop in new[] { allowProp, legacyAllowProp })
        {
            if (prop is null) continue;
            if (elem.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                bool matched = false;
                foreach (var item in arr.EnumerateArray())
                {
                    if (string.Equals(item.GetString(), requiredValue, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched) return false;
            }
        }

        foreach (var prop in new[] { denyProp, legacyDenyProp })
        {
            if (prop is null) continue;
            if (elem.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (string.Equals(item.GetString(), requiredValue, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Name of the global mutex Unreal Editor holds while Live Coding is enabled. UnrealBuildTool refuses to build
    /// any editor target of that engine while the mutex exists ("Unable to build while Live Coding is active").
    /// </summary>
    public static string LiveCodingMutexName(EngineInstall engine) =>
        "Global\\LiveCoding_" + Path.GetFullPath(engine.EditorExePath).Replace(':', '+').Replace('\\', '+').Replace('/', '+');

    public static bool IsLiveCodingLockHeld(EngineInstall engine)
    {
        try
        {
            if (Mutex.TryOpenExisting(LiveCodingMutexName(engine), out var m))
            {
                m.Dispose();
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // The mutex exists but belongs to another session or user: still blocks UBT.
            return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Lists every UnrealEditor.exe / UnrealEditor-Cmd.exe / LiveCodingConsole.exe process started from this
    /// engine's install, whatever project it has open. UBT blocks builds of ANY project on the same engine while
    /// one of them runs with Live Coding, so the build guard must look at all of them, not only the selected project.
    /// </summary>
    public static async Task<List<EngineProcessInfo>> GetEngineEditorProcessesAsync(EngineInstall engine)
    {
        var result = new List<EngineProcessInfo>();
        string[] names = { "UnrealEditor", "UnrealEditor-Cmd", "LiveCodingConsole" };
        if (!names.Any(n => Process.GetProcessesByName(n).Any()))
            return result;

        var engineBin = Path.GetFullPath(Path.Combine(engine.RootPath, "Engine")).TrimEnd('\\') + "\\";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='UnrealEditor.exe' OR Name='UnrealEditor-Cmd.exe' OR Name='LiveCodingConsole.exe'\\\" | ForEach-Object { \\\"$($_.ProcessId)|$($_.Name)|$($_.ExecutablePath)|$($_.CommandLine)\\\" }\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return result;
            var output = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = raw.Trim().Split('|', 4);
                if (parts.Length < 3 || !int.TryParse(parts[0], out int pid)) continue;
                var exe = parts[2];
                // Unknown path (access denied): keep it, a wrong guess only costs a prompt.
                bool sameEngine = string.IsNullOrWhiteSpace(exe) ||
                                  exe.StartsWith(engineBin, StringComparison.OrdinalIgnoreCase);
                if (!sameEngine) continue;
                result.Add(new EngineProcessInfo(pid, parts[1], parts.Length > 3 ? parts[3] : ""));
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// Detects which projects currently have an active UnrealEditor.exe process open.
    /// Zero-cost when no UnrealEditor.exe is running.
    /// </summary>
    public static async Task RefreshRunningEditorsAsync(IEnumerable<UnrealProject> projects)
    {
        var projList = projects.ToList();
        var runningProcs = Process.GetProcessesByName("UnrealEditor");
        bool anyRunning = runningProcs.Length > 0;
        foreach (var rp in runningProcs) rp.Dispose();
        if (!anyRunning)
        {
            foreach (var p in projList)
            {
                p.IsEditorRunning = false;
                p.RunningEditorPid = null;
            }
            return;
        }

        var cmdLines = new List<(int Pid, string CmdLine)>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='UnrealEditor.exe'\\\" | ForEach-Object { \\\"$($_.ProcessId)|$($_.CommandLine)\\\" }\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                var output = await proc.StandardOutput.ReadToEndAsync();
                await proc.WaitForExitAsync();
                foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var sep = line.IndexOf('|');
                    if (sep > 0 && int.TryParse(line[..sep].Trim(), out int pid))
                    {
                        cmdLines.Add((pid, line[(sep + 1)..].Trim()));
                    }
                }
            }
        }
        catch { }

        foreach (var proj in projList)
        {
            var normalizedForward = proj.UProjectPath.Replace('\\', '/');
            var match = cmdLines.FirstOrDefault(c =>
                c.CmdLine.Contains(proj.UProjectPath, StringComparison.OrdinalIgnoreCase) ||
                c.CmdLine.Contains(normalizedForward, StringComparison.OrdinalIgnoreCase) ||
                CommandLineContainsBareProjectFile(c.CmdLine, $"{proj.Name}.uproject"));

            if (match.Pid > 0)
            {
                proj.IsEditorRunning = true;
                proj.RunningEditorPid = match.Pid;
            }
            else
            {
                proj.IsEditorRunning = false;
                proj.RunningEditorPid = null;
            }
        }
    }

    /// <summary>
    /// Matches a bare <c>ProjectName.uproject</c> argument (no directory prefix) so sibling projects
    /// that share the same .uproject filename in different directories do not cross-match.
    /// </summary>
    private static bool CommandLineContainsBareProjectFile(string cmdLine, string fileName)
    {
        int idx = 0;
        while ((idx = cmdLine.IndexOf(fileName, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool validLeft = idx == 0 || cmdLine[idx - 1] is '"' or ' ';
            int after = idx + fileName.Length;
            bool validRight = after == cmdLine.Length || cmdLine[after] is '"' or ' ';
            if (validLeft && validRight)
                return true;
            idx += fileName.Length;
        }
        return false;
    }

    private static string? FindThumbnail(string projectDir, string projectName)
    {
        string[] candidates =
        {
            Path.Combine(projectDir, $"{projectName}.png"),
            Path.Combine(projectDir, "Saved", "AutoScreenshot.png"),
            Path.Combine(projectDir, $"{projectName}.jpg")
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        try
        {
            return Directory.EnumerateFiles(projectDir, "*.png", SearchOption.TopDirectoryOnly).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}
