using System;
using System.Linq;

namespace DesktopZones.Services;

/// <summary>
/// 把 .NET 的英文网络异常文本归成「超时 / DNS / 证书 / 网络」这几类可读原因。
/// registry 拉取的离线提示与插件包安装失败提示共用一套口径。
/// </summary>
internal static class NetworkErrorText
{
    /// <summary>识别不了就报「网络请求失败」。</summary>
    public static string Describe(string? error)
    {
        var loc = LocalizationService.Instance;
        if (string.IsNullOrWhiteSpace(error)) return loc["Plugin.Offline.Network"];
        bool Has(params string[] words)
            => words.Any(word => error.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (Has("timed out", "timeout", "TaskCanceled", "超时")) return loc["Plugin.Offline.Timeout"];
        if (Has("resolve", "No such host", "Name or service", "DNS", "名称解析"))
            return loc["Plugin.Offline.Dns"];
        if (Has("SSL", "TLS", "certificate", "证书")) return loc["Plugin.Offline.Tls"];
        return loc["Plugin.Offline.Network"];
    }
}
