#if DEBUG
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DesktopZones.Services;

namespace DesktopZones;

/// <summary>
/// v1.2.7「插件包下载网络瞬断」自测用例。
///
/// 背景：真实环境安装语言包时报「The SSL connection could not be established」——
/// 系统代理到 GitHub Release 资产的链路偶发 TLS handshake EOF，原来一次失败就放弃，
/// 且把 .NET 英文异常直接显示给用户。本用例断言：
/// ① <see cref="HttpRetry.IsTransient"/> 只把「连接层瞬断」判为可重试（404 / 参数错误 / 用户取消不算）；
/// ② <see cref="HttpRetry.RunAsync{T}"/> 的重试次数、预算与「非瞬断不重试」行为；
/// ③ <see cref="NetworkErrorText.Describe"/> 把异常文本归成 超时 / DNS / 证书 / 网络；
/// ④ 新的安装失败文案含「手动下载 .dopkg 后本地导入」的兜底指引，且保留占位符。
/// </summary>
public partial class App
{
    async Task RunNetworkCaseAsync(LabCase item, string dir)
    {
        var loc = LocalizationService.Instance;

        // ── 1) IsTransient 真值表 ──
        item.Check(HttpRetry.IsTransient(new HttpRequestException(
                "The SSL connection could not be established",
                new IOException("Received an unexpected EOF or 0 bytes from the transport stream."))),
            "TLS handshake EOF is retryable");
        item.Check(HttpRetry.IsTransient(new IOException("Unable to read data from the transport connection")),
            "transport IOException is retryable");
        item.Check(HttpRetry.IsTransient(new SocketException((int)SocketError.ConnectionReset)),
            "socket reset is retryable");
        item.Check(HttpRetry.IsTransient(new TimeoutException("timeout")),
            "TimeoutException is retryable");
        item.Check(HttpRetry.IsTransient(new TaskCanceledException("The request timed out")),
            "HttpClient timeout is retryable");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            item.Check(!HttpRetry.IsTransient(new OperationCanceledException(cancelled.Token), cancelled.Token),
                "user cancellation is not retryable");
        }
        item.Check(!HttpRetry.IsTransient(
                new HttpRequestException("not found", null, HttpStatusCode.NotFound)),
            "an HTTP status error is not retryable");
        item.Check(!HttpRetry.IsTransient(new InvalidOperationException("boom")),
            "unrelated exceptions are not retryable");
        item.Check(!HttpRetry.IsTransient(null), "no exception is not retryable");

        // ── 2) RunAsync 重试次数 / 预算 / 非瞬断直接抛出 ──
        var calls = 0;
        var value = await HttpRetry.RunAsync(() =>
        {
            calls++;
            if (calls < 3)
                throw new HttpRequestException("tls eof", new IOException("eof"));
            return Task.FromResult(42);
        }, CancellationToken.None, delayOverride: TimeSpan.Zero);
        item.Check(value == 42 && calls == 3,
            $"a transient failure is retried until it succeeds (calls={calls})");

        calls = 0;
        var exhausted = false;
        try
        {
            await HttpRetry.RunAsync<int>(() =>
            {
                calls++;
                throw new HttpRequestException("tls eof");
            }, CancellationToken.None, delayOverride: TimeSpan.Zero);
        }
        catch (HttpRequestException)
        {
            exhausted = true;
        }
        item.Check(exhausted && calls == HttpRetry.DefaultAttempts,
            $"a persistent transient failure stops after the attempt budget (calls={calls})");

        calls = 0;
        var fatal = false;
        try
        {
            await HttpRetry.RunAsync<int>(() =>
            {
                calls++;
                throw new InvalidOperationException("bug");
            }, CancellationToken.None, delayOverride: TimeSpan.Zero);
        }
        catch (InvalidOperationException)
        {
            fatal = true;
        }
        item.Check(fatal && calls == 1, $"a non-transient exception is not retried (calls={calls})");

