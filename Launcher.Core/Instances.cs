using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Campfire;

public sealed record GameInstance(Guid Id, string Name, string Version, string? Fabric, string? Server)
{
    public int? MaxMemoryMiB { get; init; }
    public GameLoader? Loader { get; init; }

    public string LaunchVersion => Fabric is { } fabric ? $"fabric-loader-{fabric}-{Version}" : Loader?.ProfileId(Version) ?? Version;
    public string? LoaderDisplay => Fabric is { } fabric ? $"Fabric {fabric}" : Loader?.Display;
    public string Display => LoaderDisplay is { } loader ? $"{Name}  /  {Version} {loader.Split(' ')[0]}" : $"{Name}  /  {Version}";
}

public sealed record GameLoader(string Kind, string Version)
{
    internal string? Name => Kind switch
    {
        "quilt" => "Quilt",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        _ => null
    };
    public string Display => $"{Name} {Version}";
    internal bool IsSupported => Name is not null && IsVersion(Version);
    internal string ProfileId(string minecraft) => Kind switch
    {
        "quilt" => $"quilt-loader-{Version}-{minecraft}",
        "forge" => $"{minecraft}-forge-{Version}",
        "neoforge" when minecraft == "1.20.1" => $"{minecraft}-neoforge-{Version}",
        "neoforge" => $"neoforge-{Version}",
        _ => throw new InvalidDataException("未知的加载器。")
    };

    internal static bool IsVersion(string? value) => value is { Length: > 0 and <= 80 } &&
        System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[0-9]+(?:\.[0-9]+){1,3}(?:[-+][0-9A-Za-z.-]+)?\z");
}

public readonly record struct ServerEndpoint(string Host, int Port)
{
    public override string ToString() => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    public static bool TryParse(string? input, out ServerEndpoint endpoint)
    {
        endpoint = default;
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value) || value.Any(char.IsWhiteSpace)
            || value.IndexOfAny(['/', '\\', '#', '?', '@', '%']) >= 0)
            return false;

        string host = value;
        string? port = null;
        if (value.StartsWith('['))
        {
            int close = value.IndexOf(']');
            if (close < 2 || !IPAddress.TryParse(value[1..close], out var ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return false;
            host = value[1..close];
            if (close < value.Length - 1)
            {
                if (value[close + 1] != ':') return false;
                port = value[(close + 2)..];
            }
        }
        else if (value.Count(c => c == ':') == 1)
        {
            int separator = value.IndexOf(':');
            host = value[..separator];
            port = value[(separator + 1)..];
        }

        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return false;
        int number = 25565;
        if (port is not null && (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out number)
                                 || number is < 1 or > 65535))
            return false;
        endpoint = new ServerEndpoint(host, number);
        return true;
    }
}

public sealed class InstanceStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string Root { get; }
    public string CachePath => Path.Combine(Root, "缓存");
    public string RuntimePath => Path.Combine(Root, "Java");
    private string InstancesPath => Path.Combine(Root, "实例");

    public InstanceStore(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(InstancesPath);
    }

    public string? OfflineName
    {
        get
        {
            var file = Path.Combine(Root, "offline-name.txt");
            if (!File.Exists(file)) return null;
            var name = File.ReadAllText(file).Trim();
            return Accounts.IsOfflineName(name) ? name : null;
        }
        set
        {
            if (value is not null && !Accounts.IsOfflineName(value)) throw new ArgumentException("离线昵称无效。");
            AtomicFile.Write(Path.Combine(Root, "offline-name.txt"), System.Text.Encoding.UTF8.GetBytes(value ?? ""));
        }
    }

    public string GamePath(GameInstance instance) => Path.Combine(InstancePath(instance.Id), "game");
    private string InstancePath(Guid id) => Path.Combine(InstancesPath, id.ToString("N"));

    public IReadOnlyList<GameInstance> Load()
    {
        var result = new List<GameInstance>();
        foreach (var folder in Directory.EnumerateDirectories(InstancesPath))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out var id)) continue;
            var path = Path.Combine(folder, "instance.json");
            if (!File.Exists(path)) continue;
            try
            {
                var instance = JsonSerializer.Deserialize<GameInstance>(File.ReadAllText(path));
                if (instance is { Id: var found } && found == id
                    && VersionCatalog.IsSupported(instance.Version, "release")
                    && (instance.Fabric is null || GameLoader.IsVersion(instance.Fabric))
                    && (instance.Loader is null || instance.Loader.IsSupported && instance.Fabric is null))
                    result.Add(instance);
            }
            catch (JsonException)
            {
                throw new InvalidDataException($"实例配置损坏：{path}");
            }
        }
        return result.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public GameInstance Create(string name, string version, string? fabric)
    {
        var instance = NewInstance(name, version, fabric, null);
        Directory.CreateDirectory(GamePath(instance));
        Save(instance);
        return instance;
    }

    internal async Task<GameInstance> CreateInstalledAsync(string name, string version, string? fabric, GameLoader? loader,
        Func<GameInstance, Task> prepare, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var instance = NewInstance(name, version, fabric, loader);
        Directory.CreateDirectory(GamePath(instance));
        try
        {
            await prepare(instance);
            token.ThrowIfCancellationRequested();
            Save(instance);
            return instance;
        }
        catch
        {
            Directory.Delete(InstancePath(instance.Id), recursive: true);
            throw;
        }
    }

    private static GameInstance NewInstance(string name, string version, string? fabric, GameLoader? loader)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 60) throw new ArgumentException("实例名称必须为 1 至 60 个字符。");
        if (!VersionCatalog.IsSupported(version, "release")) throw new ArgumentException("请选择 1.20.1 或以上的正式版。");
        if (fabric is not null && !GameLoader.IsVersion(fabric) ||
            loader is not null && (!loader.IsSupported || fabric is not null))
            throw new ArgumentException("模组加载器版本无效。");
        return new GameInstance(Guid.NewGuid(), name, version, fabric, null) { Loader = loader };
    }

    public GameInstance SetServer(GameInstance instance, string address)
    {
        address = address.Trim();
        if (address.Length > 0 && !ServerEndpoint.TryParse(address, out _))
            throw new ArgumentException("服务器地址无效。请使用主机名、IP 或 [IPv6]:端口。");
        var updated = instance with { Server = address.Length == 0 ? null : address };
        Save(updated);
        return updated;
    }

    public GameInstance SetMemoryLimit(GameInstance instance, int? memoryMiB)
    {
        if (memoryMiB is < GameMemory.MinMiB or > GameMemory.MaxMiB)
            throw new ArgumentOutOfRangeException(nameof(memoryMiB), "内存上限应在 1.5 至 12 GB 之间。");
        var updated = instance with { MaxMemoryMiB = memoryMiB };
        Save(updated);
        return updated;
    }

    private void Save(GameInstance instance) =>
        AtomicFile.Write(Path.Combine(InstancePath(instance.Id), "instance.json"), JsonSerializer.SerializeToUtf8Bytes(instance, Json));

    public void AddMod(GameInstance instance, string source)
    {
        if (instance.LoaderDisplay is null) throw new InvalidOperationException("请选择有模组加载器的实例。");
        if (!string.Equals(Path.GetExtension(source), ".jar", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 .jar 模组。");
        var directory = Path.Combine(GamePath(instance), "mods");
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, Path.GetFileName(source));
        var staging = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            File.Copy(source, staging);
            File.Move(staging, destination);
        }
        finally { File.Delete(staging); }
    }
}

internal static class AtomicFile
{
    internal static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            File.WriteAllBytes(staging, bytes);
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }
}
