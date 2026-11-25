using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Campfire;

internal static class ModpackChecks
{
    public static async Task RunAsync(string root)
    {
        var store = new InstanceStore(Path.Combine(root, "整合包检查"));
        using var handler = new PackFixture();
        using var http = new HttpClient(handler);
        var installer = new ModpackInstaller(store, http, (instance, _, _) =>
        {
            Check(store.Load().All(item => item.Id != instance.Id), "安装中的实例未加入列表");
            Check(instance.Fabric == "0.15.11" && instance.Version == "1.20.1", "使用清单锁定的游戏与加载器版本");
            return Task.CompletedTask;
        });

        var archive = Path.Combine(store.Root, "fixture.mrpack");
        MakePack(archive, "mods/library.jar", ValidHash("jar"), "overrides/config/test.txt");
        var item = await installer.InstallAsync(archive, "整合包检查", "1.20.1", null, CancellationToken.None);
        var game = store.GamePath(item);
        Check(store.Load().Single().Id == item.Id && File.ReadAllText(Path.Combine(game, "mods/library.jar")) == "jar",
            "必需依赖安装成功后持久化新实例");
        Check(File.ReadAllText(Path.Combine(game, "config/test.txt")) == "client" &&
            !File.Exists(Path.Combine(game, "config/server.txt")), "客户端覆盖文件优先于通用覆盖且跳过服务端配置");
        Check(!File.Exists(Path.Combine(game, "mods/optional.jar")) &&
            !File.Exists(Path.Combine(game, "mods/server.jar")) && handler.Requests == 2,
            "跳过可选和服务端依赖，备选地址可用");

        await installer.InstallAsync(archive, "同包副本", "1.20.1", null, CancellationToken.None);
        Check(handler.Requests == 2 && store.Load().Count == 2, "已校验文件可被另一个独立实例复用");

        await CheckFailureAsync("mods/wrong.jar", ValidHash("wrong"), "overrides/config/test.txt",
            "校验失败不会留下半成品实例");
        await CheckFailureAsync("../outside.jar", ValidHash("jar"), "overrides/config/test.txt",
            "拒绝清单路径越界");
        await CheckFailureAsync("mods/library.jar", ValidHash("jar"), "overrides/../outside.jar",
            "拒绝 ZIP 覆盖路径越界");
        Check(!Directory.EnumerateFiles(store.Root, "*.part", SearchOption.AllDirectories).Any(),
            "失败后清除整合包临时文件");

        var instanceFolders = Path.Combine(store.Root, "实例");
        MakePack(archive, "mods/library.jar", ValidHash("jar"), "overrides/config/test.txt");
        using var canceled = new CancellationTokenSource();
        var canceling = new ModpackInstaller(store, http, (_, _, token) =>
        {
            canceled.Cancel();
            return Task.FromCanceled(token);
        });
        bool canceledInstall = false;
        try { await canceling.InstallAsync(archive, "取消的实例", "1.20.1", null, canceled.Token); }
        catch (OperationCanceledException) { canceledInstall = true; }
        Check(canceledInstall && Directory.EnumerateDirectories(instanceFolders).Count() == 2 && store.Load().Count == 2,
            "取消安装时回滚实例目录及登记");

        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
        {
            zip.GetEntry("modrinth.index.json")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("modrinth.index.json").Open());
            writer.Write("""{"formatVersion":1,"game":"minecraft"}""");
        }
        bool malformed = false;
        try { await installer.InstallAsync(archive, "损坏清单", "1.20.1", null, CancellationToken.None); }
        catch (InvalidDataException) { malformed = true; }
        Check(malformed && Directory.EnumerateDirectories(instanceFolders).Count() == 2 && store.Load().Count == 2,
            "缺少必需字段时返回可读的清单错误");

