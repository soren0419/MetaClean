using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace MetaClean;

internal static class UpdateSettings
{
    internal static bool Enabled(string path)
    {
        try { return File.Exists(path) && File.ReadAllText(path) == "on"; }
        catch (Exception) { return false; }
    }
    internal static void Save(string path, bool enabled)
    {
        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "on");
        }
        else if (File.Exists(path)) File.Delete(path);
    }
}

public partial class MainWindow
{
    string UpdatePreference => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(preferences))!, "check-updates.txt");
    UpdateService service = null!;
    CancellationTokenSource? automaticCheck;
    UpdateService.Release? available;

    void SetUpUpdates(UpdateService updater)
    {
        service = updater;
        Closed += (_, _) => automaticCheck?.Cancel();
        Opened += async (_, _) =>
        {
            if (!UpdateSettings.Enabled(UpdatePreference)) return;
            using var cts = new CancellationTokenSource();
            automaticCheck = cts;
            try
            {
                var release = await service.CheckAsync(cts.Token);
                if (!cts.IsCancellationRequested && release.Newer) ShowAvailable(release);
            }
            catch (Exception) { /* Startup network errors must not interrupt local work. */ }
            finally { automaticCheck = null; }
        };
    }

    void ShowAvailable(UpdateService.Release? release)
    {
        available = release is { Newer: true } ? release : null;
        UpdateButton.Content = available == null ? "检查更新" : "有新版本";
        UpdateButton.Background = Ink(available == null ? "#00000000" : "#D9F2E9");
    }

    async void UpdatesClick(object? sender, RoutedEventArgs args)
    {
        if (working || confirm) return;
        automaticCheck?.Cancel();
        var dialog = new UpdateWindow(service, UpdatePreference, available);
        await dialog.ShowDialog(this);
        ShowAvailable(dialog.Latest);
    }
}

public partial class UpdateWindow : Window
{
    readonly UpdateService service;
    readonly string preference;
    readonly CancellationTokenSource lifetime = new();
    bool changing, checking, downloading, closed;
    string? saved;
    CancellationTokenSource? transfer;
    internal UpdateService.Release? Latest { get; private set; }

