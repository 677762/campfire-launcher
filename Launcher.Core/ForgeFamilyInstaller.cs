using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CmlLib.Core;

namespace Campfire;

internal static class ForgeFamilyInstaller
{
    internal static async Task InstallAsync(GameInstance instance, MinecraftPath path, string cache, string java,
        HttpClient http, CancellationToken token)
    {
        var loader = instance.Loader!;
        string coordinate = $"{instance.Version}-{loader.Version}";
        string artifact = loader.Kind switch
        {
            "forge" => $"https://maven.minecraftforge.net/net/minecraftforge/forge/{coordinate}/forge-{coordinate}",
            "neoforge" when instance.Version == "1.20.1" =>
                $"https://maven.neoforged.net/releases/net/neoforged/forge/{coordinate}/forge-{coordinate}",
            "neoforge" => $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loader.Version}/neoforge-{loader.Version}",
            _ => throw new ArgumentException("未知的加载器。")
        };

        string stage = Path.Combine(cache, "loader-install", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string installer = Path.Combine(stage, "installer.jar");
            string address = artifact + "-installer.jar";
            string hash = (await http.GetStringAsync(address + ".sha1", token)).Trim();
            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException($"{loader.Display} 安装器的校验信息无效。");

            using (var result = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token))
            {
                result.EnsureSuccessStatusCode();
                await using var content = await result.Content.ReadAsStreamAsync(token);
                await using var jar = File.Create(installer);
                await content.CopyToAsync(jar, token);
            }
            if (!Convert.ToHexString(await HashAsync(installer, token)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{loader.Display} 安装器未通过校验。");

            string vanillaFolder = Path.Combine(stage, "versions", instance.Version);
            Directory.CreateDirectory(vanillaFolder);
            File.Copy(path.GetVersionJsonPath(instance.Version), Path.Combine(vanillaFolder, instance.Version + ".json"));
            File.Copy(Path.Combine(path.Versions, instance.Version, instance.Version + ".jar"),
                Path.Combine(vanillaFolder, instance.Version + ".jar"));
            File.WriteAllText(Path.Combine(stage, "launcher_profiles.json"), "{\"profiles\":{}}");

            string log = Path.Combine(stage, "install.log");
            await RunAsync(java, installer, stage, log, loader.Display, token);
            string officialId = loader.Kind == "neoforge" && instance.Version == "1.20.1"
                ? $"{instance.Version}-forge-{loader.Version}" : instance.LaunchVersion;
            string profile = Path.Combine(stage, "versions", officialId, officialId + ".json");
            if (!File.Exists(profile))
                throw new InvalidDataException($"{loader.Display} 安装器未生成预期的版本配置。");

            var json = JsonNode.Parse(await File.ReadAllTextAsync(profile, token));
            if (json?["id"]?.GetValue<string>() != officialId ||
                json["inheritsFrom"]?.GetValue<string>() != instance.Version)
                throw new InvalidDataException("加载器返回的版本与整合包要求不一致。");

            string libraries = Path.Combine(stage, "libraries");
            foreach (string source in Directory.EnumerateFiles(libraries, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                string destination = Path.Combine(path.Library, Path.GetRelativePath(libraries, source));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                {
                    byte[] sourceHash = await HashAsync(source, token);
                    byte[] destinationHash = await HashAsync(destination, token);
                    if (sourceHash.AsSpan().SequenceEqual(destinationHash)) continue;
                }
                File.Move(source, destination, overwrite: true);
            }
            token.ThrowIfCancellationRequested();
            json["id"] = instance.LaunchVersion;
            AtomicFile.Write(path.GetVersionJsonPath(instance.LaunchVersion),
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json));
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    private static async Task RunAsync(string java, string installer, string target, string log, string name,
        CancellationToken token)
    {
        var start = new ProcessStartInfo(java)
        {
            WorkingDirectory = target,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[]
        {
            "-Djava.awt.headless=true", $"-Djava.io.tmpdir={target}", $"-Duser.home={target}",
            "-jar", installer, "--installClient", target
        })
            start.ArgumentList.Add(argument);
        foreach (string key in new[] { "_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS" })
            start.Environment.Remove(key);
        foreach (string key in new[] { "TEMP", "TMP", "APPDATA", "LOCALAPPDATA", "USERPROFILE" })
            start.Environment[key] = target;

        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {name} 安装器。");
        using var writer = TextWriter.Synchronized(new StreamWriter(log));
        var output = Task.WhenAll(CopyAsync(process.StandardOutput), CopyAsync(process.StandardError));
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        finally
        {
            await output;
        }
        if (process.ExitCode != 0)
        {
            writer.Close();
            string failure = string.Join(" ", File.ReadLines(log).TakeLast(5)).Trim();
            throw new InvalidDataException($"{name} 安装失败（退出码 {process.ExitCode}）。{failure}");
        }

        async Task CopyAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
                await writer.WriteLineAsync(line);
        }
    }

    private static async Task<byte[]> HashAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return await SHA1.HashDataAsync(file, token);
    }
}

