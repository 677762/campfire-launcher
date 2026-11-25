using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Campfire;

public partial class MarketWindow : Window
{
    private sealed record Choice(string Name, string? Value);
    private sealed record Query(Choice Kind, string Text, string GameVersion, Choice Loader, bool CurseForge);
    private sealed record ProjectRow(MarketProject Project)
    {
        private ResourceChinese.Entry? Translation { get; } = ResourceChinese.Find(Project);
        public string Name => Translation?.Name ?? Project.Title;
        public string Summary => Translation?.Summary ?? Project.Description;
        public string Subtitle => Original.Length == 0 ? Project.Author : Original;
        public string Original => Translation is null || Name == Project.Title ? "" : Project.Title;
    }
    private sealed record VersionRow(MarketVersion Version)
    {
        public string Number => Version.Number;
        public string Detail => $"{ChannelLabel(Version.Channel)}  {Version.Published.ToLocalTime():yyyy-MM-dd}";
    }
    private sealed record FileRow(MarketFile File)
    {
        public string Label => $"{File.Name}  ({File.Size / 1024d:N0} KB)";
    }

    private static readonly Choice[] Kinds =
    [
        new("模组", "mod"), new("整合包", "modpack"), new("服务器插件", "plugin"),
        new("数据包", "datapack"), new("资源包", "resourcepack"), new("光影包", "shader")
    ];
    private static readonly Choice[] CurseKinds = [Kinds[1]];
    private static readonly Choice Any = new("不限", null);
    private static readonly Choice[] ModLoaders =
        [Any, new("Fabric", "fabric"), new("Forge", "forge"), new("NeoForge", "neoforge"), new("Quilt", "quilt")];
    private static readonly Choice[] PluginLoaders =
        [Any, new("Paper", "paper"), new("Spigot", "spigot"), new("Bukkit", "bukkit"),
            new("Purpur", "purpur"), new("Folia", "folia")];

    private static readonly HttpClient Http = CreateHttp();
    private readonly ResourceMarket market = new(Http);
    private readonly ModpackInstaller packs;
    private readonly CurseForgeCredentials credentials;
    private CurseForgeMarket? curseForge;
    private readonly Action<GameInstance> showInstalled;
    public bool InstallingPack { get; private set; }
    private readonly string downloadRoot;
    private readonly bool preferFabric;
    private CancellationTokenSource? operation;
    private Query? applied;
    private int offset;
    private int total;
    private bool closed;
    private bool ready;

    public MarketWindow(InstanceStore store, GameService game, IReadOnlyList<string> versions, string initialVersion,
        bool preferFabric, bool modpacks, Action<GameInstance> showInstalled)
    {
        InitializeComponent();
        this.preferFabric = preferFabric;
        packs = new ModpackInstaller(store, game, Http);
        credentials = new CurseForgeCredentials(store.Root);
        if (credentials.Read() is { } key) curseForge = new CurseForgeMarket(Http, key);
        this.showInstalled = showInstalled;
        downloadRoot = Path.Combine(store.Root, "下载");
        GameBox.ItemsSource = versions.Append(initialVersion).Distinct().ToArray();
        GameBox.SelectedItem = initialVersion;
        KindBox.ItemsSource = Kinds;
        KindBox.SelectedIndex = modpacks ? 1 : 0;
        ready = true;
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CampfireLauncher/1.0 (Windows launcher)");
        return http;
    }

    private async void LoadMarket(object sender, RoutedEventArgs e) => await SearchAsync();
    internal async void ShowModpacks()
    {
        if (operation is not null || KindBox.SelectedItem is Choice { Value: "modpack" }) return;
        KindBox.SelectedItem = Kinds[1];
        ClearResults();
        await SearchAsync();
    }

    private bool BrowseCurseForgeOnWeb => CurseForgeSource.IsChecked == true && curseForge is null;

    private async void Search(object sender, RoutedEventArgs e)
    {
        if (BrowseCurseForgeOnWeb)
        {
            OpenCurseForgeSearch();
            return;
        }
        await SearchAsync();
    }

