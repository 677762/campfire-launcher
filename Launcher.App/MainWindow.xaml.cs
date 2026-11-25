using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using CmlLib.Core.Auth;
using Microsoft.Win32;

namespace Campfire;

public partial class MainWindow : Window
{
    private readonly InstanceStore store;
    private readonly GameService game;
    private CancellationTokenSource? work;
    private MarketWindow? marketWindow;
    private GameInstance? selected;
    private MSession? session;
    private readonly string? clientId;
    private bool offline;
    private bool playing;
    private int? hostedLanPort;
    private CancellationTokenSource? hostSharing;
    private bool CanUseRemoteLan => offline && selected is { Version: "1.20.1", LoaderDisplay: null };

    public MainWindow()
    {
        InitializeComponent();
        store = new InstanceStore(GetDataPath());
        game = new GameService(store);
        DataPathText.Text = store.Root;
        clientId = ReadClientId(store.Root);
        LoginButton.ToolTip = clientId is null ? "此发行版还未启用 Microsoft 登录。" : "在系统浏览器中登录";
        OfflineNameBox.Text = store.OfflineName ?? "";
        if (Accounts.IsOfflineName(OfflineNameBox.Text))
        {
            session = Accounts.SignInOffline(OfflineNameBox.Text);
            offline = true;
        }
        ShowAccount();
        RefreshInstances();
    }

    private static string GetDataPath()
    {
        var root = Environment.GetEnvironmentVariable("CAMPFIRE_DATA");
        if (!string.IsNullOrWhiteSpace(root)) return Path.GetFullPath(root);
        var portable = Path.Combine(AppContext.BaseDirectory, "portable-root.txt");
        return File.Exists(portable)
            ? Path.GetFullPath(File.ReadAllText(portable).Trim(), AppContext.BaseDirectory)
            : Path.Combine(AppContext.BaseDirectory, "Data");
    }

    private static string? ReadClientId(string dataRoot)
    {
        const string fileName = "microsoft-app-id.txt";
        foreach (var root in new[] { AppContext.BaseDirectory, dataRoot })
        {
            var file = Path.Combine(root, fileName);
            if (File.Exists(file) && Guid.TryParse(File.ReadAllText(file).Trim(), out var id) && id != Guid.Empty)
                return id.ToString("D");
        }
        return null;
    }

    private async void Initialize(object sender, RoutedEventArgs e) => await LoadVersionsAsync();
    private async void ReloadVersions(object sender, RoutedEventArgs e) => await LoadVersionsAsync();

    private Task LoadVersionsAsync() => RunAsync("正在获取 Mojang 版本目录…", async (token, _) =>
    {
        var versions = await game.Catalog.GetReleasesAsync(token);
        VersionBox.ItemsSource = versions;
        VersionBox.SelectedItem = versions.FirstOrDefault(v => v.Id == "1.20.1") ?? versions.FirstOrDefault();
        return $"找到 {versions.Count} 个可选正式版。";
    });

    private void RefreshInstances(Guid? id = null)
    {
        var list = store.Load();
        InstanceList.ItemsSource = list;
        InstanceList.SelectedItem = list.FirstOrDefault(i => i.Id == id) ?? list.FirstOrDefault();
        if (id.HasValue && InstanceList.SelectedItem is { } item) InstanceList.ScrollIntoView(item);
        UpdateControls();
    }

    private void SelectInstance(object sender, SelectionChangedEventArgs e)
    {
        selected = InstanceList.SelectedItem as GameInstance;
        InstanceTitle.Text = selected?.Name ?? "选择一个游戏实例";
        InstanceDetails.Text = selected is null ? "也可以从左侧创建一个新实例。"
            : selected.LoaderDisplay is { } loader ? $"{selected.Version} · {loader}" : $"{selected.Version} 原版";
        ServerBox.Text = selected?.Server ?? "";
        RamBox.SelectedValue = selected?.MaxMemoryMiB?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "auto";
        UpdateControls();
    }

    private async void CreateInstance(object sender, RoutedEventArgs e)
    {
        if (VersionBox.SelectedItem is not GameRelease release) return;
        string name = NewName.Text;
        bool fabric = UseFabric.IsChecked == true;
        await RunAsync("正在准备新实例…", async (token, _) =>
        {
            string? loader = null;
            if (fabric)
            {
                var versions = await game.GetFabricLoadersAsync(release.Id, token);
                loader = versions.FirstOrDefault() ?? throw new InvalidOperationException("这个游戏版本没有稳定的 Fabric Loader。");
            }
            token.ThrowIfCancellationRequested();
            var instance = store.Create(name, release.Id, loader);
            RefreshInstances(instance.Id);
            return $"已创建“{instance.Name}”。可以安装游戏。";
        });
    }

