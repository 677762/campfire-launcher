using Campfire;
using CmlLib.Core.Auth;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

static void Expect(bool value, string description)
{
    if (!value) throw new InvalidOperationException(description);
    Console.WriteLine($"PASS {description}");
}

if (args is ["--pack-live", var packSlug, var packNumber, var packMinecraft, var packLoader])
{
    var data = Environment.GetEnvironmentVariable("CAMPFIRE_DATA") ?? throw new InvalidOperationException("缺少验收数据目录。");
    await ModpackChecks.RunLiveAsync(data, packSlug, packNumber, packMinecraft, packLoader);
    return 0;
}

if (args is ["--pack-loader", var loaderKind, var loaderVersion, var gameVersion])
{
    var data = Environment.GetEnvironmentVariable("CAMPFIRE_DATA") ?? throw new InvalidOperationException("缺少验收数据目录。");
    await ModpackChecks.RunLoaderAsync(data, loaderKind, loaderVersion, gameVersion);
    return 0;
}

if (args is ["--lan-test"])
{
    var rooms = await LanDiscovery.DiscoverAsync(TimeSpan.FromSeconds(6), CancellationToken.None);
    foreach (var discovered in rooms) Console.WriteLine(discovered.Display);
    return rooms.Count == 0 ? 1 : 0;
}

if (args.Length >= 4 && args[0] == "--play-test")
{
    var dataPath = Environment.GetEnvironmentVariable("CAMPFIRE_DATA") ?? throw new InvalidOperationException("缺少验收数据目录。");
    var data = new InstanceStore(dataPath);
    string player = args[1];
    string version = args[2];
    string? loader = args[3] == "vanilla" ? null : args[3];
    ServerEndpoint? address = null;
    if (args.Length == 5)
    {
        if (!ServerEndpoint.TryParse(args[4], out var requested))
            throw new ArgumentException("验收服务器地址无效。");
        address = requested;
    }
    var name = $"本机联机检查 {player} {version} {args[3]}";
    var instance = data.Load().FirstOrDefault(i => i.Name == name) ?? data.Create(name, version, loader);
    Console.WriteLine(data.GamePath(instance));
    using var game = new GameService(data);
    var session = Accounts.SignInOffline(player);
    Task<int> Launch() => game.LaunchAsync(instance, session, null, address, null,
        () => Console.WriteLine("PASS Java 游戏进程已启动"), CancellationToken.None);
    if (args is [_, _, "1.20.1", "vanilla", "--remote", var invite])
    {
        if (!RemoteLanBridge.TryParseAddress(invite, out var remote))
            throw new ArgumentException("验收房间地址无效。");
        await RemoteLanBridge.CheckReachableAsync(remote, CancellationToken.None);
        return await RemoteLanBridge.RunAsync(remote, Launch, CancellationToken.None);
    }
    return await Launch();
}

foreach (var id in new[] { "1.20.1", "1.20.10", "1.21", "26.1.2" })
    Expect(VersionCatalog.IsSupported(id, "release"), $"支持 {id}");
foreach (var id in new[] { "1.20", "1.19.4", "26.1-snapshot-1", "../1.20.1" })
    Expect(!VersionCatalog.IsSupported(id, "release"), $"拒绝 {id}");
Expect(!VersionCatalog.IsSupported("26.1.2", "snapshot"), "只收录正式版");
Expect(GameMemory.RecommendMiB("1.20.1", 0, 8192) == 2048, "1.20.1 原版自动上限为 2 GiB");
Expect(GameMemory.RecommendMiB("1.20.1", 0, 3072) == 1536, "可用内存偏低时下调原版上限");
Expect(GameMemory.RecommendMiB("1.20.1", 50, 8192) > 2048, "自动内存会考虑模组数量");
Expect(GameMemory.RecommendMiB("26.1.2", 0, 8192) >= 2560, "新版 Minecraft 使用较高基础上限");
Expect(ServerEndpoint.TryParse("example.net:25566", out var server) && server.Port == 25566, "识别显式端口");
Expect(ServerEndpoint.TryParse("[::1]:25566", out server) && server.Host == "::1", "识别 IPv6");
Expect(!ServerEndpoint.TryParse("https://example.net", out _), "拒绝 URL");
Expect(!ServerEndpoint.TryParse("test.example:66000", out _), "拒绝无效端口");