    public UpdateWindow() : this(new UpdateService(), Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MetaClean", "check-updates.txt")) { }

    internal UpdateWindow(UpdateService updater, string setting, UpdateService.Release? prior = null)
    {
        service = updater;
        preference = setting;
        Latest = prior;
        InitializeComponent();
        Installed.Text = "当前版本  " + UpdateService.Current;
        Automatic.IsChecked = UpdateSettings.Enabled(preference);
        Automatic.IsCheckedChanged += SaveAutomatic;
        Opened += async (_, _) =>
        {
            if (Latest == null) await Check();
            else Present(Latest);
        };
        Closing += (_, e) =>
        {
            if (downloading) { e.Cancel = true; transfer?.Cancel(); }
        };
        Closed += (_, _) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
    }

    void SaveAutomatic(object? sender, RoutedEventArgs args)
    {
        if (changing) return;
        try
        {
            UpdateSettings.Save(preference, Automatic.IsChecked == true);
            Notice.IsVisible = false;
        }
        catch (Exception)
        {
            changing = true;
            Automatic.IsChecked = UpdateSettings.Enabled(preference);
            changing = false;
            Alert("无法保存启动检查选项，请检查当前用户的文件权限。");
        }
    }

    void Alert(string message)
    {
        Notice.Text = message;
        Notice.IsVisible = true;
    }

    void Describe(string title, string text, bool error = false)
    {
        Headline.Text = title;
        Details.Text = text;
        Headline.Foreground = SolidColorBrush.Parse(error ? "#A13E22" : "#00685C");
        Card.Background = SolidColorBrush.Parse(error ? "#FFF4E9" : "#F0F7F6");
    }

    void Present(UpdateService.Release release)
    {
        Meter.IsVisible = false;
        ActionButton.IsEnabled = true;
        ActionButton.Content = release.Package == null ? "重新检查" : "下载更新";
        if (!release.Newer)
        {
            Describe("暂无更高的正式版", $"GitHub 最新正式版为 {release.Tag}。当前版本无需更新。");
            return;
        }
        if (release.Package == null)
        {
            Describe($"发现正式版 {release.Tag}", "没有匹配本机且可校验的压缩包，请查看 GitHub 发布页。");
            return;
        }
        var asset = release.Package;
        string machine = asset.Name.EndsWith("Windows-x64.zip") ? "Windows x64" :
            asset.Name.EndsWith("AppleSilicon.zip") ? "Mac · Apple 芯片" : "Mac · Intel 芯片";
        Describe($"发现正式版 {release.Tag}",
            $"{machine}   ·   {asset.Size / 1048576.0:0.0} MB\n选择保存位置后，净签会下载并校验压缩包。");
    }

    async Task Check()
    {
        checking = true;
        Latest = null;
        Meter.IsVisible = Meter.IsIndeterminate = true;
        ActionButton.IsEnabled = false;
        Notice.IsVisible = false;
        Describe("正在检查更新…", "正在连接净签的 GitHub 发布页。");
        try
        {
            var release = await service.CheckAsync(lifetime.Token);
            if (closed) return;
            Latest = release;
            Present(release);
        }
        catch (Exception e)
        {
            if (closed) return;
            Describe("未能检查更新", e switch {
                InvalidDataException => e.Message,
                OperationCanceledException => "连接 GitHub 超时，请稍后重试。文档仍可在本机处理。",
                _ => "暂时无法连接 GitHub，请检查网络或稍后重试。文档处理不受影响。"
            }, true);
        }
        finally
        {
            checking = false;
            if (!closed) { Meter.IsVisible = false; ActionButton.IsEnabled = true; }
        }
    }

    async void OpenPage(object? sender, RoutedEventArgs args)
    {
        try
        {
            var address = Latest == null ? UpdateService.Releases : $"{UpdateService.Releases}/tag/{Latest.Tag}";
            if (!await Launcher.LaunchUriAsync(new Uri(address))) Alert("无法打开浏览器，请稍后重试。");
        }
        catch (Exception) { Alert("无法打开浏览器，请稍后重试。"); }
    }

    async void ActionClick(object? sender, RoutedEventArgs args)
    {
        if (checking || downloading) return;
        Notice.IsVisible = false;
        if (saved != null)
        {
            var folder = new DirectoryInfo(Path.GetDirectoryName(saved)!);
            try
            {
                if (!await Launcher.LaunchDirectoryInfoAsync(folder)) Alert("保存位置  " + folder.FullName);
            }
            catch (Exception) { Alert("保存位置  " + folder.FullName); }
            return;
        }
        if (Latest?.Package == null) { await Check(); return; }
        try
        {
            var downloads = await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
            var choices = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
                Title = "选择更新包保存位置", AllowMultiple = false, SuggestedStartLocation = downloads
            });
            if (choices.Count == 0 || closed) return;
            if (choices[0].TryGetLocalPath() is not string directory) { Alert("请选择本机文件夹。"); return; }
            await DownloadTo(directory);
        }
        catch (Exception) { if (!closed) Alert("无法访问保存位置，请选择其他文件夹。"); }
    }

    internal async Task DownloadTo(string directory)
    {
        if (downloading || closed || Latest?.Package == null) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        transfer = cts;
        downloading = true;
        Dismiss.Content = "取消下载";
        ActionButton.IsEnabled = false;
        ActionButton.Content = "下载中…";
        Meter.IsIndeterminate = false;
        Meter.IsVisible = true;
        Meter.Value = 0;
        Describe("正在下载更新…", Latest.Package.Name);
        var report = new Progress<int>(value =>
        {
            if (transfer != cts || closed) return;
            Meter.Value = value;
            Headline.Text = value < 100 ? $"正在下载更新  {value}%" : "正在校验更新包…";
        });
        try
        {
            saved = await service.DownloadAsync(Latest, directory, report, cts.Token);
            var guide = Latest.Package.Name.EndsWith("Windows-x64.zip")
                ? "退出净签，解压到新文件夹，打开其中的 MetaClean.exe。"
                : "退出净签，解压后将 MetaClean.app 拖到「应用程序」并选择替换。";
            Describe("下载完成，SHA-256 校验通过", Path.GetFileName(saved) + "\n" + guide);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Describe("已取消下载", "当前程序和你的文档均未更改。可以重新下载。");
        }
        catch (Exception e)
        {
            Describe("未能下载更新", e switch {
                InvalidDataException => "无法验证下载包完整性，请重试或查看发布页。",
                UnauthorizedAccessException => "无法写入这个位置，请选择其他文件夹。",
                HttpRequestException or OperationCanceledException => "连接中断或超时。请重试或前往 GitHub 发布页。",
                _ => "下载失败，请检查网络、保存位置和剩余空间。"
            }, true);
        }
        finally
        {
            transfer = null;
            downloading = false;
            Dismiss.Content = "关闭";
            Meter.IsVisible = false;
            ActionButton.Content = saved == null ? "重新下载" : "打开文件夹";
            ActionButton.IsEnabled = true;
        }
    }

    void DismissClick(object? sender, RoutedEventArgs args)
    {
        if (downloading) transfer?.Cancel();
        else Close();
    }
}
