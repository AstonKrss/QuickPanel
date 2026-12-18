using System.IO;
using QuickPanel.Models;

namespace QuickPanel.Services;

/// <summary>
/// v1.41：条目健康检查 —— 判断快捷方式指向的软件是否仍然存在。
/// 软件被卸载 / 快捷方式被删除后，条目会自动从分组与 Dock 中移除。
/// </summary>
public static class ItemHealth
{
    /// <summary>
    /// 目标是否仍然可用。
    /// URL 恒为 true；网络路径 / 未就绪驱动器（U 盘、光驱、网络盘）上的目标保守视为可用，
    /// 避免拔掉 U 盘或断网时把用户条目误删。异常时也保守返回 true。
    /// </summary>
    public static bool IsAlive(LaunchItem item)
    {
        try
        {
            if (item.Kind == ItemKind.Url) return true;
            var target = item.Target;
            if (string.IsNullOrWhiteSpace(target)) return false;

            if (File.Exists(target) || Directory.Exists(target))
            {
                // .lnk 本身还在：再检查它指向的 exe 是否已被卸载
                if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    var resolved = ShortcutTargetResolver.Resolve(target);
                    if (!string.IsNullOrWhiteSpace(resolved)
                        && !IsShellOrVirtual(resolved)
                        && !IsUnreachableLocation(resolved)
                        && !File.Exists(resolved)
                        && !Directory.Exists(resolved))
                    {
                        return false;
                    }
                }
                return true;
            }

            // 目标本身不在：网络位置/未就绪驱动器不判死
            return IsUnreachableLocation(target);
        }
        catch
        {
            return true;
        }
    }

    private static bool IsShellOrVirtual(string path)
        => path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("::{", StringComparison.Ordinal)
           || path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnreachableLocation(string path)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true; // UNC 网络路径
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;

            var drive = new DriveInfo(root);
            if (!drive.IsReady) return true;
            // 可移动驱动器 / 网络盘 / 光驱：不在 ≠ 已卸载
            return drive.DriveType is DriveType.Removable or DriveType.Network or DriveType.CDRom;
        }
        catch
        {
            return true;
        }
    }
}