Expect(Accounts.SignInOffline("CampfireCheck").UUID == Accounts.SignInOffline("CampfireCheck").UUID,
    "同一昵称使用稳定的离线 UUID");
Expect(!Accounts.IsOfflineName("a b") && !Accounts.IsOfflineName("two/players"), "拒绝无效昵称");
Expect(Accounts.IsOfflineName("Friend_01"), "接受 Java 玩家昵称");
Expect(LanDiscovery.TryReadAdvertisement("[MOTD]营地[/MOTD][AD]25566[/AD]",
    System.Net.IPAddress.Parse("192.168.1.80"), out var room) && room.Endpoint.Port == 25566 &&
    room.Endpoint.Host == "192.168.1.80" && room.Name == "营地", "解析 Minecraft 局域网广播");
Expect(!LanDiscovery.TryReadAdvertisement("[MOTD]测试[/MOTD][AD]99999[/AD]",
    System.Net.IPAddress.Loopback, out _), "忽略无效端口的广播");
Expect(RemoteLanBridge.TryParseAddress("100.64.0.1:25566", out var privateRoom) &&
    privateRoom.Port == 25566, "识别 Tailscale 房间地址");
Expect(!RemoteLanBridge.TryParseAddress("100.128.0.1:25565", out _) &&
    !RemoteLanBridge.TryParseAddress("127.0.0.1:25565", out _) &&
    !RemoteLanBridge.TryParseAddress("example.net:25565", out _), "异地入口只接受 Tailscale IPv4 地址");
await VerifyRemoteLanBridgeAsync();
var root = Path.Combine(Environment.GetEnvironmentVariable("CAMPFIRE_DATA") ?? AppContext.BaseDirectory, "检查-" + Guid.NewGuid().ToString("N"));
var store = new InstanceStore(root);
var a = store.Create("原版 世界", "1.20.1", null);
var b = store.Create("好友 世界", "1.20.1", "0.18.4");
Expect(a.Id != b.Id && store.GamePath(a) != store.GamePath(b), "同版实例拥有独立目录");
var source = Path.Combine(root, "sample.jar");
await File.WriteAllTextAsync(source, "mod");
store.AddMod(b, source);
Expect(File.Exists(Path.Combine(store.GamePath(b), "mods", "sample.jar")), "模组导入 Fabric 实例");
Expect(!File.Exists(Path.Combine(store.GamePath(a), "mods", "sample.jar")), "原版实例隔离");
Expect(new InstanceStore(root).Load().Count == 2, "重开重新载入实例");
a = store.SetMemoryLimit(a, 3072);
Expect(new InstanceStore(root).Load().Single(item => item.Id == a.Id).MaxMemoryMiB == 3072,
    "手动内存上限随实例保存");
