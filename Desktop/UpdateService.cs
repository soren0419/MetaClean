using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Checks")]

namespace MetaClean;

// No access to the document queue, author preferences or passwords.
internal sealed class UpdateService
{
    public const string Repo = "soren0419/MetaClean";
    public const string Releases = "https://github.com/" + Repo + "/releases";
    public const string Endpoint = "https://api.github.com/repos/" + Repo + "/releases/latest";
    const long MaxDownload = 300L * 1024 * 1024;
    public static readonly string Current = typeof(UpdateService).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    public static readonly string Platform = OperatingSystem.IsWindows() ? "Windows-x64" :
        OperatingSystem.IsMacOS() ? RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? "macOS-AppleSilicon" : "macOS-Intel" : "";
    static readonly HttpClient Shared = Create(new HttpClientHandler {
        UseCookies = false, AllowAutoRedirect = false, UseDefaultCredentials = false
    });

    static HttpClient Create(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler) {
            Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MetaClean-UpdateCheck");
        return client;
    }

    internal record Release(string Tag, bool Newer, Asset? Package);
    internal record Asset(string Name, Uri Address, long Size, string Digest);
    readonly HttpClient http;
    readonly string platform, current;

    public UpdateService() : this(null, Platform, Current) { }
    internal UpdateService(HttpMessageHandler? handler, string platform, string current)
    {
        http = handler == null ? Shared : Create(handler);
        this.platform = platform;
        this.current = current;
    }

    static string Field(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var f) &&
        f.ValueKind == JsonValueKind.String ? f.GetString()! : "";

    // Only three-component stable tags are eligible. Equal stable beats beta.
    internal static Release Parse(JsonElement root, string platform, string installed)
    {
        var tag = Field(root, "tag_name");
        var raw = tag.StartsWith('v') ? tag[1..] : tag;
        if (raw.Length is 0 or > 32 || !Version.TryParse(raw, out var latest) ||
            latest.Build < 0 || latest.Revision != -1 || latest.ToString() != raw ||
            !root.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
            Field(root, "html_url") != Releases + "/tag/" + tag)
            throw new InvalidDataException("无法确认正式版本，请查看发布页。");
        var parts = installed.Split('-', 2);
        var local = Version.Parse(parts[0]);
        bool newer = latest > local || (latest == local && parts.Length > 1);
        var result = new Release(tag, newer, null);
        if (!newer || platform is not ("Windows-x64" or "macOS-AppleSilicon" or "macOS-Intel") ||
            !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return result;
        string name = $"MetaClean-{raw}-{platform}.zip";
        string expected = $"{Releases}/download/{tag}/{name}";
        foreach (var item in assets.EnumerateArray())
        {
            if (Field(item, "name") != name || Field(item, "state") != "uploaded" ||
                Field(item, "browser_download_url") != expected) continue;
            string digest = Field(item, "digest");
            if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 ||
                !digest[7..].All(char.IsAsciiHexDigit) || !item.TryGetProperty("size", out var size) ||
                size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out long length) ||
                length is <= 0 or > MaxDownload) continue;
            return result with { Package = new Asset(name, new Uri(expected), length, digest[7..]) };
        }
        return result;
    }

    public async Task<Release> CheckAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
            throw new InvalidDataException("GitHub 暂时限制了访问，请稍后重试。");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidDataException("暂时找不到正式版，请查看 GitHub 发布页。");
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
        using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        return Parse(data.RootElement, platform, current);
    }

    async Task<HttpResponseMessage> RequestAsset(Asset asset, CancellationToken token)
    {
        var next = asset.Address;
        for (var hop = 0; hop < 4; hop++)
        {
            var response = await http.GetAsync(next, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not { IsAbsoluteUri: true } redirect ||
                    redirect.Scheme != Uri.UriSchemeHttps || !redirect.IsDefaultPort || redirect.UserInfo.Length != 0 ||
                    redirect.IdnHost is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new HttpRequestException();
                next = redirect;
            }
        }
        throw new HttpRequestException();
    }

    // Save only verified archives. Never execute downloaded files.
    public async Task<string> DownloadAsync(Release release, string directory, IProgress<int>? progress, CancellationToken token)
    {
        var asset = release.Package;
        if (!release.Newer || asset == null || !Directory.Exists(directory) ||
            asset.Name != $"MetaClean-{release.Tag.TrimStart('v')}-{platform}.zip" ||
            Path.GetFileName(asset.Name) != asset.Name ||
            asset.Address.AbsoluteUri != $"{Releases}/download/{release.Tag}/{asset.Name}")
            throw new InvalidDataException("没有可用的更新包。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        var ct = timeout.Token;
        using var response = await RequestAsset(asset, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != asset.Size)
            throw new InvalidDataException("下载包大小不符，请重试。");
        string temp = Path.Combine(directory, $".metaclean-update-{Guid.NewGuid():N}.part");
        bool created = false;
        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true))
            {
                created = true;
                byte[] bytes = new byte[81920];
                int previous = -1;
                int count;
                while ((count = await input.ReadAsync(bytes.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    if (output.Position + count > asset.Size) throw new InvalidDataException("下载包大小不符。");
                    await output.WriteAsync(bytes.AsMemory(0, count), ct).ConfigureAwait(false);
                    int percent = (int)(output.Position * 100 / asset.Size);
                    if (percent != previous) progress?.Report(previous = percent);
                }
                if (output.Position != asset.Size) throw new InvalidDataException("下载中断，文件不完整。");
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Position = 0;
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(output, ct).ConfigureAwait(false));
                if (!actual.Equals(asset.Digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新包校验失败，未保存。");
                output.Position = 0;
                using var zip = new ZipArchive(output, ZipArchiveMode.Read, true);
                string entry = platform == "Windows-x64" ? "MetaClean.exe" : "MetaClean.app/Contents/MacOS/MetaClean";
                if (zip.GetEntry(entry) is not { Length: > 0 })
                    throw new InvalidDataException("未找到适合本机的程序，未保存。");
            }
            for (int i = 1; i <= 999; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = Path.Combine(directory, i == 1 ? asset.Name : $"{Path.GetFileNameWithoutExtension(asset.Name)} ({i}).zip");
                try { File.Move(temp, file, false); created = false; return file; }
                catch (IOException) when (File.Exists(file)) { }
            }
            throw new IOException("名称冲突。");
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }
}
