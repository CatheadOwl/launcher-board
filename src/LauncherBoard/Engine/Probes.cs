using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace LauncherBoard.Engine;

/* 三级只读探测,从 server.mjs 逐条移植:
 *   port    → net.connect 即连即毁,800ms 超时,最快,首选;
 *   process → tasklist CSV;无匹配时系统只输出无分号的 INFO 行(随系统语言变),有匹配才是含分号的 CSV;
 *   cmdline → Get-CimInstance 按 CommandLine LIKE 匹配,同名解释器多开时唯一可靠。
 * 探测失败返回 null(未知),不是 false。 */
public static class Probes
{
    public static async Task<bool> CheckPort(int port)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            await c.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            return c.Connected;
        }
        catch { return false; }
    }

    public static async Task<bool?> CheckProcess(string name)
    {
        var psi = new ProcessStartInfo("tasklist")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("/FI");
        psi.ArgumentList.Add($"IMAGENAME eq {name}");
        psi.ArgumentList.Add("/FO"); psi.ArgumentList.Add("CSV"); psi.ArgumentList.Add("/NH");
        try
        {
            var output = await RunAsync(psi, 5000);
            /* 判定与区域设置的 CSV 分隔符无关(有机器是逗号、有机器是分号):
             * 命中行必然带 "name" 引号串;无匹配时只有本地化的 INFO 行,不含它。 */
            return output.Contains("\"" + name + "\"", StringComparison.OrdinalIgnoreCase);
        }
        catch { return null; }
    }

    public static async Task<bool?> CheckCmdline(string name, string marker)
    {
        var ps =
            $"Get-CimInstance Win32_Process -Filter \"Name='{name}'\" | " +
            $"Where-Object {{ $_.CommandLine -like '*{marker}*' }} | " +
            "Select-Object -First 1 -ExpandProperty ProcessId";
        var psi = new ProcessStartInfo("powershell")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(ps);
        try
        {
            var output = await RunAsync(psi, 8000);
            return output.Trim().Length > 0;
        }
        catch { return null; }
    }

    /* Shared read-to-end runner (the macOS ps probes ride it too): throws on timeout. */
    internal static async Task<string> RunAsync(ProcessStartInfo psi, int timeoutMs)
    {
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"cannot start process {psi.FileName}");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        var done = p.WaitForExitAsync();
        if (await Task.WhenAny(done, Task.Delay(timeoutMs)) != done)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
            throw new TimeoutException($"probe timed out: {psi.FileName}");
        }
        await done;
        _ = await errTask; // 排干 stderr 防止管道缓冲塞死
        return await outTask;
    }
}