        async Task CheckFailureAsync(string dependency, string hash, string entry, string description)
        {
            var instances = Path.Combine(store.Root, "实例");
            int before = Directory.EnumerateDirectories(instances).Count();
            MakePack(archive, dependency, hash, entry);
            bool threw = false;
            try { await installer.InstallAsync(archive, "无效实例", "1.20.1", null, CancellationToken.None); }
            catch (InvalidDataException) { threw = true; }
            Check(threw && Directory.EnumerateDirectories(instances).Count() == before && store.Load().Count == 2,
                description);
        }
    }

    public static async Task RunLiveAsync(string root, string slug, string number, string minecraft, string loader)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(25));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CampfireLauncher/1.0 (modpack verification)");
        var market = new ResourceMarket(http);
        var results = await market.SearchAsync("modpack", slug.Replace('-', ' '), minecraft, loader, 0, timeout.Token);
        string id = results.Hits.Single(hit => hit.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase)).Id;
        var selected = (await market.GetVersionsAsync(id, minecraft, loader, timeout.Token)).Single(v => v.Number == number);
        var store = new InstanceStore(root);
        using var game = new GameService(store);
        var folder = Path.Combine(store.CachePath, "整合包验收", selected.Id);
        var file = selected.Files.Single(f => f.Primary);
        var archive = await market.DownloadAsync(file, folder, null, timeout.Token);
        var progress = new Progress<string>(message => { if (!message.StartsWith("Library") && !message.StartsWith("Asset")) Console.WriteLine(message); });
        var instance = await new ModpackInstaller(store, game, http).InstallAsync(archive, $"验收 {slug} {number}",
            minecraft, progress, timeout.Token);
        var path = store.GamePath(instance);
        Check(store.Load().Any(x => x.Id == instance.Id) && Directory.Exists(Path.Combine(path, "mods")),
            $"实际整合包 {slug} {number} 已加入实例列表");
        using var process = await game.PrepareProcessAsync(instance, CmlLib.Core.Auth.MSession.CreateOfflineSession("PackCheck"),
            null, null, timeout.Token);
        Check(process.StartInfo.WorkingDirectory == path && File.Exists(process.StartInfo.FileName),
            $"{instance.LaunchVersion} 启动参数和 Java 路径准备成功");
        Console.WriteLine(path);
    }

    public static async Task RunLoaderAsync(string root, string kind, string loader, string minecraft)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var store = new InstanceStore(root);
        var folder = Path.Combine(store.CachePath, "整合包验收", "local");
        Directory.CreateDirectory(folder);
        var archive = Path.Combine(folder, $"{kind}-{loader}-{minecraft}.mrpack");
        using (var stream = File.Create(archive))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("modrinth.index.json").Open()))
            writer.Write(JsonSerializer.Serialize(new
            {
                formatVersion = 1, game = "minecraft",
                dependencies = new Dictionary<string, string> { ["minecraft"] = minecraft, [kind] = loader },
                files = Array.Empty<object>()
            }));

        using var game = new GameService(store);
        var installer = new ModpackInstaller(store, game, http);
        var progress = new Progress<string>(message => Console.WriteLine(message));
        var instance = await installer.InstallAsync(archive, $"验收 {kind} {loader}", minecraft, progress, timeout.Token);
        using var process = await game.PrepareProcessAsync(instance, CmlLib.Core.Auth.MSession.CreateOfflineSession("PackCheck"),
            null, null, timeout.Token);
        Check(store.Load().Any(item => item.Id == instance.Id) && File.Exists(process.StartInfo.FileName) &&
            process.StartInfo.WorkingDirectory == store.GamePath(instance), $"{instance.LaunchVersion} 安装并准备启动成功");
        Console.WriteLine(store.GamePath(instance));
    }

    private static void MakePack(string path, string dependency, string hash, string badOrGoodOverride)
    {
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        var files = new[]
        {
            Entry(dependency, hash, "required", "missing", "library"),
            Entry("mods/optional.jar", ValidHash("optional"), "optional", "unwanted"),
            Entry("mods/server.jar", ValidHash("server"), "unsupported", "unwanted")
        };
        Write("modrinth.index.json", JsonSerializer.Serialize(new
        {
            formatVersion = 1, game = "minecraft", name = "Fixture", versionId = "1",
            dependencies = new Dictionary<string, string> { ["minecraft"] = "1.20.1", ["fabric-loader"] = "0.15.11" },
            files
        }));
        Write(badOrGoodOverride, "common");
        Write("client-overrides/config/test.txt", "client");
        Write("server-overrides/config/server.txt", "server");

        static object Entry(string path, string hash, string client, params string[] urls) =>
            new { path, hashes = new { sha512 = hash }, env = new { client, server = "required" },
                downloads = urls.Select(url => "https://cdn.modrinth.com/" + url), fileSize = 999 };
        void Write(string name, string content)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {message}");
    }

    private static string ValidHash(string value) => Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class PackFixture : HttpMessageHandler
    {
        private int requests;
        public int Requests => requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requests);
            var response = request.RequestUri?.AbsolutePath == "/library"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("jar") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            return Task.FromResult(response);
        }
    }
}
