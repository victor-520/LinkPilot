using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace LinkPilot.Core;

/// <summary>
/// 从已保存路径、运行进程、安装登记和应用包发现的程序快照
/// </summary>
/// <param name="Path">程序完整路径</param>
/// <param name="Name">程序显示名称</param>
/// <param name="Running">扫描时是否正在运行</param>
/// <param name="Source">发现该程序的来源说明</param>
public sealed record DiscoveredApp(string Path, string Name, bool Running, string Source);

/// <summary>
/// 软件扫描结果、跳过数量、组件分组和不完整软件标识集合
/// </summary>
/// <param name="Apps">发现的独立程序</param>
/// <param name="Skipped">无法读取或无效的来源数量</param>
/// <param name="Software">按安装身份归组的软件</param>
/// <param name="Installations">当前有效的软件安装登记</param>
/// <param name="Incomplete">组件目录未能完整扫描的软件标识</param>
public sealed record ScanResult(
    List<DiscoveredApp> Apps,
    int Skipped,
    List<SoftwareGroup> Software,
    List<SoftwareInstallation> Installations,
    HashSet<string> Incomplete
);

/// <summary>
/// 发现本机程序并根据已登记的专属目录构建软件组件分组
/// </summary>
public static class Scanner
{
    #region 软件发现与组件扫描
    /// <summary>
    /// 扫描本机运行程序和安装登记，并扩展请求软件的专属目录
    /// </summary>
    /// <param name="saved">已保存或手动添加的精确程序路径</param>
    /// <param name="expanded">需要继续扫描组件的已登记软件</param>
    /// <param name="registeredOnly">是否只接受调用方已登记的软件目录</param>
    /// <returns>程序、软件分组、安装登记和不完整状态快照</returns>
    public static ScanResult Scan(
        IEnumerable<string> saved,
        IEnumerable<SoftwareInstallation>? expanded = null,
        bool registeredOnly = false
    )
    {
        var apps = new Dictionary<string, DiscoveredApp>(StringComparer.OrdinalIgnoreCase);
        var installations = new List<SoftwareInstallation>();
        var registeredPaths = new List<string>();
        var requested = (expanded ?? []).ToList();
        var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skipped = 0;
        void Add(string? path, string source, bool running = false)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                path = Policy.Normalize(path);
                if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return;
                if (!File.Exists(path) || Linked(path))
                    return;
                if (apps.TryGetValue(path, out var previous))
                {
                    apps[path] = previous with
                    {
                        Running = previous.Running || running,
                        Source = previous.Source + " / " + source,
                    };
                    return;
                }
                string? name = null;
                try
                {
                    name = FileVersionInfo.GetVersionInfo(path).FileDescription;
                }
                catch
                {
                    skipped++;
                }
                apps[path] = new DiscoveredApp(
                    path,
                    string.IsNullOrWhiteSpace(name)
                        ? System.IO.Path.GetFileNameWithoutExtension(path)
                        : name,
                    running,
                    source
                );
            }
            catch
            {
                skipped++;
            }
        }
        foreach (var path in saved)
            Add(path, "已保存规则/手动添加");
        foreach (var installation in requested)
            Add(installation.MainPath, "已保存软件");
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    Add(process.MainModule?.FileName, "运行进程", true);
                }
                catch
                {
                    skipped++;
                }
            }
        }
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var paths = root.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"
                );
                foreach (var key in paths?.GetSubKeyNames() ?? [])
                {
                    using var sub = paths!.OpenSubKey(key);
                    var executable = Executable(sub?.GetValue("") as string);
                    Add(executable, "App Paths");
                    if (executable != null)
                        registeredPaths.Add(executable);
                }
                using var uninstall = root.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
                );
                foreach (var key in uninstall?.GetSubKeyNames() ?? [])
                {
                    using var sub = uninstall!.OpenSubKey(key);
                    try
                    {
                        var icon = Executable(sub?.GetValue("DisplayIcon") as string);
                        Add(icon, "卸载注册表 DisplayIcon");
                        if (icon == null || !File.Exists(icon))
                            continue;
                        var rootPath = sub?.GetValue("InstallLocation") as string;
                        if (string.IsNullOrWhiteSpace(rootPath))
                            rootPath = System.IO.Path.GetDirectoryName(icon);
                        rootPath = Policy.Normalize(rootPath!);
                        if (
                            !SoftwareCatalog.SafeRoot(rootPath)
                            || !SoftwareCatalog.ContainsPath(rootPath, icon)
                        )
                            continue;
                        var id = "install:" + hive + ":" + key;
                        var displayName = sub?.GetValue("DisplayName") as string;
                        if (
                            !installations.Any(x =>
                                x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
                            )
                        )
                            installations.Add(
                                new(
                                    id,
                                    displayName
                                        ?? apps.GetValueOrDefault(icon)?.Name
                                        ?? System.IO.Path.GetFileNameWithoutExtension(icon),
                                    icon,
                                    [rootPath]
                                )
                            );
                    }
                    catch
                    {
                        skipped++;
                    }
                }
            }
            catch
            {
                skipped++;
            }
        }
        foreach (var executable in registeredPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var owners = installations
                .Where(x => x.Roots.Any(r => SoftwareCatalog.ContainsPath(r, executable)))
                .ToList();
            if (owners.Count == 1)
            {
                var owner = owners[0];
                if (
                    System
                        .IO.Path.GetFileName(owner.MainPath)
                        .Equals(
                            System.IO.Path.GetFileName(executable),
                            StringComparison.OrdinalIgnoreCase
                        )
                )
                    installations[installations.IndexOf(owner)] = owner with
                    {
                        MainPath = executable,
                    };
                continue;
            }
            var rootPath = System.IO.Path.GetDirectoryName(executable)!;
            if (owners.Count != 0 || !SoftwareCatalog.SafeRoot(rootPath))
                continue;
            installations.Add(
                new(
                    "path:" + rootPath.ToUpperInvariant(),
                    apps.GetValueOrDefault(executable)?.Name
                        ?? System.IO.Path.GetFileNameWithoutExtension(executable),
                    executable,
                    [rootPath]
                )
            );
        }
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type != null)
            {
                dynamic policy = Activator.CreateInstance(type)!;
                try
                {
                    dynamic rules = policy.Rules;
                    try
                    {
                        foreach (dynamic rule in rules)
                        {
                            try
                            {
                                Add((string?)rule.ApplicationName, "已有防火墙规则");
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(rule);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(rules);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(policy);
                }
            }
        }
        catch
        {
            skipped++;
        }

        // 服务可由系统独立启动，不能只依赖 UI 进程的子进程关系。
        try
        {
            using var services = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services"
            );
            foreach (var key in services?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var service = services!.OpenSubKey(key);
                    Add(Executable(service?.GetValue("ImagePath") as string), "服务登记");
                }
                catch
                {
                    skipped++;
                }
            }
        }
        catch
        {
            skipped++;
        }

        try
        {
            using var packagesKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"
            );
            foreach (var key in packagesKey?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var packageKey = packagesKey!.OpenSubKey(key);
                    if (
                        packageKey?.GetValue("PackageRootFolder") is not string rootPath
                        || !Directory.Exists(rootPath)
                        || Linked(rootPath)
                    )
                        continue;
                    using var reader = XmlReader.Create(
                        System.IO.Path.Combine(rootPath, "AppxManifest.xml"),
                        new XmlReaderSettings
                        {
                            DtdProcessing = DtdProcessing.Prohibit,
                            XmlResolver = null,
                        }
                    );
                    var manifest = XDocument.Load(reader);
                    foreach (
                        var application in manifest
                            .Descendants()
                            .Where(x => x.Name.LocalName == "Application")
                    )
                        if (
                            application.Attribute("Executable")?.Value is string relative
                            && !System.IO.Path.IsPathRooted(relative)
                        )
                        {
                            var executable = System.IO.Path.GetFullPath(
                                System.IO.Path.Combine(rootPath, relative)
                            );
                            if (SoftwareCatalog.ContainsPath(rootPath, executable))
                                Add(executable, "当前用户应用包");
                        }
                }
                catch
                {
                    skipped++;
                }
            }
        }
        catch
        {
            skipped++;
        }
        var packages = SoftwareCatalog.PackageInstallations(
            apps.Values,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        );
        foreach (var package in packages)
        {
            installations.RemoveAll(x =>
                x.Roots.Any(r =>
                    package.Roots.Any(p =>
                        Policy.SamePath(r, p) || SoftwareCatalog.ContainsPath(p, r)
                    )
                )
            );
            installations.Add(package);
        }
        foreach (var old in requested)
        {
            // 活跃安装信息优先；有明确的旧软件身份时延续身份，避免退回单 EXE 行。
            if (!installations.Any(x => x.Id.Equals(old.Id, StringComparison.OrdinalIgnoreCase)))
            {
                if (registeredOnly || old.Id.StartsWith("exe:", StringComparison.OrdinalIgnoreCase))
                    continue;
                installations.Add(old);
            }
        }
        // 服务模式把实际核心复制到受保护的 ProgramData；仅凭安装目录无法完成整组发现。
        foreach (var installation in installations.ToList())
        {
            if (
                !System
                    .IO.Path.GetFileName(installation.MainPath)
                    .Equals("clash-verge.exe", StringComparison.OrdinalIgnoreCase)
            )
                continue;
            try
            {
                using var service = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\clash_verge_service"
                );
                var servicePath = Executable(service?.GetValue("ImagePath") as string);
                if (servicePath == null)
                    continue;
                var resource = System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(installation.MainPath)!,
                    "resources",
                    "clash-verge-service.exe"
                );
                if (Linked(resource) || Linked(servicePath))
                    throw new IOException("Clash 服务文件是链接。");
                using var original = File.OpenRead(resource);
                using var copy = File.OpenRead(servicePath);
                var identical = CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(original),
                    SHA256.HashData(copy)
                );
                var associated = SoftwareCatalog.WithClashService(
                    installation,
                    servicePath,
                    identical
                );
                if (associated == installation)
                    throw new IOException("Clash 服务副本或目录布局无法确认。");
                installations[installations.IndexOf(installation)] = associated;
            }
            catch
            {
                skipped++;
                if (
                    requested.Any(x =>
                        x.Id.Equals(installation.Id, StringComparison.OrdinalIgnoreCase)
                    )
                )
                    incomplete.Add(installation.Id);
            }
        }
        foreach (var request in requested)
        {
            var installation = installations.FirstOrDefault(x =>
                x.Id.Equals(request.Id, StringComparison.OrdinalIgnoreCase)
            );
            if (installation == null)
                continue;
            foreach (var rootPath in installation.Roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!SoftwareCatalog.SafeRoot(rootPath))
                        throw new IOException("目录不是软件专属目录。");
                    var exclusions = installations
                        .Where(x =>
                            !x.Id.Equals(installation.Id, StringComparison.OrdinalIgnoreCase)
                        )
                        .SelectMany(x => x.Roots)
                        .Where(x => SoftwareCatalog.ContainsPath(rootPath, x))
                        .ToList();
                    foreach (var path in EnumerateComponents(rootPath, exclusions))
                        Add(path, "软件专属目录");
                }
                catch
                {
                    skipped++;
                    incomplete.Add(request.Id);
                }
            }
        }
        var ordered = apps
            .Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return new(
            ordered,
            skipped,
            SoftwareCatalog.Group(ordered, installations),
            installations,
            incomplete
        );
    }

    /// <summary>
    /// 仅遍历已确认软件的专属目录，跳过链接；不可读或超过上限时由调用方标记不完整，禁止冒充整组成功
    /// </summary>
    private static IEnumerable<string> EnumerateComponents(
        string root,
        IReadOnlyList<string> exclusions
    )
    {
        if (MissingDirectory(root))
            yield break;
        if (Linked(root))
            throw new IOException("软件目录是链接，已跳过。");
        var pending = new Stack<string>();
        pending.Push(root);
        int files = 0,
            directories = 0;
        while (pending.TryPop(out var directory))
        {
            if (++directories > 8192)
                throw new IOException("软件目录数量超过扫描上限。");
            foreach (var path in Directory.EnumerateFiles(directory, "*.exe"))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (++files > 4096)
                    throw new IOException("软件组件数量超过扫描上限。");
                yield return path;
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
                if (
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0
                    && !exclusions.Any(x => Policy.SamePath(x, child))
                )
                    pending.Push(child);
        }
    }

    /// <summary>
    /// 仅解析登记值中的 EXE 路径，不执行命令，也不把参数或图标索引视作路径
    /// </summary>
    private static string? Executable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = Environment.ExpandEnvironmentVariables(value.Trim());
        if (value.StartsWith('"'))
        {
            var close = value.IndexOf('"', 1);
            return close > 1 && value[1..close].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? Policy.Normalize(value[1..close])
                : null;
        }
        var end = value.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return end >= 0 ? Policy.Normalize(value[..(end + 4)]) : null;
    }

    /// <summary>
    /// 判断路径是否经过目录联接或符号链接，避免扫描越出已登记目录
    /// </summary>
    /// <param name="path">待检查的文件或目录路径</param>
    /// <returns>路径链中存在联接或符号链接时返回 <see langword="true"/></returns>
    private static bool Linked(string path)
    {
        FileSystemInfo? current = new FileInfo(path);
        while (current != null)
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;
            current = current is FileInfo file ? file.Directory : ((DirectoryInfo)current).Parent;
        }
        return false;
    }

    /// <summary>
    /// 检查目录不存在或无法访问，以便将对应扫描登记标记为不完整
    /// </summary>
    /// <param name="path">待检查的目录路径</param>
    /// <returns>目录缺失或无法安全确认时返回 <see langword="true"/></returns>
    private static bool MissingDirectory(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) == 0;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
    }
    #endregion
}
