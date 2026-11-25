using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Campfire;

public sealed class ModpackInstaller
{
    private static readonly string[] OverrideFolders = ["overrides/", "client-overrides/"];
    private static readonly char[] InvalidPathChars = Path.GetInvalidFileNameChars();

    private readonly InstanceStore store;
    private readonly HttpClient http;
    private readonly Func<GameInstance, IProgress<string>?, CancellationToken, Task> installGame;

    public ModpackInstaller(InstanceStore store, GameService game, HttpClient http)
        : this(store, http, game.InstallAsync)
    {
    }

    internal ModpackInstaller(InstanceStore store, HttpClient http,
        Func<GameInstance, IProgress<string>?, CancellationToken, Task> installGame)
    {
        this.store = store;
        this.http = http;
        this.installGame = installGame;
    }

    public async Task<GameInstance> InstallAsync(string archivePath, string name, string selectedMinecraft,
        IProgress<string>? status, CancellationToken token)
    {
        status?.Report("正在读取整合包清单…");
        using var archive = ZipFile.OpenRead(archivePath);
        var indexes = archive.Entries.Where(entry => entry.FullName == "modrinth.index.json").ToArray();
        if (indexes.Length != 1 || indexes[0].Length > 16 * 1024 * 1024)
            throw new InvalidDataException("整合包没有有效的 Modrinth 清单。");

        await using var index = indexes[0].Open();
        using var document = await JsonDocument.ParseAsync(index, cancellationToken: token);
        var (fabric, loader, dependencies) = ReadManifest(document.RootElement, selectedMinecraft);
        string cache = Path.Combine(store.CachePath, "整合包依赖");
        var prepared = dependencies.Select(file => new PreparedFile(file.Path, file.Hash,
            cancellation => GetCachedFileAsync(cache, file, cancellation))).ToArray();
        Directory.CreateDirectory(cache);
        return await InstallPreparedAsync(name, selectedMinecraft, fabric, loader, prepared,
            ReadOverrides(archive, OverrideFolders), status, token);
    }