    private void SignInOffline(object sender, RoutedEventArgs e) => Try(() =>
    {
        var name = OfflineNameBox.Text.Trim();
        var profile = Accounts.SignInOffline(name);
        store.OfflineName = name;
        session = profile;
        offline = true;
        ShowAccount();
        StatusText.Text = "已切换至离线身份。";
        UpdateControls();
    });

    private void ShowAccount()
    {
        AccountText.Text = session is null ? "输入玩家名即可离线登录。"
            : $"{(offline ? "离线" : "Microsoft")} · {session.Username}";
    }

    private async void SignIn(object sender, RoutedEventArgs e)
    {
        if (clientId is not { } id) return;
        await RunAsync("请在系统浏览器中完成 Microsoft 登录…", async (token, _) =>
        {
            try { session = await Accounts.SignInAsync(id, token); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                throw new InvalidOperationException("登录未完成。请确认已在浏览器授权，且账号具备 Minecraft Java 版档案。");
            }
            offline = false;
            ShowAccount();
            return "Microsoft 登录成功。";
        });
    }

    private void SignOut(object sender, RoutedEventArgs e) => Try(() =>
    {
        if (offline) store.OfflineName = null;
        session = null;
        offline = false;
        ShowAccount();
        StatusText.Text = "已退出启动器中的游戏会话。";
        UpdateControls();
    });

    private async void InstallGame(object sender, RoutedEventArgs e)
    {
        if (selected is not { } instance) return;
        await RunAsync("正在准备游戏文件…", async (token, progress) =>
        {
            await game.InstallAsync(instance, progress, token);
            return $"{instance.LaunchVersion} 安装及检查完成。";
        });
    }

    private async void LaunchGame(object sender, RoutedEventArgs e) => await PlayAsync(null);

    private async void JoinGame(object sender, RoutedEventArgs e)
    {
        if (!ServerEndpoint.TryParse(ServerBox.Text, out var address))
        {
            StatusText.Text = "请输入有效的服务器地址。";
            return;
        }
        if (offline && LanRooms.Items.OfType<LanRoom>().Any(room => room.Endpoint == address))
        {
            await PlayAsync(null, joinViaGame: true);
            return;
        }
        await PlayAsync(address);
    }

    private async void ScanLan(object sender, RoutedEventArgs e) =>
        await RunAsync("正在查找局域网中的 Minecraft 房间…", async (token, _) =>
        {
            LanRooms.ItemsSource = null;
            LanRooms.Visibility = JoinLanButton.Visibility = Visibility.Collapsed;
            var rooms = await LanDiscovery.DiscoverAsync(TimeSpan.FromSeconds(5), token);
            LanRooms.ItemsSource = rooms;
            if (rooms.Count == 0) return "没有发现房间。请让房主先在游戏中开放局域网。";
            LanRooms.Visibility = JoinLanButton.Visibility = Visibility.Visible;
            LanRooms.SelectedIndex = 0;
            return $"找到 {rooms.Count} 个房间。";
        });