        calls = 0;
        var cancelledRetry = false;
        using (var cts = new CancellationTokenSource())
        {
            try
            {
                await HttpRetry.RunAsync<int>(() =>
                {
                    calls++;
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }, cts.Token, delayOverride: TimeSpan.Zero);
            }
            catch (OperationCanceledException)
            {
                cancelledRetry = true;
            }
        }
        item.Check(cancelledRetry && calls == 1, $"cancellation is not retried (calls={calls})");

        // ── 3) 异常文本归类（与市场离线提示同一口径）──
        item.Check(NetworkErrorText.Describe("The SSL connection could not be established, see inner exception.")
                   == loc["Plugin.Offline.Tls"], "the exact TLS failure text maps to the TLS hint");
        item.Check(NetworkErrorText.Describe("The request timed out") == loc["Plugin.Offline.Timeout"],
            "a timeout maps to the timeout hint");
        item.Check(NetworkErrorText.Describe("No such host is known") == loc["Plugin.Offline.Dns"],
            "a DNS failure maps to the DNS hint");
        item.Check(NetworkErrorText.Describe("something odd") == loc["Plugin.Offline.Network"],
            "an unknown failure falls back to the network hint");
        item.Check(NetworkErrorText.Describe(null) == loc["Plugin.Offline.Network"],
            "an empty message falls back to the network hint");

        // ── 4) 用户可见的安装失败文案 ──
        var hint = loc.Get("Plugin.Network.InstallFailed", loc["Plugin.Offline.Tls"]);
        item.Check(hint.Contains(".dopkg", StringComparison.OrdinalIgnoreCase),
            "the install failure message points at manual .dopkg download + local import");
        item.Check(hint.Contains(loc["Plugin.Offline.Tls"], StringComparison.Ordinal),
            "the install failure message carries the readable reason");
        item.Check(loc.Get("Plugin.Network.DownloadHttp", 404).Contains("404"),
            "the HTTP status is kept in the download error");
        item.Check(loc["Plugin.Network.InstallFailed"].Contains("{0}"),
            "the install failure template keeps its placeholder");

        // ── 5) 端到端：本地 HTTP 服务器前两次直接掐断连接，第三次返回包体；
        //       插件包下载路径应自动重试并写出完整文件。 ──
        var payload = new byte[4096];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i & 0xFF);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = 0;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = Task.Run(async () =>
        {
            try
            {
                while (!serverCts.IsCancellationRequested && Volatile.Read(ref served) < 3)
                {
                    using var client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                    var attempt = Interlocked.Increment(ref served);
                    if (attempt < 3)
                    {
                        // 模拟 TLS/代理链路瞬断：连接建立后立刻 RST，不给响应。
                        client.Client.LingerState = new LingerOption(true, 0);
                        client.Client.Close();
                        continue;
                    }

                    using var stream = client.GetStream();
                    var request = new byte[1024];
                    try { await stream.ReadAsync(request, 0, request.Length).ConfigureAwait(false); } catch { }
                    var header = System.Text.Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: "
                        + payload.Length + "\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, 0, header.Length).ConfigureAwait(false);
                    await stream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        });

        var probePath = Path.Combine(dir, "retry-download.bin");
        try
        {
            var downloadError = await PluginInstaller.DebugDownloadForLabAsync(
                $"http://127.0.0.1:{port}/fake-1.0.0.dopkg", probePath, CancellationToken.None).ConfigureAwait(false);
            item.Check(downloadError == null,
                "the package download retries through two dropped connections"
                + (downloadError == null ? "" : ": " + downloadError));
            item.Check(Volatile.Read(ref served) >= 3,
                $"the downloader made the expected number of attempts (served={Volatile.Read(ref served)})");
            if (File.Exists(probePath))
            {
                var got = File.ReadAllBytes(probePath);
                item.Check(got.Length == payload.Length && got.SequenceEqual(payload),
                    "the retried download wrote the complete payload");
            }
            else
            {
                item.Check(false, "the retried download wrote the package file");
            }
        }
        finally
        {
            listener.Stop();
            serverCts.Cancel();
            try { await server.ConfigureAwait(false); } catch { }
            try { if (File.Exists(probePath)) File.Delete(probePath); } catch { }
        }
    }
}
#endif
