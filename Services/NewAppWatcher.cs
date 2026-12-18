using System.IO;
using System.Windows.Threading;
using QuickPanel.ViewModels;

namespace QuickPanel.Services;

/// <summary>
/// v1.41：监听桌面与开始菜单新增的快捷方式，发现新安装的软件后通知界面。
/// 事件驱动（FileSystemWatcher），不轮询、无后台常驻开销；4 秒防抖等安装器写完文件。
/// </summary>
public class NewAppWatcher : IDisposable
{
    private readonly MainViewModel _vm;
    private readonly Dispatcher _dispatcher;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly DispatcherTimer _debounce;
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownExes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pathExe = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _retries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string>? _customDirs;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>发现新程序（UI 线程回调）。</summary>
    public event Action<List<ScannedApp>>? NewAppsDetected;

    /// <param name="watchDirectories">仅测试使用：自定义监听目录；null 时监听桌面与开始菜单。</param>
    public NewAppWatcher(MainViewModel vm, IEnumerable<string>? watchDirectories = null)
    {
        _vm = vm;
        _customDirs = watchDirectories?.ToList();
        _dispatcher = Dispatcher.CurrentDispatcher;
        _debounce = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(4),
        };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Flush();
        };
        StartWatchers();
    }

    private void StartWatchers()
    {
        var targets = _customDirs is { Count: > 0 }
            ? _customDirs.Select(d => (Dir: d, Source: "新安装")).ToList()
            : Directories().ToList();

        foreach (var (dir, _) in targets)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                var watcher = new FileSystemWatcher(dir, "*.lnk")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
                    InternalBufferSize = 64 * 1024,
                };
                watcher.Created += (_, e) => OnChanged(e.FullPath);
                watcher.Renamed += (_, e) => OnChanged(e.FullPath);
                watcher.Deleted += (_, e) => OnDeleted(e.FullPath);
                watcher.Error += (_, _) => { /* 缓冲区溢出等：忽略，后续事件仍可处理 */ };
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch
            {
                // 某个目录无权限/不可用：跳过
            }
        }
    }

    // 测试时（自定义目录）不需要扫描真实桌面/开始菜单

    private static IEnumerable<(string Dir, string Source)> Directories()
    {
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "桌面");
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "桌面");

        var startMenus = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
        };
        foreach (var sm in startMenus.Where(s => !string.IsNullOrEmpty(s)))
        {
            var programs = Path.Combine(sm, "Programs");
            if (Directory.Exists(programs)) yield return (programs, "开始菜单");
        }
    }

    private void OnChanged(string path)
    {
        if (_disposed) return;
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return;
        lock (_gate) _pending.Add(path);

        try
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed) return;
                _debounce.Stop();
                _debounce.Start();
            }));
        }
        catch { /* 应用退出中 */ }
    }

    private void OnDeleted(string path)
    {
        // 卸载后重新安装同一个快捷方式时应再次提醒
        lock (_gate)
        {
            _pending.Remove(path);
            _knownPaths.Remove(path);
            _retries.Remove(path);
            if (_pathExe.Remove(path, out var exe)
                && !_pathExe.Values.Contains(exe, StringComparer.OrdinalIgnoreCase))
            {
                _knownExes.Remove(exe);
            }
        }
        ShortcutTargetResolver.Invalidate(path);
    }

    private void Flush()
    {
        if (_disposed) return;

        List<string> paths;
        lock (_gate)
        {
            paths = _pending.ToList();
            _pending.Clear();
        }
        if (paths.Count == 0) return;

        // 现有条目快照：用于判断新快捷方式是否已经管理过（按名称 / 路径 / 真实 exe 去重）
        var knownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _vm.Groups.SelectMany(g => g.Items).Concat(_vm.DockPins))
        {
            try
            {
                knownNames.Add(item.Name.Trim());
                knownTargets.Add(item.Model.Target);
                var exe = ShortcutTargetResolver.Resolve(item.Model.Target);
                if (!string.IsNullOrWhiteSpace(exe)) knownExes.Add(exe);
            }
            catch { /* 单个条目失败忽略 */ }
        }

        var fresh = new List<ScannedApp>();
        var freshExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retry = false;
        foreach (var path in paths)
        {
            bool known;
            lock (_gate) known = _knownPaths.Contains(path);
            if (known) continue;

            var app = AppScanner.ScanFile(path, "新安装");
            if (app is null) continue;
            if (LooksLikeJunkShortcut(app)) continue;

            var name = app.Item.Name.Trim();
            if (knownNames.Contains(name) || knownTargets.Contains(app.Item.Target)) continue;

            var exe = ShortcutTargetResolver.Resolve(app.Item.Target);
            if (!string.IsNullOrWhiteSpace(exe))
            {
                bool exeKnown;
                lock (_gate) exeKnown = _knownExes.Contains(exe);
                if (exeKnown || knownExes.Contains(exe)) continue;
            }

            // 安装器可能先建快捷方式再落文件；此刻目标还不存在就稍后重试（最多 5 次）
            if (!ItemHealth.IsAlive(app.Item))
            {
                int tries;
                lock (_gate)
                {
                    _retries.TryGetValue(path, out tries);
                    if (tries < 5)
                    {
                        _retries[path] = tries + 1;
                        _pending.Add(path);
                        retry = true;
                    }
                }
                continue;
            }

            if (!string.IsNullOrWhiteSpace(exe) && !freshExes.Add(exe)) continue; // 同一程序的多个快捷方式只提醒一次

            lock (_gate)
            {
                _knownPaths.Add(path);
                _retries.Remove(path);
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    _knownExes.Add(exe);
                    _pathExe[path] = exe;
                }
            }
            fresh.Add(app);
        }

        if (retry)
        {
            _debounce.Stop();
            _debounce.Start();
        }

        if (fresh.Count > 0)
            NewAppsDetected?.Invoke(fresh);
    }

    /// <summary>过滤安装器顺带创建的卸载/帮助/官网类快捷方式。</summary>
    private static bool LooksLikeJunkShortcut(ScannedApp app)
    {
        try
        {
            var name = app.Item.Name.Trim();
            if (name.Contains("卸载", StringComparison.OrdinalIgnoreCase)
                || name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)
                || name.Contains("readme", StringComparison.OrdinalIgnoreCase)
                || name.Contains("帮助", StringComparison.OrdinalIgnoreCase)
                || name.Contains("help", StringComparison.OrdinalIgnoreCase)
                || name.Contains("website", StringComparison.OrdinalIgnoreCase)
                || name.Contains("官网", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var exe = ShortcutTargetResolver.Resolve(app.Item.Target);
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var self = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(self)
                    && string.Equals(exe, self, StringComparison.OrdinalIgnoreCase))
                {
                    return true; // QuickPanel 自己的快捷方式
                }
                var file = Path.GetFileNameWithoutExtension(exe);
                if (file.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
                    || file.Contains("uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (name.Equals("QuickPanel", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { /* 判断失败按正常处理 */ }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _debounce.Stop(); } catch { }
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch { /* 忽略 */ }
        }
        _watchers.Clear();
    }
}
