using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MetaClean;
using static DirectChecks;

internal static class UpdateChecks
{
    static async Task Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); } catch (T) { return; }
        throw new Exception("Expected rejection " + typeof(T).Name);
    }

    sealed class TestResponse : HttpMessageHandler
    {
        public int Requests;
        public bool Offline, Mismatch, UnsafeLink, Incomplete;
        public byte[] Data = Archive();
        public string Version = "1.2.0";

        static byte[] Archive()
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                using var entry = zip.CreateEntry("MetaClean.exe", CompressionLevel.NoCompression).Open();
                entry.Write(new byte[120000]);
            }
            return bytes.ToArray();
        }

        public string Feed(string platform = "Windows-x64", bool pre = false, bool draft = false,
            string? link = null, string? checksum = null)
        {
            string tag = "v" + Version;
            string name = $"MetaClean-{Version}-{platform}.zip";
            string sha = Mismatch ? new string('1', 64) : Convert.ToHexString(SHA256.HashData(Data));
            return JsonSerializer.Serialize(new {
                tag_name = tag, html_url = UpdateService.Releases + "/tag/" + tag, draft, prerelease = pre,
                assets = new[] { new {
                    name, state = "uploaded", size = Data.Length, digest = checksum ?? "sha256:" + sha,
                    browser_download_url = link ?? $"{UpdateService.Releases}/download/{tag}/{name}"
                }}
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            ct.ThrowIfCancellationRequested();
            if (request.Method != HttpMethod.Get || request.Content != null || request.Headers.Authorization != null ||
                request.Headers.Contains("Cookie")) throw new Exception("Unexpected outgoing data");
            if (Offline) throw new HttpRequestException();
            if (request.RequestUri!.AbsoluteUri == UpdateService.Endpoint)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed()) });
            if (request.RequestUri.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(UnsafeLink ? "https://example.invalid/wrong.zip" :
                    "https://release-assets.githubusercontent.com/test");
                return Task.FromResult(redirect);
            }
            if (request.RequestUri.Host != "release-assets.githubusercontent.com") throw new Exception("Unexpected origin");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new ByteArrayContent(Incomplete ? Data[..10] : Data)
            });
        }
    }

    sealed class CancelOnProgress(CancellationTokenSource cts) : IProgress<int>
    {
        public void Report(int value) => cts.Cancel();
    }

    internal static async Task Run(string root, Action<Window,string> capture)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "更新包")).FullName;
        var mock = new TestResponse();
        var service = new UpdateService(mock, "Windows-x64", UpdateService.Current);
        var token = CancellationToken.None;
        UpdateService.Release Parse(string json, string current = "1.1.0-beta.2", string arch = "Windows-x64")
        {
            using var obj = JsonDocument.Parse(json);
            return UpdateService.Parse(obj.RootElement, arch, current);
        }
        var stable = new TestResponse { Version = "1.1.0" };
        foreach (var platform in new[] { "Windows-x64", "macOS-Intel", "macOS-AppleSilicon" })
        {
            var upgrade = Parse(stable.Feed(platform), "1.1.0-beta.2", platform);
            Check(upgrade.Newer && upgrade.Package?.Name == $"MetaClean-1.1.0-{platform}.zip" &&
                !Parse(stable.Feed(platform), UpdateService.Current, platform).Newer,
                "upgrade Beta 2 to stable once on " + platform);
        }
        Check(!Parse(mock.Feed(),"1.2.0").Newer && !Parse(mock.Feed(),"1.10.0").Newer &&
            Parse(mock.Feed(),"1.2.0-beta.2").Newer && Parse(mock.Feed(),"1.1.12").Newer, "numeric stable version comparison, beta promotion, no downgrade");
        foreach (var arch in new[]{"Windows-x64","macOS-AppleSilicon","macOS-Intel"})
            Check(Parse(mock.Feed(arch),arch:arch).Package!.Name.EndsWith(arch+".zip"), "match release for " + arch);
        Check(Parse(mock.Feed(),arch:"macOS-Intel").Package == null &&
            Parse(mock.Feed(checksum:"")).Package == null && Parse(mock.Feed(link:"https://example.invalid/app.zip")).Package == null,
            "reject mismatched platform, missing digest or unexpected URL");
        await Reject<InvalidDataException>(() => Task.FromResult(Parse(mock.Feed(pre:true))));
        await Reject<InvalidDataException>(() => Task.FromResult(Parse(mock.Feed(draft:true))));
        await Reject<InvalidDataException>(() => Task.FromResult(Parse(mock.Feed().Replace("1.2.0","../other"))));
        Check(mock.Requests == 0, "reject preview, draft and malformed releases without a download");

        mock.Mismatch = true;
        var release = await service.CheckAsync(token);
        await Reject<InvalidDataException>(() => service.DownloadAsync(release,dir,null,token));
        mock.Mismatch = false;
        mock.Incomplete = true;
        release = await service.CheckAsync(token);
        await Reject<InvalidDataException>(() => service.DownloadAsync(release,dir,null,token));
        mock.Incomplete = false;
        mock.UnsafeLink = true;
        await Reject<HttpRequestException>(() => service.DownloadAsync(release,dir,null,token));
        mock.UnsafeLink = false;
        using var cts = new CancellationTokenSource();
        await Reject<OperationCanceledException>(() => service.DownloadAsync(release,dir,new CancelOnProgress(cts),cts.Token));
        Check(!Directory.EnumerateFileSystemEntries(dir).Any(), "bad checksum, incomplete file, redirect and cancelled download leave no files");
        var prior = Path.Combine(dir, release.Package!.Name);
        File.WriteAllText(prior, "保留原文件");
        var result = await service.DownloadAsync(release, dir, null, token);
        Check(result != prior && File.ReadAllText(prior) == "保留原文件" &&
            File.ReadAllBytes(result).AsSpan().SequenceEqual(mock.Data), "verified update preserves existing files");

        var folder = Directory.CreateDirectory(Path.Combine(root, "更新设置")).FullName;
        string prefs = Path.Combine(folder, "author.txt");
        var main = new MainWindow(prefs, service);
        int count = mock.Requests;
        main.Show();
        Dispatcher.UIThread.RunJobs();
        Check(mock.Requests == count && !Directory.EnumerateFiles(folder).Any(), "no startup connection by default");
        var updateButton = main.FindControl<Button>("UpdateButton")!;
        updateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var dialog = main.OwnedWindows.OfType<UpdateWindow>().Single();
        async Task Ready(UpdateWindow window)
        {
            while (!window.FindControl<Button>("ActionButton")!.IsEnabled) await Task.Delay(5);
        }
        await Ready(dialog);
        Check(dialog.Latest is {Newer:true, Package:not null} && mock.Requests == count+1, "user check gets only release info");
        capture(dialog, "updates-available");
        dialog.FindControl<CheckBox>("Automatic")!.IsChecked = true;
        await dialog.DownloadTo(dir);
        Check(dialog.FindControl<Button>("ActionButton")!.Content as string == "打开文件夹" &&
            dialog.FindControl<TextBlock>("Headline")!.Text!.Contains("校验通过"), "download completes without launching code");
        capture(dialog, "updates-done");
        dialog.Close();
        main.Close();
        var second = new MainWindow(prefs, service);
        second.Show();
        var auto = second.FindControl<Button>("UpdateButton")!;
        while (auto.Content as string != "有新版本") await Task.Delay(5);
        Check(!second.OwnedWindows.Any() && Directory.GetFiles(folder).Length == 1 && !File.Exists(prefs),
            "opt-in startup check shows badge only");
        capture(second, "updates-badge");
        auto.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        dialog = second.OwnedWindows.OfType<UpdateWindow>().Single();
        dialog.FindControl<CheckBox>("Automatic")!.IsChecked = false;
        dialog.Close();
        second.Close();
        Check(!Directory.EnumerateFiles(folder).Any(), "turn off automatic checks");
        mock.Offline = true;
        var offline = new UpdateWindow(service, Path.Combine(folder,"check-updates.txt"));
        offline.Show();
        await Ready(offline);
        Check(offline.Latest == null && offline.FindControl<TextBlock>("Headline")!.Text!.Contains("未能"),
            "offline failure offers retry");
        capture(offline, "updates-offline");
        mock.Offline = false;
        mock.Version = "1.0.1";
        offline.FindControl<Button>("ActionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Ready(offline);
        Check(offline.Latest is {Newer:false,Package:null}, "retry does not offer an older version");
        capture(offline, "updates-current");
        offline.Close();
    }
}