Expect(GameMemory.LimitMiB(a, store.GamePath(a)) == 3072, "手动内存设置优先");
if (args.Contains("--install"))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(14));
    var data = Path.GetDirectoryName(root)!;
    var installStore = new InstanceStore(data);
    using var game = new GameService(installStore);
    var catalog = await game.Catalog.GetReleasesAsync(timeout.Token);
    var baseVersion = catalog.Single(v => v.Id == "1.20.1");
    Expect(await game.Catalog.GetJavaMajorAsync(baseVersion, timeout.Token) == 17, "官方 1.20.1 Java 元数据");
    var newer = catalog.First(v => v.Id == "26.1.2");
    Expect(await game.Catalog.GetJavaMajorAsync(newer, timeout.Token) == 25, "官方 26.1.2 Java 元数据");
    var instance = installStore.Load().FirstOrDefault(i => i.Name == "本机验收 原版 1.20.1")
        ?? installStore.Create("本机验收 原版 1.20.1", "1.20.1", null);
    int seen = 0;
    await game.InstallAsync(instance, new Progress<string>(line =>
    {
        if (Interlocked.Increment(ref seen) % 100 == 0) Console.WriteLine(line);
    }), timeout.Token);
    Expect(File.Exists(Path.Combine(installStore.CachePath, "versions", "1.20.1", "1.20.1.jar")), "原版客户端已安装到共享缓存");
    await VerifyLaunchPlanAsync(game, installStore, instance, 17, timeout.Token);
    if (args.Contains("--modern"))
    {
        var modern = installStore.Load().FirstOrDefault(i => i.Name == "本机验收 原版 26.1.2")
            ?? installStore.Create("本机验收 原版 26.1.2", "26.1.2", null);
        await game.InstallAsync(modern, null, timeout.Token);
        await VerifyLaunchPlanAsync(game, installStore, modern, 25, timeout.Token);
    }
    if (args.Contains("--fabric"))
    {
        var loaders = await game.GetFabricLoadersAsync("1.20.1", timeout.Token);
        var loader = loaders.First();
        var fabric = installStore.Load().FirstOrDefault(i => i.Name == "本机验收 Fabric 1.20.1")
            ?? installStore.Create("本机验收 Fabric 1.20.1", "1.20.1", loader);
        await game.InstallAsync(fabric, null, timeout.Token);
        Expect(File.Exists(Path.Combine(installStore.CachePath, "versions", fabric.LaunchVersion, fabric.LaunchVersion + ".json")), "Fabric profile 已安装");
        await VerifyLaunchPlanAsync(game, installStore, fabric, 17, timeout.Token);
    }
}
await VerifyResourceMarketAsync(root, args.Contains("--market"));
await ModpackChecks.RunAsync(root);
await CurseForgeChecks.RunAsync(root);
Console.WriteLine($"检查目录 {root}");
return 0;

static async Task VerifyRemoteLanBridgeAsync()
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var token = deadline.Token;
    using var upstream = new TcpListener(IPAddress.Loopback, 0);
    upstream.Start();
    using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var advertisedTo = (IPEndPoint)udp.Client.LocalEndPoint!;
    var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var closeRoom = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var bridge = RemoteLanBridge.RunAsync((IPEndPoint)upstream.LocalEndpoint, async port =>
    {
        ready.SetResult(port);
        await closeRoom.Task.WaitAsync(token);
        return port;
    }, token, advertisedTo);
    int localPort = await ready.Task.WaitAsync(token);
    var announcement = await udp.ReceiveAsync(token);
    Expect(LanDiscovery.TryReadAdvertisement(Encoding.UTF8.GetString(announcement.Buffer),
        announcement.RemoteEndPoint.Address, out var discovered) &&
        discovered.Endpoint == new ServerEndpoint("127.0.0.1", localPort) &&
        discovered.Name == RemoteLanBridge.RoomName, "访客发现指向本机转发端口的原版 LAN 房间");

    using var guest = new TcpClient();
    await guest.ConnectAsync(IPAddress.Loopback, localPort, token);
    using var host = await upstream.AcceptTcpClientAsync(token);
    byte[] packet = [0x12, 0x7a, 0x56];
    byte[] received = new byte[packet.Length];
    await guest.GetStream().WriteAsync(packet, token);
    await host.GetStream().ReadExactlyAsync(received, token);
    Expect(packet.SequenceEqual(received), "来宾到房主的数据原样转发");
    Array.Reverse(packet);
    await host.GetStream().WriteAsync(packet, token);
    await guest.GetStream().ReadExactlyAsync(received, token);
    Expect(packet.SequenceEqual(received), "房主到来宾的数据原样转发");

    closeRoom.SetResult();
    Expect(await bridge.WaitAsync(token) == localPort &&
        await guest.GetStream().ReadAsync(received, token) == 0, "游戏退出后转发连接和监听器关闭");
    using var retry = new TcpClient();
    bool refused = false;
    try { await retry.ConnectAsync(IPAddress.Loopback, localPort, token); }
    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { refused = true; }
    Expect(refused, "关闭房间后访客端口不再接受连接");
}

