using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Campfire;

internal static class CurseForgeChecks
{
    public static async Task RunAsync(string root)
    {
        var store = new InstanceStore(Path.Combine(root, "CurseForge检查"));
        using var fixture = new MarketFixture();
        using var http = new HttpClient(fixture);
        var market = new CurseForgeMarket(http, MarketFixture.Key);
        var installer = new ModpackInstaller(store, http, (instance, _, _) =>
        {
            Check(instance.Version == "1.20.1" && instance.Fabric == "0.15.11" && store.Load().All(x => x.Id != instance.Id),
                "安装清单锁定的游戏和加载器，准备就绪后才登记实例");
            return Task.CompletedTask;
        });
        var token = CancellationToken.None;

        var search = await market.SearchAsync("Test Pack", "1.20.1", "fabric", 0, token);
        Check(search.Total == 25 && search.Hits is [{ Id: "100", Slug: "test-pack" }], "筛选和分页使用 CurseForge 的整合包目录");
        var versions = await market.GetVersionsAsync("100", "1.20.1", "fabric", token);
        Check(versions.Select(item => item.Id).SequenceEqual(["202", "201"]), "保留可选旧发布版并过滤服务端包和其他游戏版本");
        var selected = versions.Single(item => item.Id == "201").Files.Single();
        string archive = await market.DownloadAsync(selected, Path.Combine(store.Root, "下载", "201"), null, token);
        var instance = await installer.InstallCurseForgeAsync(archive, "CurseForge 旧发布版", "1.20.1", market, null, token);
        var dir = store.GamePath(instance);
        Check(store.Load().Single().Id == instance.Id &&
            File.ReadAllText(Path.Combine(dir, "mods", "library.jar")) == "library" &&
            File.ReadAllText(Path.Combine(dir, "resourcepacks", "textures.zip")) == "textures" &&
            File.ReadAllText(Path.Combine(dir, "config", "test.txt")) == "override" &&
            !File.Exists(Path.Combine(dir, "mods", "unused.jar")),
            "从选中的 ZIP 安装必需依赖、应用配置并跳过可选项");
        Check(fixture.Downloads.Keys.Order().SequenceEqual(["/201", "/401", "/402"]), "按所选 pack 和 manifest 中的精确文件号下载");

        await installer.InstallCurseForgeAsync(archive, "第二份实例", "1.20.1", market, null, token);
        Check(fixture.Downloads.Values.All(count => count == 1) && store.Load().Count == 2,
            "独立实例复用经过校验的 F 盘依赖缓存");
        await CheckFailureAsync(403, "未开放", "必需文件被作者限制时不登记实例");
        await CheckFailureAsync(404, "校验失败", "校验失败时回滚实例");
        await CheckFailureAsync(405, "未开放", "拒绝项目号与清单不匹配的文件");

        async Task CheckFailureAsync(int file, string expected, string message)
        {
            int before = Directory.EnumerateDirectories(Path.Combine(store.Root, "实例")).Count();
            string failing = Path.Combine(store.Root, "failure.zip");
            File.WriteAllBytes(failing, BuildArchive(file));
            bool failed = false;
            try { await installer.InstallCurseForgeAsync(failing, "不完整实例", "1.20.1", market, null, token); }
            catch (InvalidDataException error) { failed = error.Message.Contains(expected, StringComparison.OrdinalIgnoreCase); }
            Check(failed && store.Load().Count == before &&
                Directory.EnumerateDirectories(Path.Combine(store.Root, "实例")).Count() == before, message);
        }
    }

