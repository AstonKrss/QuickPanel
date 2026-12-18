using System.IO;

namespace QuickPanel.Services;

/// <summary>
/// v1.41：解析 .lnk 快捷方式指向的真实目标路径（WScript.Shell，结果短时缓存）。
/// 用于判断软件是否已被卸载，以及新装软件与已有条目是否重复。
/// </summary>
public static class ShortcutTargetResolver
{
    private static readonly Dictionary<string, (string? Target, DateTime At)> Cache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>返回 lnk 指向的目标路径；非 lnk 原样返回；解析失败返回 null。5 分钟缓存。</summary>
    public static string? Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;

        lock (Gate)
        {
            if (Cache.TryGetValue(path, out var hit) && (DateTime.UtcNow - hit.At).TotalSeconds < 300)
                return hit.Target;
        }

        string? result = null;
        try
        {
            if (File.Exists(path))
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType is not null)
                {
                    dynamic shell = Activator.CreateInstance(shellType)!;
                    dynamic shortcut = shell.CreateShortcut(path);
                    var target = (string)shortcut.TargetPath;
                    if (!string.IsNullOrWhiteSpace(target)) result = target;
                }
            }
        }
        catch { result = null; }

        lock (Gate) Cache[path] = (result, DateTime.UtcNow);
        return result;
    }

    public static void Invalidate(string path)
    {
        lock (Gate) Cache.Remove(path);
    }
}
