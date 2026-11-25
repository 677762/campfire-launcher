using System.Diagnostics;
using System.Net.NetworkInformation;

namespace Campfire;

public static class TailnetRoom
{
    public static async Task ShareAsync(int gamePort, Action<string> onReady, CancellationToken token)
    {
        string cli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Tailscale", "tailscale.exe");
        if (!File.Exists(cli)) throw new InvalidOperationException("请先安装并登录 Tailscale。");

        var active = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        int port;
        do { port = Random.Shared.Next(30000, 60000); }
        while (port == gamePort || active.Any(endpoint => endpoint.Port == port));

        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(12));
        string ip;
        using (var address = Process.Start(CreateStartInfo(cli, "ip", "-4"))!)
        {
            try
            {
                ip = (await address.StandardOutput.ReadToEndAsync(startup.Token)).Trim();
                await address.WaitForExitAsync(startup.Token);
                if (address.ExitCode != 0 || !RemoteLanBridge.TryParseAddress(ip, out _))
                    throw new InvalidOperationException("Tailscale 当前未连接。请登录并连接后重试。");
            }
            finally { await StopAsync(address); }
        }

        string target = FormattableString.Invariant($"tcp://127.0.0.1:{gamePort}");
        var flags = CreateStartInfo(cli, "serve", FormattableString.Invariant($"--tcp={port}"), target);
        using var forward = Process.Start(flags)!;
        try
        {
            var errors = forward.StandardError.ReadToEndAsync();
            while (await forward.StandardOutput.ReadLineAsync(startup.Token) is { } line)
            {
                if (!line.TrimEnd().EndsWith(target, StringComparison.Ordinal)) continue;
                onReady(FormattableString.Invariant($"{ip}:{port}"));
                await forward.WaitForExitAsync(token);
                break;
            }
            var reason = await errors;
            if (reason.Contains("already", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Tailscale 共享端口已被占用，请再试一次。");
            throw new InvalidOperationException("Tailscale 共享已退出。请确认 Tailscale 在线且你的私网允许 Serve。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && startup.IsCancellationRequested)
        {
            throw new InvalidOperationException("Tailscale 共享未能启动。请确认 Tailscale 在线且你的私网允许 Serve。");
        }
        finally { await StopAsync(forward); }
    }

    private static ProcessStartInfo CreateStartInfo(string cli, params string[] args)
    {
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static async Task StopAsync(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(); }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync();
    }
}
