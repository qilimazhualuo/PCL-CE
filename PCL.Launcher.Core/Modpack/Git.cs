using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LibGit2Sharp;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.IO;
using PCL.Core.UI;
using static PCL.Loading;

namespace PCL;

public static partial class Modpack
{
    private static readonly string[] GitSyncIgnoredPrefixes =
    [
        "saves/",
        "logs/",
        "crash-reports/",
        "screenshots/",
        "pcl/",
        "natives/",
        ".git/"
    ];

    private static readonly string[] GitSyncIgnoredFileNames =
    [
        ".ds_store",
        "thumbs.db"
    ];

    /// <summary>判断文本是否为可用的 Git 远程地址（公开 HTTPS / SSH）。</summary>
    public static bool TryParseGitRemoteUrl(string? text, out string remoteUrl)
    {
        remoteUrl = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var candidate = text.Trim();
        if (candidate.Contains('\n') || candidate.Contains('\r'))
        {
            var lines = candidate
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length == 0)
                return false;
            candidate = lines[0];
        }

        candidate = candidate.Trim().Trim('<', '>', '"', '\'');
        if (candidate.StartsWith("git clone ", StringComparison.OrdinalIgnoreCase))
            candidate = candidate["git clone ".Length..].Trim();

        if (GitSshRemoteRegex().IsMatch(candidate))
        {
            remoteUrl = candidate;
            return true;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme is not ("http" or "https" or "git" or "ssh"))
            return false;

        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        remoteUrl = candidate;
        return true;
    }

    /// <summary>从本地文本文件读取 Git 地址；成功则返回 true。</summary>
    public static bool TryReadGitRemoteFromTextFile(string filePath, out string remoteUrl)
    {
        remoteUrl = "";
        try
        {
            if (!File.Exists(filePath))
                return false;
            var info = new FileInfo(filePath);
            if (info.Length is <= 0 or > 4096)
                return false;
            var text = File.ReadAllText(filePath);
            return TryParseGitRemoteUrl(text, out remoteUrl);
        }
        catch (Exception ex)
        {
            LauncherCommon.Log(ex, $"[ModPack] 读取 Git 地址文本失败：{filePath}");
            return false;
        }
    }

    /// <summary>从 Git 远程地址安装整合包。必须在工作线程执行。</summary>
    public static LoaderCombo<string> ModpackInstallFromGit(
        string remoteUrl,
        string? instanceName = null)
    {
        RestrictedFeatures.ThrowIfRestricted("modpack-install");
        if (!TryParseGitRemoteUrl(remoteUrl, out var normalizedRemote))
            throw new Exception(Lang.Text("Minecraft.Download.Modpack.Git.InvalidUrl"));

        _ValidateModpackTargetPath(instanceName);
        var defaultName = _GuessInstanceNameFromRemote(normalizedRemote);
        instanceName = _ResolveModpackInstanceName(instanceName, defaultName);

        var versionFolder =
            Path.Combine(GameFolders.mcFolderSelected!, "versions", instanceName)
            + Path.DirectorySeparatorChar;
        if (Directory.Exists(versionFolder)
            && Directory.EnumerateFileSystemEntries(versionFolder).Any())
        {
            LauncherUi.Interaction?.ShowHint(
                Lang.Text("Minecraft.Download.Modpack.Git.InstanceExists", instanceName),
                NotificationType.Error);
            throw new CancelledException();
        }

        var loaderIdentifier = $"Modpack:Git:{instanceName}";
        if (loaderTaskbar.Any(loaderItem => loaderItem.Identifier == loaderIdentifier))
        {
            LauncherUi.Interaction?.ShowHint(
                Lang.Text("Minecraft.Download.Modpack.Installing"),
                NotificationType.Error);
            throw new CancelledException();
        }

        var installContext = new GitModpackInstallContext(
            normalizedRemote,
            instanceName,
            versionFolder);

        var loader = new LoaderCombo<string>(
            Lang.Text("Minecraft.Download.Modpack.Git.Task.Install", instanceName),
            [
                new LoaderTask<string, int>(
                    Lang.Text("Minecraft.Download.Modpack.Git.Stage.Clone"),
                    task => _CloneGitModpackCache(installContext, task))
                {
                    ProgressWeight = 8d
                },
                new LoaderTask<string, int>(
                    Lang.Text("Minecraft.Download.Modpack.Git.Stage.Prepare"),
                    task => _MaterializeGitModpackInstance(installContext, task))
                {
                    ProgressWeight = 4d
                }
            ])
        {
            OnStateChanged = ModpackUi.OnInstallStateChanged,
            DisplayNameFactory = () => Lang.Text(
                "Minecraft.Download.Modpack.Git.Task.Install",
                instanceName),
            Identifier = loaderIdentifier
        };
        loader.Start(versionFolder);
        LoaderTaskbarAdd(loader);
        CompUi.Current?.RefreshDownloadButton();
        LauncherCommon.RunInUi(CompNavigation.ShowTaskManager);
        return loader;
    }

    /// <summary>启动前同步 Git 整合包；无 Git 元数据则跳过。网络失败只提示，不阻断启动。</summary>
    public static void SyncGitModpackBeforeLaunch(McInstance instance)
    {
        var versionFolder = instance.PathInstance;
        var remote = States.Instance.GitRemote[versionFolder];
        if (string.IsNullOrWhiteSpace(remote))
            return;

        try
        {
            if (!TryParseGitRemoteUrl(remote, out var normalizedRemote))
            {
                LauncherCommon.Log($"[ModPack] Git 远程地址无效，跳过同步：{remote}");
                return;
            }

            var branch = States.Instance.GitBranch[versionFolder];
            var previousCommit = States.Instance.GitCommit[versionFolder];
            var cachePath = _GetGitModpackCachePath(normalizedRemote);
            if (!Repository.IsValid(cachePath))
            {
                LauncherCommon.Log($"[ModPack] Git 缓存不存在，重新克隆：{cachePath}");
                _CloneOrOpenGitCache(normalizedRemote, cachePath, branch, null);
            }

            using var repository = new Repository(cachePath);
            _EnsureGitRemote(repository, normalizedRemote);
            _FetchGitRepository(repository);

            var targetBranch = _ResolveGitBranch(repository, branch);
            var remoteTip = _GetRemoteTip(repository, targetBranch)
                ?? throw new Exception(Lang.Text("Minecraft.Download.Modpack.Git.RemoteTipMissing"));

            if (string.Equals(previousCommit, remoteTip.Sha, StringComparison.OrdinalIgnoreCase))
            {
                LauncherCommon.Log($"[ModPack] Git 整合包已是最新：{remoteTip.Sha[..7]}");
                return;
            }

            repository.Reset(ResetMode.Hard, remoteTip);

            var contentRoot = _ResolveGitContentRoot(cachePath);
            if (!string.IsNullOrEmpty(previousCommit)
                && repository.Lookup<Commit>(previousCommit) is { } oldCommit)
            {
                _ApplyGitTreeChanges(
                    repository,
                    oldCommit.Tree,
                    remoteTip.Tree,
                    cachePath,
                    contentRoot,
                    versionFolder);
            }
            else
            {
                _MirrorGitContentToInstance(cachePath, contentRoot, versionFolder);
            }

            _EnsureVersionJsonFileName(versionFolder, instance.Name);
            _EnsureGitModpackIndieSetup(versionFolder);

            States.Instance.GitBranch[versionFolder] = targetBranch;
            States.Instance.GitCommit[versionFolder] = remoteTip.Sha;
            States.Instance.ModpackVersion[versionFolder] = remoteTip.Sha[..7];
            States.Instance.ModpackSource[versionFolder] = "Git";

            LauncherUi.Interaction?.ShowHint(
                Lang.Text("Minecraft.Launch.GitPack.Updated", remoteTip.Sha[..7]),
                NotificationType.Info);
            LauncherCommon.Log(
                $"[ModPack] Git 整合包已更新：{previousCommit} → {remoteTip.Sha}");
        }
        catch (Exception ex)
        {
            LauncherCommon.Log(ex, "[ModPack] Git 整合包启动同步失败");
            LauncherUi.Interaction?.ShowHint(
                Lang.Text("Minecraft.Launch.GitPack.SyncFailed", ex.Message),
                NotificationType.Error);
        }
    }

    private static void _CloneGitModpackCache(
        GitModpackInstallContext context,
        LoaderTask<string, int> task)
    {
        task.Progress = 0.05d;
        var cachePath = _GetGitModpackCachePath(context.RemoteUrl);
        context.CachePath = cachePath;
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);

        if (Repository.IsValid(cachePath))
        {
            LauncherCommon.Log($"[ModPack] 复用 Git 缓存：{cachePath}");
            using var repository = new Repository(cachePath);
            _EnsureGitRemote(repository, context.RemoteUrl);
            _FetchGitRepository(repository);
            var branchName = _ResolveGitBranch(repository, null);
            var tip = _GetRemoteTip(repository, branchName)
                ?? repository.Head.Tip;
            repository.Reset(ResetMode.Hard, tip);
            context.BranchName = branchName;
            context.CommitSha = tip.Sha;
        }
        else
        {
            if (Directory.Exists(cachePath))
                Directories.DeleteDirectory(cachePath);

            LauncherCommon.Log($"[ModPack] 克隆 Git 整合包：{context.RemoteUrl} → {cachePath}");
            var cloneOptions = new CloneOptions
            {
                Checkout = true,
                RecurseSubmodules = false
            };
            cloneOptions.FetchOptions.Depth = 1;
            Repository.Clone(context.RemoteUrl, cachePath, cloneOptions);

            using var repository = new Repository(cachePath);
            context.BranchName = _ResolveGitBranch(repository, repository.Head.FriendlyName);
            context.CommitSha = repository.Head.Tip.Sha;
        }

        context.ContentRoot = _ResolveGitContentRoot(cachePath);
        task.Progress = 1d;
    }

    private static void _MaterializeGitModpackInstance(
        GitModpackInstallContext context,
        LoaderTask<string, int> task)
    {
        task.Progress = 0.05d;
        Directory.CreateDirectory(context.VersionFolder);

        _MirrorGitContentToInstance(
            context.CachePath!,
            context.ContentRoot!,
            context.VersionFolder);
        task.Progress = 0.7d;

        _EnsureVersionJsonFileName(context.VersionFolder, context.InstanceName);
        if (!_HasVersionJson(context.VersionFolder, context.InstanceName))
            throw new Exception(Lang.Text("Minecraft.Download.Modpack.Git.MissingVersionJson"));

        _EnsureGitModpackIndieSetup(context.VersionFolder);
        _EnsureDefaultGitIgnore(context.VersionFolder);

        States.Instance.GitRemote[context.VersionFolder] = context.RemoteUrl;
        States.Instance.GitBranch[context.VersionFolder] = context.BranchName ?? "";
        States.Instance.GitCommit[context.VersionFolder] = context.CommitSha ?? "";
        States.Instance.ModpackSource[context.VersionFolder] = "Git";
        States.Instance.ModpackVersion[context.VersionFolder] =
            string.IsNullOrEmpty(context.CommitSha) ? "" : context.CommitSha[..7];
        States.Instance.ModpackId[context.VersionFolder] = "";

        task.Progress = 1d;
        LauncherCommon.Log(
            $"[ModPack] Git 整合包已安装：{context.InstanceName} @ {context.CommitSha}");
    }

    private static void _CloneOrOpenGitCache(
        string remoteUrl,
        string cachePath,
        string? branch,
        LoaderTask<string, int>? task)
    {
        if (Repository.IsValid(cachePath))
            return;

        if (Directory.Exists(cachePath))
            Directories.DeleteDirectory(cachePath);

        var cloneOptions = new CloneOptions
        {
            Checkout = true,
            RecurseSubmodules = false,
            BranchName = string.IsNullOrWhiteSpace(branch) ? null : branch
        };
        cloneOptions.FetchOptions.Depth = 1;
        Repository.Clone(remoteUrl, cachePath, cloneOptions);
        task?.Progress = 0.5d;
    }

    private static void _EnsureGitRemote(Repository repository, string remoteUrl)
    {
        if (repository.Network.Remotes["origin"] is null)
        {
            repository.Network.Remotes.Add("origin", remoteUrl);
            return;
        }

        if (!string.Equals(
                repository.Network.Remotes["origin"].Url,
                remoteUrl,
                StringComparison.OrdinalIgnoreCase))
        {
            repository.Network.Remotes.Update("origin", updater => updater.Url = remoteUrl);
        }
    }

    private static void _FetchGitRepository(Repository repository)
    {
        var refSpecs = repository.Network.Remotes["origin"].FetchRefSpecs
            .Select(spec => spec.Specification);
        Commands.Fetch(
            repository,
            "origin",
            refSpecs,
            new FetchOptions
            {
                TagFetchMode = TagFetchMode.None,
                Depth = 1
            },
            null);
    }

    private static string _ResolveGitBranch(Repository repository, string? preferredBranch)
    {
        if (!string.IsNullOrWhiteSpace(preferredBranch)
            && preferredBranch is not ("HEAD" or "(no branch)"))
        {
            var local = repository.Branches[preferredBranch];
            if (local is not null)
                return preferredBranch;

            var remote = repository.Branches[$"origin/{preferredBranch}"];
            if (remote is not null)
                return preferredBranch;
        }

        if (repository.Head is { IsTracking: true, FriendlyName: { Length: > 0 } headName }
            && headName is not ("HEAD" or "(no branch)"))
            return headName;

        var remoteMain = repository.Branches["origin/main"] ?? repository.Branches["origin/master"];
        if (remoteMain is not null)
            return remoteMain.FriendlyName.StartsWith("origin/")
                ? remoteMain.FriendlyName["origin/".Length..]
                : remoteMain.FriendlyName;

        var firstLocal = repository.Branches.FirstOrDefault(branch => !branch.IsRemote);
        if (firstLocal is not null)
            return firstLocal.FriendlyName;

        var firstRemote = repository.Branches.FirstOrDefault(branch => branch.IsRemote);
        if (firstRemote is not null)
        {
            var name = firstRemote.FriendlyName;
            return name.StartsWith("origin/") ? name["origin/".Length..] : name;
        }

        return "main";
    }

    private static Commit? _GetRemoteTip(Repository repository, string branchName)
    {
        var remoteBranch = repository.Branches[$"origin/{branchName}"];
        if (remoteBranch?.Tip is not null)
            return remoteBranch.Tip;

        var localBranch = repository.Branches[branchName];
        return localBranch?.Tip ?? repository.Head.Tip;
    }

    private static void _ApplyGitTreeChanges(
        Repository repository,
        Tree oldTree,
        Tree newTree,
        string cachePath,
        string contentRoot,
        string versionFolder)
    {
        var changes = repository.Diff.Compare<TreeChanges>(oldTree, newTree);
        var contentPrefix = _GetContentPrefix(cachePath, contentRoot);

        foreach (var change in changes)
        {
            if (!_TryMapRepoPathToInstanceRelative(
                    change.Path,
                    contentPrefix,
                    out var relativePath))
                continue;
            if (_IsGitSyncIgnoredPath(relativePath))
                continue;

            var targetPath = Path.Combine(
                versionFolder,
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            switch (change.Status)
            {
                case ChangeKind.Deleted:
                    if (File.Exists(targetPath))
                        File.Delete(targetPath);
                    break;
                case ChangeKind.Renamed:
                    if (!string.IsNullOrEmpty(change.OldPath)
                        && _TryMapRepoPathToInstanceRelative(
                            change.OldPath,
                            contentPrefix,
                            out var oldRelative)
                        && !_IsGitSyncIgnoredPath(oldRelative))
                    {
                        var oldTarget = Path.Combine(
                            versionFolder,
                            oldRelative.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(oldTarget))
                            File.Delete(oldTarget);
                    }

                    _CopyGitFileToInstance(cachePath, change.Path, targetPath);
                    break;
                default:
                    _CopyGitFileToInstance(cachePath, change.Path, targetPath);
                    break;
            }
        }
    }

    private static void _MirrorGitContentToInstance(
        string cachePath,
        string contentRoot,
        string versionFolder)
    {
        foreach (var filePath in Directory.EnumerateFiles(
                     contentRoot,
                     "*",
                     SearchOption.AllDirectories))
        {
            var relativePath = Path
                .GetRelativePath(contentRoot, filePath)
                .Replace('\\', '/');
            if (_IsGitSyncIgnoredPath(relativePath))
                continue;

            var targetPath = Path.Combine(
                versionFolder,
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            var targetDirectory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDirectory))
                Directory.CreateDirectory(targetDirectory);
            File.Copy(filePath, targetPath, true);
        }
    }

    private static void _CopyGitFileToInstance(
        string cachePath,
        string repoRelativePath,
        string targetPath)
    {
        var sourcePath = Path.Combine(
            cachePath,
            repoRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(sourcePath))
            return;

        var targetDirectory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetDirectory))
            Directory.CreateDirectory(targetDirectory);
        File.Copy(sourcePath, targetPath, true);
    }

    private static bool _TryMapRepoPathToInstanceRelative(
        string repoPath,
        string contentPrefix,
        out string relativePath)
    {
        relativePath = "";
        var normalized = repoPath.Replace('\\', '/');
        if (string.IsNullOrEmpty(contentPrefix))
        {
            relativePath = normalized;
            return true;
        }

        if (!normalized.StartsWith(contentPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        relativePath = normalized[contentPrefix.Length..];
        return relativePath.Length > 0;
    }

    private static string _GetContentPrefix(string cachePath, string contentRoot)
    {
        if (Files.ArePathsEqual(cachePath, contentRoot))
            return "";

        var relative = Path
            .GetRelativePath(cachePath, contentRoot)
            .Replace('\\', '/')
            .Trim('/');
        return string.IsNullOrEmpty(relative) ? "" : relative + "/";
    }

    private static string _ResolveGitContentRoot(string cachePath)
    {
        if (_LooksLikeGitInstanceRoot(cachePath))
            return cachePath;

        var childDirectories = Directory
            .GetDirectories(cachePath)
            .Where(path => !Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (childDirectories.Length == 1 && _LooksLikeGitInstanceRoot(childDirectories[0]))
            return childDirectories[0];

        return cachePath;
    }

    private static bool _LooksLikeGitInstanceRoot(string path)
    {
        if (Directory.Exists(Path.Combine(path, "mods"))
            || Directory.Exists(Path.Combine(path, "config"))
            || Directory.Exists(Path.Combine(path, "datapacks"))
            || File.Exists(Path.Combine(path, "modrinth.index.json"))
            || File.Exists(Path.Combine(path, "manifest.json"))
            || File.Exists(Path.Combine(path, "modpack.json"))
            || File.Exists(Path.Combine(path, "mmc-pack.json")))
            return true;

        return Directory
            .EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly)
            .Any(_LooksLikeVersionJsonFile);
    }

    private static bool _LooksLikeVersionJsonFile(string jsonPath)
    {
        var fileName = Path.GetFileName(jsonPath);
        if (fileName.Equals("modrinth.index.json", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("modpack.json", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("mmc-pack.json", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("mcbbs.packmeta", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
            if (root is null)
                return false;
            return root.ContainsKey("libraries")
                || root.ContainsKey("inheritsFrom")
                || root.ContainsKey("minecraftArguments")
                || root.ContainsKey("arguments")
                || root.ContainsKey("mainClass");
        }
        catch
        {
            return false;
        }
    }

    private static void _EnsureVersionJsonFileName(string versionFolder, string instanceName)
    {
        var expectedJson = Path.Combine(versionFolder, $"{instanceName}.json");
        if (File.Exists(expectedJson))
        {
            var expectedJar = Path.Combine(versionFolder, $"{instanceName}.jar");
            if (!File.Exists(expectedJar))
            {
                var sourceJar = Directory
                    .EnumerateFiles(versionFolder, "*.jar", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(path =>
                        !Path.GetFileName(path).Equals(
                            $"{instanceName}.jar",
                            StringComparison.OrdinalIgnoreCase));
                if (sourceJar is not null)
                    File.Copy(sourceJar, expectedJar, true);
            }

            return;
        }

        var candidateJson = Directory
            .EnumerateFiles(versionFolder, "*.json", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(_LooksLikeVersionJsonFile);
        if (candidateJson is null)
            return;

        File.Copy(candidateJson, expectedJson, true);
        var candidateJar = Path.ChangeExtension(candidateJson, ".jar");
        if (File.Exists(candidateJar))
        {
            var expectedJar = Path.Combine(versionFolder, $"{instanceName}.jar");
            File.Copy(candidateJar, expectedJar, true);
        }
    }

    private static bool _HasVersionJson(string versionFolder, string instanceName)
    {
        return File.Exists(Path.Combine(versionFolder, $"{instanceName}.json"));
    }

    private static void _EnsureGitModpackIndieSetup(string versionFolder)
    {
        var setupPath = Path.Combine(versionFolder, "PCL", "Setup.ini");
        Directory.CreateDirectory(Path.Combine(versionFolder, "PCL"));
        Ini.Write(setupPath, "VersionArgumentIndie", "1");
        Ini.Write(setupPath, "VersionArgumentIndieV2", true.ToString());
    }

    private static void _EnsureDefaultGitIgnore(string versionFolder)
    {
        var ignorePath = Path.Combine(versionFolder, ".gitignore");
        if (File.Exists(ignorePath))
            return;

        const string content =
            """
            # PCL CE Git 整合包默认忽略：用户数据与启动器私货不随仓库走
            /saves/
            /logs/
            /crash-reports/
            /screenshots/
            /PCL/
            /natives/
            *.log
            .DS_Store
            Thumbs.db
            hs_err_pid*
            """;
        File.WriteAllText(ignorePath, content.Replace("\r\n", "\n") + "\n", Encoding.UTF8);
    }

    private static bool _IsGitSyncIgnoredPath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(normalized))
            return true;

        var fileName = Path.GetFileName(normalized);
        if (GitSyncIgnoredFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
            return true;

        if (normalized.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var prefix in GitSyncIgnoredPrefixes)
        {
            if (normalized.Equals(prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string _GetGitModpackCachePath(string remoteUrl)
    {
        var hash = Convert
            .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remoteUrl.Trim().ToLowerInvariant())))
            .ToLowerInvariant();
        return Path.Combine(Paths.SharedLocalData, "GitModpacks", hash[..16]);
    }

    private static string _GuessInstanceNameFromRemote(string remoteUrl)
    {
        try
        {
            if (GitSshRemoteRegex().Match(remoteUrl) is { Success: true } sshMatch)
            {
                var sshName = Path.GetFileNameWithoutExtension(sshMatch.Groups["repo"].Value);
                if (LauncherCommon.IsValidInstanceName(sshName))
                    return sshName;
            }

            if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri))
            {
                var last = uri.AbsolutePath.Trim('/').Split('/').LastOrDefault() ?? "";
                var name = Path.GetFileNameWithoutExtension(last);
                if (LauncherCommon.IsValidInstanceName(name))
                    return name;
            }
        }
        catch (Exception ex)
        {
            LauncherCommon.Log(ex, "[ModPack] 从 Git 地址推断实例名失败");
        }

        return "";
    }

    [GeneratedRegex(
        @"^git@(?<host>[^:]+):(?<repo>.+?)(?:\.git)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitSshRemoteRegex();

    private sealed class GitModpackInstallContext(
        string remoteUrl,
        string instanceName,
        string versionFolder)
    {
        public string RemoteUrl { get; } = remoteUrl;
        public string InstanceName { get; } = instanceName;
        public string VersionFolder { get; } = versionFolder;
        public string? CachePath { get; set; }
        public string? ContentRoot { get; set; }
        public string? BranchName { get; set; }
        public string? CommitSha { get; set; }
    }
}
