using System;
using System.IO;

namespace DesktopZones.Helpers;

/// <summary>
/// ponytail 2026-12-05: 安装根路径判定。新版把程序本体放进 <c>{app}\App\</c>，
/// 数据根 / 卸载器 / 应用内更新的 <c>/DIR=</c> 都以「安装根」为锚点，不能再假设
/// exe 目录 == 安装根（旧版本此假设散落在 DataLocator / UpdateService 里）。
///
/// 判定顺序（结果进程内缓存一次；任何一步失败都回退 exe 目录，行为与历史一致）：
///   1) 从 exe 目录向上最多 2 层找 <c>.deskorder-root</c> 标记（安装器/便携 zip 写入）；
///   2) 向上最多 2 层找 <c>unins000.exe</c>（旧平铺布局：exe 目录就是根；新布局：根目录有卸载器）；
///   3) 都没有 → exe 目录（开发目录 bin\Debug、旧结构便携 zip、MSIX 包目录）。
/// 注册表 InstallLocation 没有参与判定：Inno 卸载键在极端情况下可能残留，而标记/卸载器
/// 是文件系统事实，更不容易误判；两者都缺失时按历史行为回退即可。
/// </summary>
public static class AppPaths
{
    /// <summary>安装根标记文件名（内容 <c>layout=2</c>；安装器与便携 zip 都带）。</summary>
    public const string RootMarkerName = ".deskorder-root";

    /// <summary>Inno 卸载器文件名；存在即视为「安装器安装版」。</summary>
    public const string UninstallerName = "unins000.exe";

    /// <summary>当前目录布局版本（写进 layout.json / 标记文件，用于幂等整理）。
    /// ponytail 2026-12-05 v3：1.2.5 的首启清理有个缺陷 —— 安装器/旧卸载器先把旧
    /// <c>DeskOrder.exe</c> 删了，而清理逻辑拿它当「旧平铺布局」证据，导致 240 多个
    /// 运行时文件留在安装根、还写进了 <c>layout.json(ok)</c>。v3 强制重跑一次整理。</summary>
    public const int LayoutSchemaVersion = 3;

    /// <summary>exe 所在目录（= <see cref="AppContext.BaseDirectory"/>，去尾部分隔符）。</summary>
    public static string BaseDirectory { get; } = TrimEnd(AppContext.BaseDirectory);

    /// <summary>安装根：程序目录 <c>App\</c> 的上级；旧布局下等于 exe 目录。</summary>
    public static string InstallRoot { get; } = ResolveInstallRoot();

    /// <summary>安装根标记文件路径。</summary>
    public static string RootMarkerPath => Path.Combine(InstallRoot, RootMarkerName);

    /// <summary>是否是安装器安装版（安装根有 unins000.exe）。开发目录/便携 zip 为 false。</summary>
    public static bool IsInstalledBuild => File.Exists(Path.Combine(InstallRoot, UninstallerName));

    /// <summary>程序是否从 <c>{installRoot}\App\</c> 子目录运行（新版布局）。</summary>
    public static bool IsAppSubdirLayout =>
        !string.Equals(InstallRoot, BaseDirectory, StringComparison.OrdinalIgnoreCase);

    static string ResolveInstallRoot()
    {
        var dir = BaseDirectory;
        for (var up = 0; up <= 2; up++)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, RootMarkerName))
                    || File.Exists(Path.Combine(dir, UninstallerName)))
                    return dir;
            }
            catch
            {
                // 目录不可读等异常：继续向上找，最终回退 BaseDirectory。
            }

            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent)) break;
            dir = parent;
        }
        return BaseDirectory;
    }

    static string TrimEnd(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
