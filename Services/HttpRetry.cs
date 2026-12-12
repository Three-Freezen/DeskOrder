using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopZones.Services;

/// <summary>
/// 只读 GET 的轻量重试：把「TLS 握手被中断 / 连接被重置 / 超时」这类网络瞬断重试几次，
/// 其余异常（404、参数错误、用户取消）原样抛出。
///
/// 背景：国内访问 GitHub Release 资产的链路（系统代理 → 节点）会偶发 TLS handshake EOF，
/// 同一条链接刚才失败、几秒后又能成功；插件包下载原来一次失败就直接放弃，用户只看到
/// .NET 的英文 SSL 异常。这里只重试可恢复的异常，不做无限重试。
/// </summary>
internal static class HttpRetry
{
    /// <summary>默认总尝试次数（首次 + 3 次重试）。</summary>
    public const int DefaultAttempts = 4;

    /// <summary>第 <paramref name="failedAttempt"/> 次失败后等待多久再试（随次数拉长）。</summary>
    public static TimeSpan DelayForAttempt(int failedAttempt) => failedAttempt switch
    {
        1 => TimeSpan.FromMilliseconds(400),
        2 => TimeSpan.FromMilliseconds(1100),
        _ => TimeSpan.FromMilliseconds(2200),
    };

    /// <summary>
    /// 这个异常是否值得重试。只有「连接层瞬断」算；HTTP 状态码错误、参数错误不算；
    /// 用户取消（<paramref name="ct"/> 已取消）不算；HttpClient 超时产生的
    /// <see cref="TaskCanceledException"/> 算（用户视角就是网络超时）。
    /// </summary>
    public static bool IsTransient(Exception? ex, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return false;
        for (var current = ex; current != null; current = current.InnerException)
        {
            switch (current)
            {
                // HttpResponseMessage.EnsureSuccessStatusCode 抛的 404/403 不该重试。
                case HttpRequestException { StatusCode: not null }: return false;
                case HttpRequestException: return true;
                case SocketException: return true;
                case IOException: return true;
                case TimeoutException: return true;
                // HttpClient.Timeout 触发的取消不是用户取消；真正的用户取消在上面被 ct 判掉。
                case OperationCanceledException: return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 执行 <paramref name="action"/>，可恢复异常按退避重试，最多 <paramref name="attempts"/> 次。
    /// 最后一次仍失败则原样抛出，由调用方决定文案。
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken ct = default,
        int attempts = DefaultAttempts, TimeSpan? delayOverride = null, Action<int>? onRetry = null)
    {
        if (attempts < 1) attempts = 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < attempts
                                       && !ct.IsCancellationRequested
                                       && IsTransient(ex, ct))
            {
                onRetry?.Invoke(attempt);
                var delay = delayOverride ?? DelayForAttempt(attempt);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>重试最后一跳的简短日志（Debug 输出用，不打扰用户）。</summary>
    public static string DescribeRetries(string what, int retries)
        => retries <= 0 ? what : $"{what} (retried {retries}x)";

    /// <summary>给自测台/日志用：把异常链压成一行。</summary>
    public static string Describe(Exception? ex)
    {
        if (ex == null) return "";
        var parts = new System.Collections.Generic.List<string>();
        for (var current = ex; current != null && parts.Count < 4; current = current.InnerException)
            parts.Add(current.GetType().Name + ": " + current.Message);
        return string.Join(" <- ", parts);
    }
}