    private void OpenCurseForgeSearch()
    {
        string address = "https://www.curseforge.com/minecraft/modpacks";
        string query = ResourceChinese.SearchText(QueryBox.Text);
        if (!string.IsNullOrWhiteSpace(query))
            address = "https://www.curseforge.com/minecraft/search?class=modpacks&search=" + Uri.EscapeDataString(query);
        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            SetStatus("无法打开浏览器。请在浏览器中访问 curseforge.com。");
        }
    }

    private void UseModrinth(object sender, RoutedEventArgs e) => ModrinthSource.IsChecked = true;

    private async void QueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (BrowseCurseForgeOnWeb) OpenCurseForgeSearch();
        else await SearchAsync();
    }

    private void KindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindBox.SelectedItem is not Choice kind) return;
        var loaderChoices = kind.Value switch
        {
            "plugin" => PluginLoaders,
            "mod" or "modpack" => ModLoaders,
            _ => new[] { Any }
        };
        LoaderLabel.Content = kind.Value == "plugin" ? "服务端" : "加载器";
        LoaderBox.ItemsSource = loaderChoices;
        LoaderBox.SelectedItem = kind.Value == "mod" && preferFabric ? ModLoaders[1] : Any;
        LoaderBox.IsEnabled = loaderChoices.Length > 1;
    }

    private async void SourceChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || operation is not null) return;
        bool curse = CurseForgeSource.IsChecked == true;
        KindBox.ItemsSource = curse ? CurseKinds : Kinds;
        KindBox.SelectedIndex = curse ? 0 : 1;
        KindBox.IsEnabled = !curse;
        CurseAccessButton.Visibility = curse ? Visibility.Visible : Visibility.Collapsed;
        ClearResults();
        await SearchAsync();
    }

    private async void EditCurseForgeAccess(object sender, RoutedEventArgs e)
    {
        if (operation is not null) return;
        var dialog = new CurseForgeAccess(curseForge is not null) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            credentials.Save(dialog.ApiKey);
            curseForge = credentials.Read() is { } key ? new CurseForgeMarket(Http, key) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            SetStatus("无法保存 CurseForge 访问设置，请检查 F 盘目录是否可写。");
            return;
        }
        ClearResults();
        await SearchAsync();
    }

    private void ClearResults()
    {
        applied = null;
        offset = total = 0;
        ProjectList.ItemsSource = null;
        ResultsText.Text = "搜索结果";
        PageText.Text = "";
        ClearDetails();
        UpdateControls();
    }

    private async Task SearchAsync()
    {
        if (!ready || operation is not null || KindBox.SelectedItem is not Choice kind ||
            LoaderBox.SelectedItem is not Choice loader) return;
        bool curse = CurseForgeSource.IsChecked == true;
        UpdateControls();
        if (BrowseCurseForgeOnWeb)
        {
            SetStatus("官网可以直接浏览。篝火营地内安装需要 CurseForge 授权。");
            return;
        }
        await ShowPageAsync(new Query(kind, ResourceChinese.SearchText(QueryBox.Text), GameBox.Text.Trim(), loader, curse), 0);
    }

    private async void Next(object sender, RoutedEventArgs e)
    {
        if (applied is not null) await ShowPageAsync(applied, offset + ResourceMarket.PageSize);
    }

    private async void Previous(object sender, RoutedEventArgs e)
    {
        if (applied is not null) await ShowPageAsync(applied, offset - ResourceMarket.PageSize);
    }

    private Task ShowPageAsync(Query query, int pageOffset) => RunAsync(
        query.CurseForge ? "正在搜索 CurseForge…" : "正在搜索 Modrinth…", async token =>
    {
        var result = query.CurseForge
            ? await curseForge!.SearchAsync(query.Text, query.GameVersion, query.Loader.Value, pageOffset, token)
            : await market.SearchAsync(query.Kind.Value!, query.Text, query.GameVersion, query.Loader.Value, pageOffset, token);
        applied = query;
        offset = pageOffset;
        total = result.Total;
        ProjectList.ItemsSource = result.Hits.Select(project => new ProjectRow(project)).ToArray();
        ClearDetails();
        ResultsText.Text = $"{query.Kind.Name}  /  {query.GameVersion}" +
            (query.Loader.Value is null ? "" : $"  /  {query.Loader.Name}");
        PageText.Text = total == 0 ? "" : $"第 {offset / ResourceMarket.PageSize + 1} 页";
        SetStatus(total == 0 ? "没有找到匹配的项目。可以换个名称或加载器再搜。" : $"共找到 {total:N0} 个项目。");
    });

    private async void ProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (operation is not null || applied is not { } query || ProjectList.SelectedItem is not ProjectRow row)
            return;
        ClearDetails();
        ProjectTitle.Text = row.Name;
        ProjectSubtitle.Text = row.Original.Length == 0 ? row.Project.Author
            : string.Join(" · ", new[] { row.Original, row.Project.Author }.Where(value => value.Length > 0));
        ProjectSummary.Text = row.Summary;
        ProjectSummary.ToolTip = row.Project.Description;
        await RunAsync("正在获取发布版本…", async token =>
        {
            var versions = query.CurseForge
                ? await curseForge!.GetVersionsAsync(row.Project.Id, query.GameVersion, query.Loader.Value, token)
                : await market.GetVersionsAsync(row.Project.Id, query.GameVersion, query.Loader.Value, token);
            var rows = versions.Select(v => new VersionRow(v)).ToArray();
            VersionList.ItemsSource = rows;
            VersionRow? recommended = null;
            if (query.Kind.Value == "modpack")
            {
                var downloadable = rows.Where(candidate => candidate.Version.Files.Any(file =>
                {
                    var option = new FileRow(file);
                    return IsPack(query, option) && CanDownload(query, option);
                })).ToArray();
                recommended = downloadable.FirstOrDefault(v => v.Version.Channel == "release") ?? downloadable.FirstOrDefault();
                if (recommended is not null)
                {
                    VersionList.SelectedItem = recommended;
                    VersionList.ScrollIntoView(recommended);
                }
            }
            SetStatus(recommended is not null
                ? $"已选 {recommended.Number}（{ChannelLabel(recommended.Version.Channel)}）。可直接安装，也可以换版本。"
                : rows.Length == 0 ? "这个项目没有与当前游戏版本和加载器兼容的发布版。"
                : query.Kind.Value == "modpack" ? "此项目的兼容版本暂无法直接安装。"
                : $"有 {rows.Length} 个兼容的发布版本。请选择一项。");
        });
    }

    private void ClearDetails()
    {
        ProjectTitle.Text = "选择一个项目";
        ProjectSubtitle.Text = "";
        ProjectSummary.Text = "";
        ProjectSummary.ToolTip = null;
        VersionList.ItemsSource = null;
        FileBox.ItemsSource = null;
    }

    private void VersionChanged(object sender, SelectionChangedEventArgs e)
    {
        FileBox.ItemsSource = VersionList.SelectedItem is VersionRow version
            ? version.Version.Files.OrderByDescending(file => file.Primary).Select(file => new FileRow(file)).ToArray()
            : null;
        if (applied is { Kind.Value: "modpack" } query)
            FileBox.SelectedItem = FileBox.Items.OfType<FileRow>().FirstOrDefault(file => IsPack(query, file) && CanDownload(query, file))
                ?? FileBox.Items.OfType<FileRow>().FirstOrDefault();
        else
            FileBox.SelectedIndex = FileBox.Items.Count > 0 ? 0 : -1;
        UpdateControls();
    }

    private void FileChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateControls();
        if (applied is { CurseForge: true } query && FileBox.SelectedItem is FileRow file)
            SetStatus(CanDownload(query, file) ? "可安装所选发布版本。" : "CurseForge 未开放此版本下载，或未提供文件校验信息。");
    }

    private async void Download(object sender, RoutedEventArgs e)
    {
        if (applied is not { } query || ProjectList.SelectedItem is not ProjectRow row ||
            VersionList.SelectedItem is not VersionRow version || FileBox.SelectedItem is not FileRow file) return;

        await RunAsync($"正在下载 {file.File.Name}…", async token =>
        {
            var path = await DownloadSelectionAsync(query, row.Project, version, file, token);
            SetStatus($"已下载 {path}");
        }, TimeSpan.FromMinutes(20));
    }

    private async void InstallPack(object sender, RoutedEventArgs e)
    {
        if (applied is not { Kind.Value: "modpack" } query || ProjectList.SelectedItem is not ProjectRow row ||
            VersionList.SelectedItem is not VersionRow version || FileBox.SelectedItem is not FileRow file ||
            !IsPack(query, file) || !CanDownload(query, file)) return;

        await RunAsync("正在下载整合包…", async token =>
        {
            InstallingPack = true;
            try
            {
                string archive = await DownloadSelectionAsync(query, row.Project, version, file, token);
                string name = $"{row.Name} {version.Number}".Trim();
                if (name.Length > 60) name = name[..60].TrimEnd();
                Progress.IsIndeterminate = true;
                var status = new Progress<string>(message =>
                {
                    if (InstallingPack && !token.IsCancellationRequested) SetStatus(message);
                });
                var instance = await Task.Run(() => query.CurseForge
                    ? packs.InstallCurseForgeAsync(archive, name, query.GameVersion, curseForge!, status, token)
                    : packs.InstallAsync(archive, name, query.GameVersion, status, token), token);
                showInstalled(instance);
                ReturnButton.Visibility = Visibility.Visible;
                SetStatus($"已安装「{instance.Name}」。返回启动器后即可启动。");
            }
            finally { InstallingPack = false; }
        }, TimeSpan.FromMinutes(35));
    }

    private async Task<string> DownloadSelectionAsync(Query query, MarketProject project, VersionRow version,
        FileRow file, CancellationToken token)
    {
        ResourceMarket.ValidateId(project.Id);
        ResourceMarket.ValidateId(version.Version.Id);
        var category = Path.Combine(downloadRoot, query.Kind.Name);
        if (query.CurseForge) category = Path.Combine(category, "CurseForge");
        var folder = Path.Combine(category, project.Id, version.Version.Id);
        Progress.Value = 0;
        Progress.Visibility = Visibility.Visible;
        var progress = new Progress<double>(percent => Progress.Value = percent);
        return query.CurseForge
            ? await curseForge!.DownloadAsync(file.File, folder, progress, token)
            : await market.DownloadAsync(file.File, folder, progress, token);
    }

    private static bool IsPack(Query query, FileRow file) =>
        file.File.Name.EndsWith(query.CurseForge ? ".zip" : ".mrpack", StringComparison.OrdinalIgnoreCase);

    private static bool CanDownload(Query query, FileRow file) => !query.CurseForge || CurseForgeMarket.CanDownload(file.File);

    private async Task RunAsync(string starting, Func<CancellationToken, Task> run, TimeSpan? limit = null)
    {
        if (operation is not null || closed) return;
        using var cts = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(35));
        operation = cts;
        ReturnButton.Visibility = Visibility.Collapsed;
        SetStatus(starting);
        UpdateControls();
        try
        {
            await run(cts.Token);
        }
        catch (OperationCanceledException)
        {
            SetStatus("操作已取消或超时。可以重试。");
        }
        catch (HttpRequestException ex)
        {
            var reason = ex.StatusCode is { } code
                ? $"HTTP {(int)code}"
                : "连接失败";
            SetStatus($"下载或查询失败（{reason}）。请重试。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or JsonException or InvalidOperationException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetStatus(ex.Message);
        }
        finally
        {
            operation = null;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Hidden;
            UpdateControls();
        }
    }

    private void SetStatus(string text)
    {
        if (closed) return;
        StatusText.Text = text;
        StatusText.ToolTip = text;
    }

    private void UpdateControls()
    {
        if (!ready || closed) return;
        bool idle = operation is null;
        SourcePanel.IsEnabled = CurseAccessButton.IsEnabled = SearchPanel.IsEnabled = ProjectList.IsEnabled =
            VersionList.IsEnabled = FileBox.IsEnabled = idle;
        PreviousButton.IsEnabled = idle && offset > 0;
        NextButton.IsEnabled = idle && offset + ResourceMarket.PageSize < total;
        bool pack = KindBox.SelectedItem is Choice { Value: "modpack" };
        InstallPackButton.Visibility = pack ? Visibility.Visible : Visibility.Collapsed;
        bool canDownload = idle && applied is { } query && FileBox.SelectedItem is FileRow file && CanDownload(query, file);
        InstallPackButton.IsEnabled = canDownload && pack && IsPack(applied!, (FileRow)FileBox.SelectedItem);
        DownloadButton.Content = pack ? "仅下载" : "下载选中版本";
        DownloadButton.IsEnabled = canDownload;

        bool webSearch = BrowseCurseForgeOnWeb;
        CatalogPanel.Visibility = webSearch ? Visibility.Collapsed : Visibility.Visible;
        CurseWelcome.Visibility = webSearch ? Visibility.Visible : Visibility.Collapsed;
        SearchButton.Content = webSearch ? "官网搜索" : "搜索";
        GameBox.IsEnabled = !webSearch;
        LoaderBox.IsEnabled = !webSearch && LoaderBox.Items.Count > 1;
        CancelButton.IsEnabled = !idle;
        CancelButton.Visibility = ReturnButton.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string ChannelLabel(string channel) => channel switch
    {
        "release" => "正式发布",
        "beta" => "测试版",
        "alpha" => "早期测试版",
        _ => "其他发布"
    };

    private void OpenDownloads(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(downloadRoot);
            Process.Start(new ProcessStartInfo(downloadRoot) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SetStatus(ex.Message);
        }
    }

    private void BackToLauncher(object sender, RoutedEventArgs e) => Close();
    private void Cancel(object sender, RoutedEventArgs e) => operation?.Cancel();

    private void MarketClosing(object? sender, CancelEventArgs e)
    {
        if (!InstallingPack) return;
        e.Cancel = true;
        operation?.Cancel();
        SetStatus("正在取消安装并清理实例…");
    }

    private void MarketClosed(object? sender, EventArgs e)
    {
        closed = true;
        operation?.Cancel();
    }
}