    private void SelectLan(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private async void JoinLan(object sender, RoutedEventArgs e)
    {
        if (LanRooms.SelectedItem is LanRoom room)
            await PlayAsync(offline ? null : room.Endpoint, joinViaGame: offline);
    }

    private async void JoinRemoteLan(object sender, RoutedEventArgs e)
    {
        if (!CanUseRemoteLan) return;
        if (!RemoteLanBridge.TryParseAddress(RemoteAddressBox.Text, out var address))
        {
            StatusText.Text = "请粘贴房主从启动器复制的 Tailscale 地址和端口。";
            return;
        }
        await PlayAsync(null, joinViaGame: true, remoteRoom: address);
    }

    private async void ShareRemoteLan(object sender, RoutedEventArgs e)
    {
        if (hostSharing is { } active)
        {
            active.Cancel();
            return;
        }
        if (!CanUseRemoteLan || !playing || hostedLanPort is not { } port) return;

        using var sharing = new CancellationTokenSource();
        hostSharing = sharing;
        StatusText.Text = "正在通过 Tailscale 共享本地世界…";
        UpdateControls();
        try
        {
            await TailnetRoom.ShareAsync(port, invite =>
            {
                HostedAddressBox.Text = invite;
                StatusText.Text = "异地房间已共享。复制房间地址发给好友。";
                UpdateControls();
            }, sharing.Token);
        }
        catch (OperationCanceledException) when (sharing.IsCancellationRequested)
        {
            if (playing) StatusText.Text = "已停止共享异地房间。";
        }
        catch (Exception ex) { StatusText.Text = Friendly(ex); }
        finally
        {
            hostSharing = null;
            HostedAddressBox.Clear();
            UpdateControls();
        }
    }

    private void CopyRemoteAddress(object sender, RoutedEventArgs e) => Try(() =>
    {
        Clipboard.SetText(HostedAddressBox.Text);
        StatusText.Text = "异地房间地址已复制。";
    });

    private Task PlayAsync(ServerEndpoint? address, bool joinViaGame = false, IPEndPoint? remoteRoom = null)
    {
        if (selected is not { } instance || session is not { } login)
            return Task.CompletedTask;
        var appId = offline ? null : clientId;
        bool watchForHosting = CanUseRemoteLan && !joinViaGame && address is null;
        return RunAsync(remoteRoom is null ? "正在准备游戏…" : "正在连接异地房间…", async (token, progress) =>
        {
            if (remoteRoom is not null) await RemoteLanBridge.CheckReachableAsync(remoteRoom, token);
            var joinHint = remoteRoom is null
                ? "在游戏的「多人游戏」列表选择同名局域网房间。"
                : $"在游戏的「多人游戏」列表选择“{RemoteLanBridge.RoomName}”。";
            IProgress<int?> lan = new Progress<int?>(port =>
            {
                if (!playing) return;
                hostedLanPort = port;
                if (port is null) hostSharing?.Cancel();
                else StatusText.Text = "世界已对局域网开放。回到启动器点击「共享异地房间」。";
                UpdateControls();
            });
            Task<int> Launch() => game.LaunchAsync(instance, login, appId, address, joinViaGame ? null : progress, () =>
            {
                playing = true;
                if (joinViaGame) StatusText.Text = joinHint;
                UpdateControls();
            }, token, watchForHosting ? lan.Report : null);

            var exitCode = remoteRoom is null ? await Launch() : await RemoteLanBridge.RunAsync(remoteRoom, Launch, token);
            return exitCode == 0 ? "游戏已正常退出。" : $"游戏退出码 {exitCode}。请查看实例目录下的 launcher-logs。";
        });
    }

    private void SaveServer(object sender, RoutedEventArgs e)
    {
        if (selected is not { } instance) return;
        Try(() =>
        {
            var updated = store.SetServer(instance, ServerBox.Text);
            RefreshInstances(updated.Id);
            StatusText.Text = updated.Server is null ? "已清除服务器地址。" : "已保存服务器地址。";
        });
    }

    private void SaveMemory(object sender, RoutedEventArgs e)
    {
        if (selected is not { } instance) return;
        Try(() =>
        {
            int? limit = int.TryParse(RamBox.SelectedValue as string, out var amount) ? amount : null;
            var updated = store.SetMemoryLimit(instance, limit);
            RefreshInstances(updated.Id);
            StatusText.Text = $"下一次启动的 Java 堆上限约为 {GameMemory.LimitMiB(updated, store.GamePath(updated)) / 1024d:0.##} GB。";
        });
    }

    private void ImportMod(object sender, RoutedEventArgs e)
    {
        if (selected is not { } instance) return;
        var dialog = new OpenFileDialog { Filter = "Java 模组 (*.jar)|*.jar", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        Try(() =>
        {
            store.AddMod(instance, dialog.FileName);
            StatusText.Text = $"已导入 {Path.GetFileName(dialog.FileName)}。";
        });
    }

    private void OpenInstance(object sender, RoutedEventArgs e)
    {
        if (selected is { } instance) Try(() => OpenFolder(store.GamePath(instance)));
    }

    private void OpenMarket(object sender, RoutedEventArgs e) => ShowMarket(false);
    private void OpenModpacks(object sender, RoutedEventArgs e) => ShowMarket(true);

    private void ShowMarket(bool modpacks)
    {
        if (marketWindow is not null)
        {
            if (marketWindow.WindowState == WindowState.Minimized) marketWindow.WindowState = WindowState.Normal;
            marketWindow.Activate();
            if (modpacks) marketWindow.ShowModpacks();
            return;
        }
        var version = selected?.Version ?? (VersionBox.SelectedItem as GameRelease)?.Id ?? "1.20.1";
        var available = VersionBox.Items.OfType<GameRelease>().Select(release => release.Id).ToArray();
        var window = new MarketWindow(store, game, available, version, selected?.Fabric is not null, modpacks,
            instance => RefreshInstances(work is null ? instance.Id : selected?.Id)) { Owner = this };
        window.Closed += (_, _) => marketWindow = null;
        marketWindow = window;
        window.Show();
    }


    private void OpenData(object sender, RoutedEventArgs e) => Try(() => OpenFolder(store.Root));
    private static void OpenFolder(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private async Task RunAsync(string initial, Func<CancellationToken, IProgress<string>, Task<string>> action)
    {
        if (work is not null) return;
        using var operation = new CancellationTokenSource();
        work = operation;
        StatusText.Text = initial;
        UpdateControls();
        var progress = new Progress<string>(line =>
        {
            if (ReferenceEquals(work, operation)) StatusText.Text = line;
        });
        try { StatusText.Text = await action(operation.Token, progress); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { StatusText.Text = "已取消。"; }
        catch (Exception ex) { StatusText.Text = Friendly(ex); }
        finally
        {
            hostSharing?.Cancel();
            hostedLanPort = null;
            work = null;
            playing = false;
            UpdateControls();
        }
    }

    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { StatusText.Text = Friendly(ex); }
    }

    private static string Friendly(Exception ex) => ex switch
    {
        HttpRequestException => "下载请求失败。请检查网络连接后重试。",
        OperationCanceledException => "请求超时。请检查网络连接后重试。",
        UnauthorizedAccessException => "无法访问文件。请检查 F 盘目录的权限。",
        _ => ex.Message
    };

    private void Cancel(object sender, RoutedEventArgs e) => work?.Cancel();

    private void UpdateControls()
    {
        bool idle = work is null;
        bool hasInstance = selected is not null;
        InstanceList.IsEnabled = idle;
        ReloadButton.IsEnabled = VersionBox.IsEnabled = NewName.IsEnabled = UseFabric.IsEnabled = idle;
        CreateButton.IsEnabled = idle && VersionBox.SelectedItem is not null;
        LoginButton.Visibility = session is null || offline ? Visibility.Visible : Visibility.Collapsed;
        LogoutButton.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
        LoginButton.IsEnabled = idle && clientId is not null;
        OfflineButton.IsEnabled = OfflineNameBox.IsEnabled = LogoutButton.IsEnabled = idle;
        ScanLanButton.IsEnabled = LanRooms.IsEnabled = idle;
        RamBox.IsEnabled = SaveMemoryButton.IsEnabled = idle && hasInstance;
        LanHint.Visibility = offline && LanRooms.SelectedItem is LanRoom ? Visibility.Visible : Visibility.Collapsed;
        JoinLanButton.Content = offline ? "启动游戏以加入" : "进入房间";
        ServerBox.IsEnabled = SaveServerButton.IsEnabled = idle && hasInstance;
        InstanceFolderButton.IsEnabled = hasInstance;
        ImportModButton.IsEnabled = idle && selected?.LoaderDisplay is not null;
        InstallButton.IsEnabled = idle && hasInstance;
        LaunchButton.IsEnabled = idle && hasInstance && session is not null;
        JoinButton.IsEnabled = LaunchButton.IsEnabled;
        JoinLanButton.IsEnabled = LaunchButton.IsEnabled && LanRooms.SelectedItem is LanRoom;
        RemoteLanPanel.Visibility = CanUseRemoteLan ? Visibility.Visible : Visibility.Collapsed;
        RemoteAddressBox.IsEnabled = JoinRemoteButton.IsEnabled = LaunchButton.IsEnabled && CanUseRemoteLan;
        ShareRemoteButton.IsEnabled = hostedLanPort is not null && playing || hostSharing is not null;
        ShareRemoteButton.Content = hostSharing is null ? "共享异地房间" : "停止共享";
        HostedAddressRow.Visibility = HostedAddressBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        BusyBar.Visibility = idle || playing ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = idle || playing ? Visibility.Collapsed : Visibility.Visible;
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (marketWindow is { InstallingPack: true })
        {
            e.Cancel = true;
            marketWindow.Activate();
            return;
        }
        if (work is null) { game.Dispose(); return; }
        e.Cancel = true;
        StatusText.Text = playing ? "请先从游戏中退出，再关闭启动器。" : "请先取消当前操作，再关闭启动器。";
    }
}