    private static byte[] BuildArchive(int file)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = zip.CreateEntry("Pack/manifest.json").Open())
                JsonSerializer.Serialize(manifest, new
                {
                    manifestType = "minecraftModpack", manifestVersion = 1, overrides = "overrides",
                    minecraft = new { version = "1.20.1", modLoaders = new[] { new { id = "fabric-0.15.11", primary = true } } },
                    files = new[]
                    {
                        new { projectID = 301, fileID = file, required = true },
                        new { projectID = 302, fileID = 402, required = true },
                        new { projectID = 303, fileID = 409, required = false }
                    }
                });
            using var writer = new StreamWriter(zip.CreateEntry("Pack/overrides/config/test.txt").Open());
            writer.Write("override");
        }
        return stream.ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("CurseForge 验证失败。 " + message);
        Console.WriteLine($"PASS CurseForge {message}");
    }

    private sealed class MarketFixture : HttpMessageHandler
    {
        public const string Key = "fixture-key-for-curseforge";
        private readonly byte[] archive = BuildArchive(401);
        public ConcurrentDictionary<string, int> Downloads { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { } uri || !request.Headers.TryGetValues("x-api-key", out var keys) || keys.Single() != Key)
                throw new InvalidOperationException("测试请求缺少密钥。");

            if (uri.Host == "edge.forgecdn.net")
            {
                byte[] payload = uri.AbsolutePath switch
                {
                    "/201" => archive,
                    "/401" => "library"u8.ToArray(),
                    "/402" => "textures"u8.ToArray(),
                    "/404" => "wrong"u8.ToArray(),
                    _ => throw new InvalidOperationException("发现未选中文件的下载请求。")
                };
                Downloads.AddOrUpdate(uri.AbsolutePath, 1, (_, count) => count + 1);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            }
            if (uri.Host != "api.curseforge.com") throw new InvalidOperationException("测试请求使用了无效域名。");

            if (uri.AbsolutePath == "/v1/mods/search")
            {
                string query = uri.Query;
                if (!query.Contains("gameId=432&classId=4471&gameVersion=1.20.1&index=0&pageSize=24") ||
                    !query.Contains("modLoaderType=4&searchFilter=Test%20Pack"))
                    throw new InvalidOperationException("搜索未按指定游戏、发布类型和加载器筛选。");
                return Json(new { data = new[] { new { id = 100, gameId = 432, classId = 4471, slug = "test-pack",
                    name = "Test Pack", summary = "Fixture", authors = new[] { new { name = "Author" } } } }, pagination = new { totalCount = 25 } });
            }

            if (uri.AbsolutePath == "/v1/mods/100/files")
                return Json(new { data = new[]
                {
                    Entry(201, 100, "old.zip", archive), Entry(202, 100, "new.zip", archive),
                    Entry(203, 100, "server.zip", archive, server: true),
                    Entry(204, 100, "modern.zip", archive, version: "1.21.1")
                }, pagination = new { totalCount = 4 } });

            if (uri.AbsolutePath == "/v1/mods/files" && request.Method == HttpMethod.Post && request.Content is not null)
            {
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
                var ids = body.RootElement.GetProperty("fileIds").EnumerateArray().Select(item => item.GetInt32()).ToArray();
                if (ids.Length != 2 || ids[1] != 402) throw new InvalidOperationException("未按清单批量查询必需依赖。");
                var dependency = ids[0] switch
                {
                    401 => Entry(401, 301, "library.jar", "library"u8.ToArray()),
                    403 => Entry(403, 301, "restricted.jar", "restricted"u8.ToArray(), restricted: true),
                    404 => Entry(404, 301, "wrong.jar", "right"u8.ToArray()),
                    405 => Entry(405, 999, "other.jar", "other"u8.ToArray()),
                    _ => throw new InvalidOperationException("清单文件号错误。")
                };
                return Json(new { data = new[] { dependency,
                    Entry(402, 302, "textures.zip", "textures"u8.ToArray(), modules: ["pack.mcmeta", "assets"]) } });
            }

            throw new InvalidOperationException("发现未知的 CurseForge 测试请求。");
        }

        private static object Entry(int id, int mod, string name, byte[] data, string version = "1.20.1",
            bool server = false, bool restricted = false, string[]? modules = null) => new
        {
            id, gameId = 432, modId = mod, isAvailable = true, fileName = name, displayName = name, releaseType = 1,
            hashes = new[] { new { algo = 1, value = Convert.ToHexString(SHA1.HashData(data)) } },
            fileDate = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(id),
            fileLength = data.Length, downloadUrl = restricted ? null : $"https://edge.forgecdn.net/{id}",
            gameVersions = new[] { version, "Fabric" }, isServerPack = server,
            modules = (modules ?? []).Select(module => new { name = module })
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
