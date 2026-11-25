using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace Campfire;

public sealed class CurseForgeMarket(HttpClient http, string apiKey)
{
    private const string BaseUrl = "https://api.curseforge.com/v1";
    private const int MinecraftGame = 432;
    private const int ModpackClass = 4471;
    private const int FilesPageSize = 50;

    public static bool IsKeyValid(string? value) =>
        value is { Length: >= 12 and <= 1024 } && value.All(ch => ch is >= '!' and <= '~');

    public async Task<MarketPage> SearchAsync(string query, string version, string? loader, int index, CancellationToken token)
    {
        ValidateGameVersion(version);
        if (index < 0 || index + ResourceMarket.PageSize > 10000)
            throw new ArgumentException("已到 CurseForge 搜索的页数上限。");
        string uri = $"/mods/search?gameId={MinecraftGame}&classId={ModpackClass}&gameVersion={version}" +
            $"&index={index}&pageSize={ResourceMarket.PageSize}&sortField=2&sortOrder=desc" + LoaderFilter(loader);
        if (!string.IsNullOrWhiteSpace(query)) uri += $"&searchFilter={Uri.EscapeDataString(query.Trim())}";
        var page = await GetAsync<ApiResult<ProjectData[]>>(uri, token);
        var items = (page.Data ?? []).Where(proj => proj.Id > 0 && proj.GameId == MinecraftGame && proj.ClassId == ModpackClass)
            .Select(proj => new MarketProject(
                FormatId(proj.Id), proj.Slug, proj.Name, proj.Authors?.FirstOrDefault()?.Name ?? "", proj.Summary))
            .ToArray();
        int total = Math.Min(page.Pagination?.TotalCount ?? items.Length, 10000 / ResourceMarket.PageSize * ResourceMarket.PageSize);
        return new MarketPage(items, total);
    }

    public async Task<IReadOnlyList<MarketVersion>> GetVersionsAsync(string projectId, string version, string? loader,
        CancellationToken token)
    {
        ValidateGameVersion(version);
        if (!int.TryParse(projectId, NumberStyles.None, CultureInfo.InvariantCulture, out int modId) || modId <= 0)
            throw new InvalidDataException("CurseForge 的项目编号无效。");

        var results = new List<MarketVersion>();
        for (int index = 0; index + FilesPageSize <= 10000; index += FilesPageSize)
        {
            string uri = $"/mods/{modId}/files?gameVersion={version}&index={index}&pageSize={FilesPageSize}" +
                LoaderFilter(loader);
            var page = await GetAsync<ApiResult<FileData[]>>(uri, token);
            var files = page.Data ?? [];
            foreach (var item in files)
            {
                if (item.Id <= 0 || item.ModId != modId || item.GameId != MinecraftGame || item.IsServerPack == true ||
                    item.ParentProjectFileId is > 0 || !item.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    item.GameVersions?.Contains(version, StringComparer.Ordinal) != true)
                    continue;
                results.Add(new MarketVersion(FormatId(item.Id), item.DisplayName,
                    item.ReleaseType switch { 1 => "release", 2 => "beta", 3 => "alpha", _ => "unknown" },
                    item.FileDate, item.GameVersions, loader is null ? [] : [loader], [ToMarketFile(item)]));
            }
            if (files.Length < FilesPageSize || page.Pagination?.TotalCount <= index + FilesPageSize) break;
        }
        return results.DistinctBy(version => version.Id).OrderByDescending(item => item.Published).ToArray();
    }