    private Task<GameInstance> InstallPreparedAsync(string name, string minecraft, string? fabric, GameLoader? loader,
        IReadOnlyList<PreparedFile> dependencies, List<(ZipArchiveEntry Entry, string Path)> overrides,
        IProgress<string>? status, CancellationToken token)
    {
        return store.CreateInstalledAsync(name, minecraft, fabric, loader, async instance =>
        {
            string gamePath = store.GamePath(instance);
            status?.Report($"正在准备 {dependencies.Count} 个必需文件…");
            int completed = 0;
            var update = new object();
            await Parallel.ForEachAsync(dependencies.GroupBy(file => file.Key),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                async (group, cancellation) =>
                {
                    string payload = await group.First().Download(cancellation);
                    foreach (var file in group)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        string destination = Path.Combine(gamePath, file.Path);
                        if (file.WorldArchive)
                            await ExtractWorldAsync(payload, Path.ChangeExtension(destination, null), cancellation);
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                            File.Copy(payload, destination);
                        }
                        lock (update)
                            status?.Report($"整合包依赖 {++completed} / {dependencies.Count}  {Path.GetFileName(file.Path)}");
                    }
                });

            status?.Report("正在应用整合包配置…");
            await ExtractFilesAsync(gamePath, overrides, token);
            status?.Report($"正在安装 Minecraft {minecraft} 和加载器…");
            await installGame(instance, status, token);
        }, token);
    }

    private static async Task ExtractWorldAsync(string archivePath, string destination, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var levels = archive.Entries.Where(entry => entry.Name == "level.dat" &&
            entry.FullName.Count(ch => ch == '/') <= 1).ToArray();
        if (levels.Length != 1) throw new InvalidDataException("地图压缩包没有唯一的存档目录。");
        var root = levels[0].FullName[..^"level.dat".Length];
        if (root.Length > 0) _ = RelativePath(root[..^1]);
        await ExtractFilesAsync(destination, ReadOverrides(archive, [root]), token);
    }

    private static async Task ExtractFilesAsync(string destination,
        List<(ZipArchiveEntry Entry, string Path)> files, CancellationToken token)
    {
        foreach (var (entry, relativePath) in files)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(destination, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var source = entry.Open();
            await using var output = File.Create(path);
            await source.CopyToAsync(output, token);
        }
    }

    public async Task<GameInstance> InstallCurseForgeAsync(string archivePath, string name, string? selectedMinecraft,
        CurseForgeMarket source, IProgress<string>? status, CancellationToken token)
    {
        status?.Report("正在读取 CurseForge 整合包清单…");
        using var archive = ZipFile.OpenRead(archivePath);
        var roots = archive.Entries.Where(entry => entry.FullName == "manifest.json").ToArray();
        var indexes = roots.Length > 0 ? roots : archive.Entries
            .Where(entry => entry.FullName.EndsWith("/manifest.json", StringComparison.Ordinal) &&
                entry.FullName.Count(ch => ch == '/') == 1).ToArray();
        if (indexes.Length != 1 || indexes[0].Length > 16 * 1024 * 1024)
            throw new InvalidDataException("压缩包缺少有效的 CurseForge 清单。请选客户端整合包。");
        string root = indexes[0].FullName[..^"manifest.json".Length];
        if (root.Length > 0) _ = RelativePath(root[..^1]);

        await using var index = indexes[0].Open();
        using var document = await JsonDocument.ParseAsync(index, cancellationToken: token);
        var manifest = ReadCurseForgeManifest(document.RootElement, selectedMinecraft);
        var overrides = ReadOverrides(archive, manifest.Overrides is null ? [] : [root + manifest.Overrides],
            root + "manifest.json");

        status?.Report($"正在查询 {manifest.Files.Count} 个 CurseForge 必需文件…");
        var resolved = await source.ResolveAsync(manifest.Files, token);
        string cache = Path.Combine(store.CachePath, "整合包依赖", "CurseForge");
        var dependencies = new List<PreparedFile>(resolved.Count);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dependency in resolved)
        {
            var filename = dependency.File.Name;
            if (filename.Contains('/')) throw new InvalidDataException("CurseForge 返回了无效的文件名称。");
            string path = RelativePath($"{dependency.Folder}/{filename}");
            if (!paths.Add(path)) throw new InvalidDataException($"多个依赖使用了同一个文件名「{filename}」。");
            var folder = Path.Combine(cache, dependency.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            dependencies.Add(new PreparedFile(path, dependency.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellation => source.DownloadAsync(dependency.File, folder, null, cancellation),
                dependency.Folder == "saves" && filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)));
        }
        return await InstallPreparedAsync(name, manifest.Minecraft, manifest.Fabric, manifest.Loader,
            dependencies, overrides, status, token);
    }

    private static (string Minecraft, string? Fabric, GameLoader? Loader, string? Overrides,
        List<(int Project, int File)> Files) ReadCurseForgeManifest(JsonElement manifest, string? selectedMinecraft)
    {
        try
        {
            if (manifest.GetProperty("manifestType").GetString() != "minecraftModpack" ||
                manifest.GetProperty("manifestVersion").GetInt32() != 1)
                throw new InvalidDataException("不支持这个 CurseForge 整合包格式。");

            var settings = manifest.GetProperty("minecraft");
            string? version = settings.GetProperty("version").GetString();
            if (version is null || !VersionCatalog.IsSupported(version, "release") ||
                selectedMinecraft is not null && selectedMinecraft != version)
                throw new InvalidDataException("整合包的 Minecraft 版本必须为 1.20.1 或以上，并与筛选版本匹配。");

            string? fabric = null;
            GameLoader? loader = null;
            if (settings.TryGetProperty("modLoaders", out var loaders))
            {
                var listed = loaders.EnumerateArray().ToArray();
                var primary = listed.Where(item => item.TryGetProperty("primary", out var isPrimary) && isPrimary.GetBoolean()).ToArray();
                if (primary.Length == 0) primary = listed;
                if (primary.Length > 1) throw new InvalidDataException("整合包清单指定了多个主要加载器。");
                if (primary.Length == 1)
                {
                    var id = primary[0].GetProperty("id").GetString()?.Split('-', 2);
                    if (id is not { Length: 2 }) throw new InvalidDataException("CurseForge 加载器编号无效。");
                    var number = id[1];
                    if (id[0] is ("forge" or "neoforge") && number.StartsWith(version + "-", StringComparison.Ordinal))
                        number = number[(version.Length + 1)..];
                    if (!GameLoader.IsVersion(number))
                        throw new InvalidDataException($"清单中的加载器版本「{number}」无效。");
                    switch (id[0])
                    {
                        case "fabric": fabric = number; break;
                        case "quilt":
                        case "forge":
                        case "neoforge": loader = new GameLoader(id[0], number); break;
                        default: throw new InvalidDataException($"此版本暂不支持安装 {id[0]} 整合包。");
                    }
                }
            }

            string? overrides = manifest.TryGetProperty("overrides", out var directory) ? directory.GetString() : null;
            if (overrides is "." or "./") overrides = "";
            else if (!string.IsNullOrEmpty(overrides))
            {
                overrides = overrides.TrimEnd('/');
                _ = RelativePath(overrides);
                overrides += "/";
            }
            else overrides = null;

            var files = new List<(int Project, int File)>();
            foreach (var file in manifest.GetProperty("files").EnumerateArray())
            {
                if (file.TryGetProperty("required", out var required) && !required.GetBoolean()) continue;
                int project = file.GetProperty("projectID").GetInt32();
                int id = file.GetProperty("fileID").GetInt32();
                if (project <= 0 || id <= 0) throw new InvalidDataException("整合包清单有无效的项目或文件编号。");
                files.Add((project, id));
            }
            return (version, fabric, loader, overrides, files.Distinct().ToList());
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("CurseForge 清单缺少必需字段，或字段格式有误。", ex);
        }
    }


    private static (string? Fabric, GameLoader? Loader, List<PackFile> Files) ReadManifest(
        JsonElement manifest, string selectedMinecraft)
    {
        try
        {
            if (manifest.GetProperty("formatVersion").GetInt32() != 1 || manifest.GetProperty("game").GetString() != "minecraft")
                throw new InvalidDataException("不支持这个整合包格式。");

            var required = manifest.GetProperty("dependencies");
            var version = required.GetProperty("minecraft").GetString();
            if (version != selectedMinecraft || !VersionCatalog.IsSupported(selectedMinecraft, "release"))
                throw new InvalidDataException("包内的 Minecraft 版本与市场筛选的版本不一致。");

            string? fabric = null;
            GameLoader? loader = null;
            foreach (var item in required.EnumerateObject())
            {
                if (item.NameEquals("minecraft")) continue;
                var number = item.Value.GetString();
                if (fabric is not null || loader is not null || !GameLoader.IsVersion(number))
                    throw new InvalidDataException("清单中的加载器版本无效，或指定了多个加载器。");
                switch (item.Name)
                {
                    case "fabric-loader": fabric = number; break;
                    case "quilt-loader": loader = new GameLoader("quilt", number!); break;
                    case "forge":
                    case "neoforge": loader = new GameLoader(item.Name, number!); break;
                    default: throw new InvalidDataException($"此版本暂不支持安装 {item.Name} 整合包。");
                }
            }

            return (fabric, loader, ParseFiles(manifest.GetProperty("files")));
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("整合包清单缺少必需字段，或字段格式有误。", ex);
        }
    }

    private static List<PackFile> ParseFiles(JsonElement entries)
    {
        var files = new List<PackFile>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in entries.EnumerateArray())
        {
            string path = RelativePath(file.GetProperty("path").GetString());
            if (file.TryGetProperty("env", out var environment) && environment.TryGetProperty("client", out var support))
            {
                switch (support.GetString())
                {
                    case "optional":
                    case "unsupported": continue;
                    case "required": break;
                    default: throw new InvalidDataException($"无法识别文件的客户端环境标记：{path}");
                }
            }

            string? hash = file.GetProperty("hashes").GetProperty("sha512").GetString();
            if (hash is not { Length: 128 } || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException($"整合包文件没有有效的 SHA-512：{path}");
            var urls = file.GetProperty("downloads").EnumerateArray()
                .Select(url => Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) ? uri : null)
                .OfType<Uri>().Where(uri => IsAllowedHost(uri, redirect: false)).Distinct().ToArray();
            if (urls.Length == 0 || !paths.Add(path))
                throw new InvalidDataException($"整合包文件缺少可用下载地址或路径重复：{path}");
            // Modrinth provides fileSize as a hint. Hashes determine the identity of the payload.
            files.Add(new PackFile(path, hash.ToLowerInvariant(), urls));
        }
        return files;
    }

    private static List<(ZipArchiveEntry Entry, string Path)> ReadOverrides(ZipArchive archive, IReadOnlyList<string> folders, string? excluded = null)
    {
        var files = new List<(ZipArchiveEntry, string)>();
        foreach (string folder in folders)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName == excluded || !entry.FullName.StartsWith(folder, StringComparison.Ordinal) || entry.FullName.EndsWith('/')) continue;
                string target = RelativePath(entry.FullName[folder.Length..]);
                if (!paths.Add(target)) throw new InvalidDataException($"整合包覆盖文件的路径重复：{target}");
                files.Add((entry, target));
            }
        }
        return files;
    }

    private static string RelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("整合包的文件路径为空。");
        var parts = path.Split('/');
        foreach (string part in parts)
        {
            string stem = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            bool device = stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]);
            if (part.Length == 0 || part is "." or ".." || part.Trim() != part || part.EndsWith('.') ||
                part.IndexOfAny(InvalidPathChars) >= 0 || part.Contains('\\') || part.Contains(':') || device)
                throw new InvalidDataException($"整合包中包含无效文件路径：{path}");
        }
        return Path.Combine(parts);
    }

    private async Task<string> GetCachedFileAsync(string folder, PackFile file, CancellationToken token)
    {
        string destination = Path.Combine(folder, file.Hash);
        if (File.Exists(destination) && await HasHashAsync(destination, file.Hash, token))
            return destination;

        Exception? failure = null;
        foreach (var uri in file.Downloads)
        {
            string staging = Path.Combine(folder, $"{Guid.NewGuid():N}.part");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                using var response = await RequestFileAsync(uri, deadline.Token);
                response.EnsureSuccessStatusCode();
                await using (var source = await response.Content.ReadAsStreamAsync(deadline.Token))
                await using (var output = File.Create(staging))
                    await source.CopyToAsync(output, deadline.Token);
                if (!await HasHashAsync(staging, file.Hash, deadline.Token))
                    throw new InvalidDataException("下载文件的 SHA-512 和清单不符。");
                token.ThrowIfCancellationRequested();
                File.Move(staging, destination, overwrite: true);
                return destination;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                failure = ex;
            }
            finally { File.Delete(staging); }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidDataException($"未能下载并验证 {file.Path}。{failure?.Message}", failure);
    }

    private async Task<HttpResponseMessage> RequestFileAsync(Uri url, CancellationToken token)
    {
        for (int redirects = 0; redirects <= 5; redirects++)
        {
            var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.RequestMessage?.RequestUri is { } effectiveUrl && !IsAllowedHost(effectiveUrl, redirect: true))
            {
                response.Dispose();
                throw new InvalidDataException("整合包文件的重定向地址无效。");
            }
            if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Redirect or
                HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || !Uri.TryCreate(url, location, out var target) || !IsAllowedHost(target, redirect: true))
                throw new InvalidDataException("整合包文件的重定向地址无效。");
            url = target;
        }
        throw new InvalidDataException("整合包文件的重定向次数过多。");
    }

    private static bool IsAllowedHost(Uri uri, bool redirect) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        (uri.Host is "cdn.modrinth.com" or "github.com" or "gitlab.com" or "raw.githubusercontent.com" ||
            redirect && uri.Host is ("objects.githubusercontent.com" or "release-assets.githubusercontent.com"));

    private static async Task<bool> HasHashAsync(string path, string expected, CancellationToken token)
    {
        await using var input = File.OpenRead(path);
        return Convert.ToHexString(await SHA512.HashDataAsync(input, token))
            .Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record PreparedFile(string Path, string Key, Func<CancellationToken, Task<string>> Download, bool WorldArchive = false);
    private sealed record PackFile(string Path, string Hash, Uri[] Downloads);
}
