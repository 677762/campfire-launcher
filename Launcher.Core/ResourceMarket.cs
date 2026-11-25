using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Campfire;

public sealed class ResourceMarket(HttpClient http)
{
    private const string Api = "https://api.modrinth.com/v2";
    public const int PageSize = 24;

    public async Task<MarketPage> SearchAsync(string kind, string query, string gameVersion, string? loader,
        int offset, CancellationToken token)
    {
        ValidateGameVersion(gameVersion);
        var facets = new List<string[]> { new[] { $"all_project_types:{kind}" }, new[] { $"versions:{gameVersion}" } };
        if (loader is not null) facets.Add([$"categories:{loader}"]);
        var uri = $"{Api}/search?query={Uri.EscapeDataString(query.Trim())}&facets={Encode(facets)}" +
            $"&offset={offset}&limit={PageSize}";
        return await http.GetFromJsonAsync<MarketPage>(uri, token)
            ?? throw new InvalidDataException("Modrinth 没有返回项目列表。");
    }

    public async Task<IReadOnlyList<MarketVersion>> GetVersionsAsync(string projectId, string gameVersion,
        string? loader, CancellationToken token)
    {
        ValidateGameVersion(gameVersion);
        ValidateId(projectId);
        var uri = $"{Api}/project/{projectId}/version?include_changelog=false&game_versions={Encode(new[] { gameVersion })}";
        if (loader is not null) uri += $"&loaders={Encode(new[] { loader })}";
        var versions = await http.GetFromJsonAsync<MarketVersion[]>(uri, token)
            ?? throw new InvalidDataException("Modrinth 没有返回发布版本列表。");

        return versions.Where(v => v.GameVersions.Contains(gameVersion, StringComparer.Ordinal) &&
                (loader is null || v.Loaders.Contains(loader, StringComparer.Ordinal)) && v.Files.Length > 0)
            .OrderByDescending(v => v.Published).ToArray();
    }

    public Task<string> DownloadAsync(MarketFile file, string folder, IProgress<double>? progress,
        CancellationToken token) =>
        DownloadVerifiedAsync(file, folder, HashAlgorithmName.SHA512, file.Hashes.Sha512,
            (url, cancellation) => http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation),
            IsDownloadHost, progress, token);

    internal static async Task<string> DownloadVerifiedAsync(MarketFile file, string folder,
        HashAlgorithmName algorithm, string expected, Func<Uri, CancellationToken, Task<HttpResponseMessage>> fetch,
        Func<Uri?, bool> allowed, IProgress<double>? progress, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(file.Name) || file.Name != file.Name.Trim() || file.Name.EndsWith('.') ||
            file.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(file.Name) != file.Name ||
            !allowed(file.Url) || file.Size <= 0 ||
            expected.Length != (algorithm == HashAlgorithmName.SHA1 ? 40 : 128) || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("下载文件的名称、来源或校验信息无效。");

        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, file.Name);
        if (File.Exists(destination))
        {
            await using var existing = File.OpenRead(destination);
            if (existing.Length == file.Size &&
                Matches(await HashAsync(existing, algorithm, token), expected))
                return destination;
            throw new IOException("下载目录中已有同名文件。请移走该文件后重试。");
        }

        var staging = Path.Combine(folder, $".campfire-{Guid.NewGuid():N}.part");
        try
        {
            using var response = await fetch(file.Url!, token);
            response.EnsureSuccessStatusCode();
            if (!allowed(response.RequestMessage?.RequestUri ?? file.Url) ||
                response.Content.Headers.ContentLength is long length && length != file.Size)
                throw new InvalidDataException("下载文件的来源或长度与版本信息不符。");

            await using var input = await response.Content.ReadAsStreamAsync(token);
            using var hash = IncrementalHash.CreateHash(algorithm);
            long received = 0;
            int lastPercent = -1;
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[65536];
                while (true)
                {
                    int count = await input.ReadAsync(buffer.AsMemory(), token);
                    if (count == 0) break;
                    received += count;
                    if (received > file.Size) throw new InvalidDataException("下载文件超出了预期大小。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    int percent = (int)(100.0 * received / file.Size);
                    if (percent == lastPercent) continue;
                    progress?.Report(percent);
                    lastPercent = percent;
                }
            }
            if (received != file.Size || !Matches(hash.GetHashAndReset(), expected))
                throw new InvalidDataException("下载文件校验失败。请重试。");
            token.ThrowIfCancellationRequested();
            File.Move(staging, destination);
            return destination;
        }
        finally
        {
            File.Delete(staging);
        }
    }

    public static void ValidateId(string id)
    {
        if (string.IsNullOrEmpty(id) || !id.All(char.IsAsciiLetterOrDigit))
            throw new InvalidDataException("Modrinth 项目或版本编号无效。");
    }

    private static bool IsDownloadHost(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", Host: "cdn.modrinth.com", IsDefaultPort: true, UserInfo.Length: 0 };

    private static ValueTask<byte[]> HashAsync(Stream source, HashAlgorithmName algorithm, CancellationToken token) =>
        algorithm == HashAlgorithmName.SHA1 ? SHA1.HashDataAsync(source, token) : SHA512.HashDataAsync(source, token);

    private static bool Matches(byte[] hash, string expected) =>
        Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static string Encode<T>(T value) => Uri.EscapeDataString(JsonSerializer.Serialize(value));

    private static void ValidateGameVersion(string version)
    {
        if (!VersionCatalog.IsSupported(version, "release"))
            throw new ArgumentException("请选择 1.20.1 或更新的 Minecraft 正式版。");
    }
}

public sealed record MarketPage(
    [property: JsonPropertyName("hits")] MarketProject[] Hits,
    [property: JsonPropertyName("total_hits")] int Total);

public sealed record MarketProject(
    [property: JsonPropertyName("project_id")] string Id,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("description")] string Description);

public sealed record MarketVersion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version_number")] string Number,
    [property: JsonPropertyName("version_type")] string Channel,
    [property: JsonPropertyName("date_published")] DateTimeOffset Published,
    [property: JsonPropertyName("game_versions")] string[] GameVersions,
    [property: JsonPropertyName("loaders")] string[] Loaders,
    [property: JsonPropertyName("files")] MarketFile[] Files);

public sealed record MarketFile(
    [property: JsonPropertyName("filename")] string Name,
    [property: JsonPropertyName("url")] Uri? Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("primary")] bool Primary,
    [property: JsonPropertyName("hashes")] MarketHashes Hashes);

public sealed record MarketHashes([property: JsonPropertyName("sha512")] string Sha512)
{
    internal string? Sha1 { get; init; }
}
