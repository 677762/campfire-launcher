using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Campfire;

public sealed record GameRelease(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("url")] Uri Url,
    [property: JsonPropertyName("sha1")] string Sha1);

public sealed class VersionCatalog(HttpClient http)
{
    private const string Manifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    public static bool IsSupported(string id, string type) =>
        type == "release" && Version.TryParse(id, out var v)
        && v >= new Version(1, 20, 1)
        && v.ToString() == id;

    public async Task<IReadOnlyList<GameRelease>> GetReleasesAsync(CancellationToken token)
    {
        var catalog = await http.GetFromJsonAsync<ManifestData>(Manifest, token)
            ?? throw new InvalidDataException("未收到 Mojang 版本目录。");
        return catalog.Versions.Where(v => IsSupported(v.Id, v.Type)).ToArray();
    }

    public async Task<int> GetJavaMajorAsync(GameRelease release, CancellationToken token)
    {
        if (release.Url.Scheme != Uri.UriSchemeHttps ||
            release.Url.Host is not ("piston-meta.mojang.com" or "launchermeta.mojang.com"))
            throw new InvalidDataException("版本元数据地址不属于 Mojang。");
        var bytes = await http.GetByteArrayAsync(release.Url, token);
        if (!string.Equals(Convert.ToHexString(SHA1.HashData(bytes)), release.Sha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("版本元数据校验失败。");
        using var version = JsonDocument.Parse(bytes);
        return version.RootElement.GetProperty("javaVersion").GetProperty("majorVersion").GetInt32();
    }

    private sealed record ManifestData([property: JsonPropertyName("versions")] GameRelease[] Versions);
}
