using LauncherBoard.Engine;

namespace LauncherBoard;

/* dev-profile first-run seed: when the --profile home has no
 * launchers.toml, write a test manifest + self-contained long-running scripts so the dev home
 * is self-sufficient; the release home never goes through here (Profile == null short-circuits).
 * Scripts are all PowerShell - ships with Windows, zero external dependencies. */
public static class DevSeed
{
    public static void EnsureSeeded()
    {
        if (AppConfig.Profile is null) return;
        var home = ConfigLocator.HomeDir;
        var manifest = Path.Combine(home, "launchers.toml");
        if (File.Exists(manifest)) return;
        Directory.CreateDirectory(home);
        var scriptsDir = Path.Combine(home, "seed-scripts");
        Directory.CreateDirectory(scriptsDir);
        foreach (var (name, body) in Scripts)
            File.WriteAllText(Path.Combine(scriptsDir, name), body);
        File.WriteAllText(manifest, Manifest(scriptsDir.Replace('\\', '/')));
        Console.WriteLine($"[launcher-board] dev profile {AppConfig.Profile} first run: seeded test manifest -> {manifest}");
    }

    /* Manifest generator (pure function: --verify drops it into a temp dir and parses it through
     * the real ConfigStore, so a rotten seed cannot slip in): mixed group (launch modes are
     * independent of groups, external/embed defaults live side by side) plus two hosted demo
     * groups - crash->auto-restart full limiter arc, and a 3-item delay+order chain. */
    public static string Manifest(string scriptsDir) => $$"""
        # dev-profile test manifest (DevSeed seed, --profile)
        [settings]
        python = 'py'

        [[groups]]
        name = "dev"

          [[groups.items]]
          name = "loop-ps1"
          file = '{{scriptsDir}}/loop.ps1'

          [[groups.items]]
          name = "chat-ps1"
          file = '{{scriptsDir}}/chat.ps1'

          [[groups.items]]
          name = "boom-ps1"
          file = '{{scriptsDir}}/boom.ps1'

          [[groups.items]]
          name = "tick-run"
          run = "powershell"
          args = ['-NoProfile', '-Command', '1..9999 | ForEach-Object { "tick $_"; Start-Sleep 1 }']

          [[groups.items]]
          name = "color-embed"
          file = '{{scriptsDir}}/color.ps1'
          embed = true

          [[groups.items]]
          name = "chat-embed"
          file = '{{scriptsDir}}/chat.ps1'
          embed = true

          [[groups.items]]
          name = "boom-embed"
          file = '{{scriptsDir}}/boom.ps1'
          embed = true

        [[groups]]
        name = "hosted-crash"

          # exits 3 after 5s -> auto-restart x3 inside the window -> GAVE UP (red + restart count)
          [[groups.items]]
          name = "crash-boom"
          file = '{{scriptsDir}}/boom.ps1'
          hosting = { restart = { window = 30, max = 3 } }

        [[groups]]
        name = "hosted-order"

          [[groups.items]]
          name = "order-first"
          file = '{{scriptsDir}}/loop.ps1'
          hosting = { }

          [[groups.items]]
          name = "order-second"
          run = "ping"
          args = ['-n', '600', '127.0.0.1']
          hosting = { after = ['hosted-order/order-first'], delay = 3 }

          [[groups.items]]
          name = "order-third"
          file = '{{scriptsDir}}/loop.ps1'
          hosting = { after = ['hosted-order/order-second'], delay = 3 }
        """;

    static readonly (string Name, string Body)[] Scripts =
    [
        ("loop.ps1",
            """
            for ($i = 1; ; $i++) {
              "loop line $i  $(Get-Date -Format 'HH:mm:ss')"
              Start-Sleep -Seconds 2
            }
            """),
        ("chat.ps1",
            """
            Write-Host 'chat ready - type any line to echo it; exit quits'
            while ($true) {
              $line = Read-Host '>'
              if ($line -eq 'exit') { break }
              "echo: $line"
            }
            """),
        ("boom.ps1",
            """
            Write-Host 'boom: exits with code 3 after 5 seconds'
            Start-Sleep -Seconds 5
            exit 3
            """),
        ("color.ps1",
            """
            # 子进程自开 ENABLE_VIRTUAL_TERMINAL_PROCESSING(0x4)再发色——
            # 裸 PS5.1 不开 VT,脚本自发 ESC 会沦为字面文本
            Add-Type -Name K32 -Namespace Win -MemberDefinition '
            [DllImport("kernel32.dll")] public static extern IntPtr GetStdHandle(int h);
            [DllImport("kernel32.dll")] public static extern bool GetConsoleMode(IntPtr h, out uint m);
            [DllImport("kernel32.dll")] public static extern bool SetConsoleMode(IntPtr h, uint m);'
            $stdOut = [Win.K32]::GetStdHandle(-11)
            $m = 0; [Win.K32]::GetConsoleMode($stdOut, [ref]$m) | Out-Null
            [Win.K32]::SetConsoleMode($stdOut, $m -bor 0x4) | Out-Null
            $e = [char]27
            for ($i = 1; ; $i++) {
              "$e[31mRED $i$e[0m  $e[32mGREEN $i$e[0m  $e[44;93m BG+YELLOW $i$e[0m"
              Start-Sleep -Seconds 1
            }
            """),
    ];
}
