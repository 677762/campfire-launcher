using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ProcessBuilder;

namespace Campfire;

public sealed class GameService : IDisposable
{
    private readonly InstanceStore store;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly SemaphoreSlim installation = new(1, 1);
    public VersionCatalog Catalog { get; }

    public GameService(InstanceStore store)
    {
        this.store = store;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CampfireLauncher/1.0 (Windows launcher)");
        Catalog = new VersionCatalog(http);
    }

    public async Task<IReadOnlyList<string>> GetFabricLoadersAsync(string version, CancellationToken token)
    {
        if (!VersionCatalog.IsSupported(version, "release")) throw new ArgumentException("游戏版本无效。");
        var data = await http.GetFromJsonAsync<LoaderEntry[]>($"https://meta.fabricmc.net/v2/versions/loader/{version}", token);
        return (data ?? []).Where(p => p.Loader.Stable && Version.TryParse(p.Loader.Version, out _))
            .Select(p => p.Loader.Version).Distinct().ToArray();
    }

    private sealed record LoaderEntry([property: JsonPropertyName("loader")] LoaderDetail Loader);
    private sealed record LoaderDetail(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("stable")] bool Stable);

    private MinecraftLauncher CreateLauncher(GameInstance instance)
    {
        string shared = store.CachePath;
        var path = new InstanceMinecraftPath(store.GamePath(instance))
        {
            Assets = Path.Combine(shared, "assets"),
            Library = Path.Combine(shared, "libraries"),
            Versions = Path.Combine(shared, "versions"),
            Runtime = store.RuntimePath
        };
        return new MinecraftLauncher(path);
    }

    private sealed class InstanceMinecraftPath(string gamePath) : MinecraftPath(gamePath)
    {
        public override string GetNativePath(string id) => Path.Combine(BasePath, "natives", id);
    }

    public async Task InstallAsync(GameInstance instance, IProgress<string>? status, CancellationToken token)
    {
        await installation.WaitAsync(token);
        try
        {
            status?.Report("正在读取版本并检查文件…");
            var launcher = CreateLauncher(instance);
            if (instance.Fabric is not null || instance.Loader is { Kind: "quilt" })
            {
                var profilePath = launcher.MinecraftPath.GetVersionJsonPath(instance.LaunchVersion);
                if (!File.Exists(profilePath))
                {
                    status?.Report($"正在获取 {instance.LoaderDisplay}…");
                    var url = instance.Fabric is { } fabric
                        ? $"https://meta.fabricmc.net/v2/versions/loader/{instance.Version}/{Uri.EscapeDataString(fabric)}/profile/json"
                        : $"https://meta.quiltmc.org/v3/versions/loader/{instance.Version}/{Uri.EscapeDataString(instance.Loader!.Version)}/profile/json";
                    var bytes = await http.GetByteArrayAsync(url, token);
                    using var json = JsonDocument.Parse(bytes);
                    if (json.RootElement.GetProperty("id").GetString() != instance.LaunchVersion ||
                        json.RootElement.GetProperty("inheritsFrom").GetString() != instance.Version)
                        throw new InvalidDataException("加载器返回的版本与整合包要求不一致。");
                    AtomicFile.Write(profilePath, bytes);
                }
            }

            var last = Stopwatch.StartNew();
            var update = new object();
            launcher.FileProgressChanged += (_, e) =>
            {
                lock (update)
                {
                    if (last.ElapsedMilliseconds < 250 && e.ProgressedTasks != e.TotalTasks) return;
                    string phase = e.EventType.ToString() switch
                    {
                        "Done" => "已就绪",
                        "Queued" => "等待安装",
                        "Downloading" => "正在下载",
                        "Failed" => "安装失败",
                        _ => "检查文件"
                    };
                    status?.Report($"{phase}  {e.ProgressedTasks} / {e.TotalTasks}  {e.Name}");
                    last.Restart();
                }
            };
            if (instance.Loader is { Kind: "forge" or "neoforge" } loader &&
                !File.Exists(launcher.MinecraftPath.GetVersionJsonPath(instance.LaunchVersion)))
            {
                await launcher.InstallAsync(instance.Version, token);
                using var vanilla = await PrepareProcessAsync(instance with { Loader = null },
                    MSession.CreateOfflineSession("Installer"), null, null, token);
                status?.Report($"正在运行 {loader.Display} 官方客户端安装器…");
                await ForgeFamilyInstaller.InstallAsync(instance, launcher.MinecraftPath, store.CachePath,
                    vanilla.StartInfo.FileName, http, token);
            }
            await launcher.InstallAsync(instance.LaunchVersion, token);
        }
        finally { installation.Release(); }
    }

    public async Task<int> LaunchAsync(GameInstance instance, MSession session, string? clientId, ServerEndpoint? endpoint,
        IProgress<string>? status, Action? onStarted, CancellationToken token, Action<int?>? onLanChanged = null)
    {
        if (clientId is null)
            session = Accounts.SignInOffline(session.Username ?? "");
        else if (string.IsNullOrWhiteSpace(session.AccessToken) || session.AccessToken == "0" || !Guid.TryParse(session.UUID, out _))
            throw new InvalidOperationException("请重新登录 Microsoft 游戏账号。");

        await InstallAsync(instance, status, token);
        status?.Report("正在准备 Java 和启动参数…");
        using var process = await PrepareProcessAsync(instance, session, clientId, endpoint, token);
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.CreateNoWindow = true;
        foreach (var name in new[] { "_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS" })
            process.StartInfo.Environment.Remove(name);
        var tmp = Path.Combine(store.GamePath(instance), "tmp");
        Directory.CreateDirectory(tmp);
        process.StartInfo.Environment["TEMP"] = tmp;
        process.StartInfo.Environment["TMP"] = tmp;
        string logs = Path.Combine(store.GamePath(instance), "launcher-logs");
        Directory.CreateDirectory(logs);
        string log = Path.Combine(logs, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6] + ".log");
        using var output = TextWriter.Synchronized(new StreamWriter(log));
        token.ThrowIfCancellationRequested();
        process.Start();
        onStarted?.Invoke();
        status?.Report("Java 进程已启动，正在等待游戏退出。");
        var secret = clientId is null ? null : session.AccessToken;
        await Task.WhenAll(CopyLogAsync(process.StandardOutput, output, secret, onLanChanged),
            CopyLogAsync(process.StandardError, output, secret), process.WaitForExitAsync());
        await output.WriteLineAsync($"退出码 {process.ExitCode}");
        return process.ExitCode;
    }

    internal ValueTask<Process> PrepareProcessAsync(GameInstance instance, MSession session, string? clientId,
        ServerEndpoint? endpoint, CancellationToken token)
    {
        var options = new MLaunchOption
        {
            Session = session,
            ClientId = clientId ?? "",
            MinimumRamMb = 512,
            MaximumRamMb = GameMemory.LimitMiB(instance, store.GamePath(instance)),
            GameLauncherName = "Campfire",
            GameLauncherVersion = "0.1.0",
            QuickPlayPath = Path.Combine(store.GamePath(instance), "quickplay", "campfire.json"),
            ServerIp = endpoint is { } server ? (server.Host.Contains(':') ? $"[{server.Host}]" : server.Host) : null,
            ServerPort = endpoint?.Port ?? 25565,
            ExtraJvmArguments = []
        };
        var launcher = CreateLauncher(instance);
        return launcher.BuildProcessAsync(instance.LaunchVersion, options, token);
    }

    private static async Task CopyLogAsync(StreamReader reader, TextWriter output, string? token, Action<int?>? onLanChanged = null)
    {
        string? logEvent = null;
        while (await reader.ReadLineAsync() is { } line)
        {
            await output.WriteLineAsync(string.IsNullOrEmpty(token) ? line : line.Replace(token, "[已隐藏]", StringComparison.Ordinal));
            if (onLanChanged is null) continue;
            // 1.20.1 uses Mojang's log4j console XML layout for stdout.
            if (line.StartsWith("  <log4j:Event ", StringComparison.Ordinal))
                logEvent = line;
            else if (line.StartsWith("  </log4j:Event>", StringComparison.Ordinal))
                logEvent = null;
            else if (logEvent is not null)
            {
                const string opened = "    <log4j:Message><![CDATA[Started serving on ";
                const string ended = "]]></log4j:Message>";
                if (logEvent.Contains("logger=\"fyp\"", StringComparison.Ordinal) &&
                    logEvent.EndsWith("level=\"INFO\" thread=\"Render thread\">", StringComparison.Ordinal) &&
                    line.StartsWith(opened, StringComparison.Ordinal) && line.EndsWith(ended, StringComparison.Ordinal) &&
                    int.TryParse(line.AsSpan(opened.Length, line.Length - opened.Length - ended.Length), out int port) &&
                    port is > 0 and <= 65535)
                    onLanChanged(port);
                else if (logEvent.Contains("logger=\"net.minecraft.server.MinecraftServer\"", StringComparison.Ordinal) &&
                    logEvent.EndsWith("level=\"INFO\" thread=\"Server thread\">", StringComparison.Ordinal) &&
                    line == "    <log4j:Message><![CDATA[Stopping server]]></log4j:Message>")
                    onLanChanged(null);
            }
        }
    }

    public void Dispose()
    {
        installation.Dispose();
        http.Dispose();
    }
}