    internal async Task<IReadOnlyList<Dependency>> ResolveAsync(IEnumerable<(int Project, int File)> references,
        CancellationToken token)
    {
        var result = new List<Dependency>();
        var pairs = references.Distinct().ToArray();
        foreach (var batch in pairs.Chunk(50))
        {
            using var request = BuildRequest(HttpMethod.Post, "/mods/files");
            request.Content = JsonContent.Create(new { fileIds = batch.Select(pair => pair.File).Distinct().ToArray() });
            var response = await SendAsync<ApiResult<FileData[]>>(request, token);
            var found = (response.Data ?? []).Where(file => file.GameId == MinecraftGame)
                .ToLookup(file => (file.ModId, file.Id));
            foreach (var pair in batch)
            {
                var item = found[pair].FirstOrDefault();
                if (item is null || !item.IsAvailable || item.IsServerPack == true || item.DownloadUrl is null)
                    throw new InvalidDataException($"CurseForge 未开放必需文件的下载（项目 {pair.Project}，文件 {pair.File}）。");
                var file = ToMarketFile(item);
                if (!CanDownload(file))
                    throw new InvalidDataException($"CurseForge 未提供可校验的必需文件「{item.FileName}」（文件 {pair.File}）。");

                var modules = (item.Modules ?? []).Select(module => module.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                string folder = file.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ? "mods"
                    : modules.Contains("shaders") ? "shaderpacks"
                    : modules.Contains("pack.mcmeta") && modules.Contains("data") && !modules.Contains("assets") ? "datapacks"
                    : modules.Contains("pack.mcmeta") || modules.Contains("assets") ? "resourcepacks"
                    : modules.Contains("level.dat") || modules.Contains("region") ? "saves"
                    : "mods";
                result.Add(new Dependency(pair.File, folder, file));
            }
        }
        return result;
    }

    internal sealed record Dependency(int Id, string Folder, MarketFile File);

    public static bool CanDownload(MarketFile file) =>
        IsCdn(file.Url) && file.Hashes.Sha1 is { Length: 40 } hash && hash.All(Uri.IsHexDigit) && file.Size > 0;

    public Task<string> DownloadAsync(MarketFile file, string folder, IProgress<double>? progress, CancellationToken token)
    {
        if (!IsKeyValid(apiKey)) throw new InvalidOperationException("请先配置 CurseForge API 密钥。");
        if (!CanDownload(file))
            throw new InvalidDataException("CurseForge 未向第三方开放此文件下载，或文件缺少可校验的信息。");
        return ResourceMarket.DownloadVerifiedAsync(file, folder, HashAlgorithmName.SHA1, file.Hashes.Sha1!,
            FetchFileAsync, IsCdn, progress, token);
    }

    private async Task<HttpResponseMessage> FetchFileAsync(Uri address, CancellationToken token)
    {
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            if (!IsCdn(address)) throw new InvalidDataException("CurseForge 文件的下载地址不在官方 CDN 上。");
            using var message = new HttpRequestMessage(HttpMethod.Get, address);
            message.Headers.Add("x-api-key", apiKey);
            var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                response.Dispose();
                throw new InvalidOperationException("CurseForge 拒绝了此下载。请检查密钥授权和作者的下载权限。");
            }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || !Uri.TryCreate(address, location, out var next))
                throw new InvalidDataException("CurseForge 返回了无效的下载链接。");
            address = next;
        }
        throw new InvalidDataException("CurseForge 文件的重定向次数过多。");
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken token)
    {
        using var request = BuildRequest(HttpMethod.Get, path);
        return await SendAsync<T>(request, token);
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string path)
    {
        if (!IsKeyValid(apiKey)) throw new InvalidOperationException("请先配置 CurseForge API 密钥。");
        var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("CurseForge 未授权访问。请检查 API 密钥是否有效并获准使用。");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("CurseForge 请求过于频繁，请稍后再试。");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token)
            ?? throw new InvalidDataException("CurseForge 返回了空的响应。");
    }

    private static MarketFile ToMarketFile(FileData item) =>
        new(item.FileName, item.IsAvailable ? item.DownloadUrl : null, item.FileLength, true,
            new MarketHashes("") { Sha1 = item.Hashes?.FirstOrDefault(hash => hash.Algo == 1)?.Value });

    private static bool IsCdn(Uri? url) =>
        url is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } &&
        url.Host is "edge.forgecdn.net" or "media.forgecdn.net" or "mediafilez.forgecdn.net" or "mediafiles.forgecdn.net";

    private static string LoaderFilter(string? loader) => loader switch
    {
        "forge" => "&modLoaderType=1",
        "fabric" => "&modLoaderType=4",
        "quilt" => "&modLoaderType=5",
        "neoforge" => "&modLoaderType=6",
        _ => ""
    };

    private static string FormatId(int id) => id.ToString(CultureInfo.InvariantCulture);

    private static void ValidateGameVersion(string version)
    {
        if (!VersionCatalog.IsSupported(version, "release"))
            throw new ArgumentException("请选择 1.20.1 或更新的 Minecraft 正式版。");
    }

    private sealed record ApiResult<T>(T? Data, Pagination? Pagination);
    private sealed record Pagination(int TotalCount);
    private sealed record ProjectData(int Id, int GameId, int ClassId, string Slug, string Name, string Summary, Author[]? Authors);
    private sealed record Author(string Name);
    private sealed record HashData(int Algo, string Value);
    private sealed record ModuleData(string Name);
    private sealed record FileData(int Id, int GameId, int ModId, bool IsAvailable, string DisplayName, string FileName,
        int ReleaseType, HashData[]? Hashes, DateTimeOffset FileDate, long FileLength, Uri? DownloadUrl,
        string[] GameVersions, bool? IsServerPack, int? ParentProjectFileId, ModuleData[]? Modules);
}