static async Task VerifyLaunchPlanAsync(GameService game, InstanceStore storage, GameInstance instance, int javaMajor, CancellationToken token)
{
    using var plan = await game.PrepareProcessAsync(instance, MSession.CreateOfflineSession("CampfireCheck"),
        "00000000-0000-0000-0000-000000000000", new ServerEndpoint("::1", 25566), token);
    var start = plan.StartInfo;
    var arguments = start.Arguments + " " + string.Join(" ", start.ArgumentList);
    Expect(Path.GetFullPath(start.WorkingDirectory) == storage.GamePath(instance), $"{instance.LaunchVersion} 启动工作目录隔离");
    var nativePath = Path.Combine(storage.GamePath(instance), "natives", instance.LaunchVersion);
    Expect(arguments.Contains("-Djava.library.path=" + nativePath, StringComparison.Ordinal) &&
        arguments.Contains("-Dorg.lwjgl.system.SharedLibraryExtractPath=" + nativePath, StringComparison.Ordinal) &&
        Directory.Exists(nativePath), $"{instance.LaunchVersion} 解压并使用实例自己的原生库目录");
    Expect(Path.GetFullPath(start.FileName).StartsWith(storage.RuntimePath + Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase), $"{instance.LaunchVersion} 使用 F 盘管理的 Java");
    Expect(arguments.Contains("--quickPlayMultiplayer") && arguments.Contains("[::1]:25566"),
        $"{instance.LaunchVersion} 生成正确的 IPv6 Quick Play 参数");
    using var java = new Process {
        StartInfo = new ProcessStartInfo(start.FileName, "-version") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        }
    };
    foreach (var variable in new[] { "_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS" })
        java.StartInfo.Environment.Remove(variable);
    java.Start();
    var version = await java.StandardError.ReadToEndAsync(token);
    await java.WaitForExitAsync(token);
    Expect(java.ExitCode == 0 && version.Contains("version \"" + javaMajor + "."),
        $"{instance.LaunchVersion} Java {javaMajor} 可执行");
}

static async Task VerifyResourceMarketAsync(string root, bool live)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    http.DefaultRequestHeaders.UserAgent.ParseAdd("CampfireLauncher/1.0 (local verification)");
    var market = new ResourceMarket(http);
    var folder = Path.Combine(root, "下载");

    // A checksum mismatch must never leave a file that looks ready to import.
    using var fixture = new HttpClient(new MarketFileFixture());
    var invalid = new MarketFile("expected.jar", new Uri("https://cdn.modrinth.com/expected.jar"),
        3, true, new MarketHashes(new string('0', 128)));
    bool rejected = false;
    try { await new ResourceMarket(fixture).DownloadAsync(invalid, folder, null, timeout.Token); }
    catch (InvalidDataException) { rejected = true; }
    Expect(rejected && !Directory.EnumerateFiles(folder).Any(), "下载校验失败后清除临时文件");

    if (!live) return;
    foreach (var (kind, query, slug, loader) in new[]
    {
        ("mod", "Sodium", "sodium", "fabric"),
        ("modpack", "Fabulously Optimized", "fabulously-optimized", "fabric"),
        ("plugin", "LuckPerms", "luckperms", "paper")
    })
    {
        var page = await market.SearchAsync(kind, query, "1.20.1", loader, 0, timeout.Token);
        var project = page.Hits.Single(p => p.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
        var versions = await market.GetVersionsAsync(project.Id, "1.20.1", loader, timeout.Token);
        Expect(versions.Count > 1 && versions.All(v => v.GameVersions.Contains("1.20.1") && v.Loaders.Contains(loader)),
            $"{query} 有多个兼容版本可选，每项均匹配 1.20.1 与 {loader}");
        var version = versions[1];
        var file = version.Files.OrderByDescending(f => f.Primary).First();
        var downloaded = await market.DownloadAsync(file, folder, null, timeout.Token);
        Expect(new FileInfo(downloaded).Length == file.Size && Path.GetFileName(downloaded) == file.Name,
            $"已下载指定历史版本 {query} {version.Number}");
    }
}

sealed class MarketFileFixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
}

