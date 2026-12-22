using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SB2;

internal sealed record AppRelease(string Tag, Version Version, string Notes, string? FileName, string? Sha256)
{
    public bool IsNewer => Version > UpdateService.CurrentVersion;
}

internal static class UpdateService
{
    public const string ReleasesPage = "https://gitcode.com/thomas455/SB2/releases";
    public static Version CurrentVersion => typeof(UpdateService).Assembly.GetName().Version!;

    private const string Api = "https://api.gitcode.com/api/v5/repos/thomas455/SB2/releases?direction=desc&per_page=100";
    private const string WebApi = "https://web-api.gitcode.com/api/v2/projects/thomas455%2FSB2/releases?page=1&per_page=100";
    private const long MaxBytes = 256L * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
        DefaultRequestHeaders = { { "User-Agent", $"SB2/{CurrentVersion}" } }
    };

    public static Task<AppRelease?> CheckAsync(CancellationToken token = default) =>
        CheckAsync(Http, token);

    internal static async Task<AppRelease?> CheckAsync(HttpClient client, CancellationToken token)
    {
        // GitCode 的 OpenAPI 匿名额度耗尽时，改用同仓库发布页读取的公开数据。
        async Task<AppRelease?> FetchAsync(string url)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            using var response = await client.GetAsync(url, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes);
            return SelectLatest(doc.RootElement);
        }

        AppRelease? official = null;
        try
        {
            official = await FetchAsync(Api).ConfigureAwait(false);
            if (official is null || !official.IsNewer || official.FileName != null) return official;
            // 有些 OpenAPI 响应没有返回 digest，发布页的 links 另有 sha256。
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
                                  e is HttpRequestException or JsonException or OperationCanceledException) { }

        try
        {
            var web = await FetchAsync(WebApi).ConfigureAwait(false);
            if (official != null && (web == null || web.Version < official.Version))
                return official;
            return web;
        }
        catch (Exception e) when (official != null && !token.IsCancellationRequested &&
                                  e is HttpRequestException or JsonException or OperationCanceledException)
        {
            return official;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("连接 GitCode 超时，请稍后重试。");
        }
    }

    private static string? Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value.ToString() : null;

    internal static AppRelease? SelectLatest(JsonElement releases)
    {
        if (releases.ValueKind == JsonValueKind.Object && releases.TryGetProperty("content", out var page))
            releases = page;
        if (releases.ValueKind != JsonValueKind.Array) throw new JsonException("GitCode 未返回发布列表。");

        AppRelease? latest = null;
        foreach (var entry in releases.EnumerateArray())
        {
            var tag = Field(entry, "tag_name");
            if (tag == null || !Regex.IsMatch(tag, @"\A[vV]?[0-9]+(?:\.[0-9]+){1,3}\z") ||
                !Version.TryParse(tag.TrimStart('v', 'V'), out var v) ||
                Field(entry, "draft") is "True" or "true" ||
                Field(entry, "prerelease") is "True" or "true" ||
                Field(entry, "release_status") is "pre" or "1" or "draft") continue;

            var version = new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
            var (name, digest) = FindAsset(entry, tag);
            // 按发布标签比较版本。附件只决定能否安装，不能改变版本排序。
            var candidate = new AppRelease(tag, version, Field(entry, "body") ?? Field(entry, "description") ?? "",
                name, digest);
            if (latest == null || version > latest.Version ||
                (version == latest.Version && latest.FileName == null && name != null)) latest = candidate;
        }
        return latest;
    }

    private static string PreferredFile => $"SB2-win-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}.exe";

    private static bool SupportedName(string? name) =>
        string.Equals(name, "SB2.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, PreferredFile, StringComparison.OrdinalIgnoreCase);

    private static (string?, string?) FindAsset(JsonElement entry, string tag)
    {
        if (!entry.TryGetProperty("assets", out var assets)) return default;
        if (assets.ValueKind == JsonValueKind.Object && assets.TryGetProperty("links", out var links))
            assets = links;
        if (assets.ValueKind != JsonValueKind.Array) return default;

        (string?, string?) found = default;
        foreach (var file in assets.EnumerateArray())
        {
            var name = Field(file, "name");
            if (name == null || !SupportedName(name)) continue;
            var digest = Field(file, "digest") ?? Field(file, "sha256") ?? "";
            if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) digest = digest[7..];
            var url = Field(file, "browser_download_url") ?? Field(file, "url");
            if (!Regex.IsMatch(digest, @"\A[0-9A-Fa-f]{64}\z") ||
                !string.Equals(url, AssetUrl(tag, name), StringComparison.OrdinalIgnoreCase)) continue;
            found = (name, digest);
            if (name.Equals(PreferredFile, StringComparison.OrdinalIgnoreCase)) break;
        }
        return found;
    }

    private static string AssetUrl(string tag, string file) => $"{ReleasesPage}/download/{tag}/{file}";

    // 只跟随 GitCode/AtomGit 域内的 HTTPS 跳转。即使使用 CDN，下载后仍校验发布元数据的摘要。
    internal static async Task<HttpResponseMessage> FetchAssetAsync(HttpClient client, AppRelease release,
        CancellationToken token)
    {
        var uri = new Uri(AssetUrl(release.Tag, release.FileName!));
        for (int hop = 0; hop <= 4; ++hop)
        {
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Redirect or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                {
                    response.EnsureSuccessStatusCode();
                    throw new InvalidDataException("GitCode 未返回完整的下载文件。");
                }
                if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next) ||
                    next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
                    !(next.Host is "gitcode.com" or "atomgit.com" ||
                      next.IdnHost.EndsWith(".gitcode.com", StringComparison.OrdinalIgnoreCase) ||
                      next.IdnHost.EndsWith(".atomgit.com", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("更新文件跳转地址不受信任。");
                uri = next;
            }
        }
        throw new InvalidDataException("更新文件跳转次数过多。");
    }

    public static async Task InstallAsync(AppRelease release, IProgress<int>? progress = null,
        CancellationToken token = default)
    {
        if (!release.IsNewer || release.FileName == null || release.Sha256 == null)
            throw new InvalidOperationException("没有可验证的新版安装文件。");
        if (Environment.ProcessPath is not { } exe || !SupportedName(Path.GetFileName(exe)))
            throw new InvalidOperationException($"请从 SB2.exe 或 {PreferredFile} 启动工作台后重试。");

        var partial = $"{exe}.{Guid.NewGuid():N}.part";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            using var response = await FetchAssetAsync(Http, release, deadline.Token).ConfigureAwait(false);
            await DownloadAsync(response.Content, partial, release.Sha256, progress, deadline.Token)
                .ConfigureAwait(false);
            ValidateBundle(partial, release.Version);
            deadline.Token.ThrowIfCancellationRequested();
            ReplaceAndStart(exe, partial, path =>
            {
                using var process = Process.Start(new ProcessStartInfo(path)
                {
                    UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)!
                }) ?? throw new IOException("无法启动新版本。");
            });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("更新文件下载超时，请稍后重试。");
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task DownloadAsync(HttpContent content, string path, string expected,
        IProgress<int>? progress, CancellationToken token)
    {
        long? length = content.Headers.ContentLength;
        if (length is <= 0 or > MaxBytes) throw new InvalidDataException("更新文件大小不合法。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] buffer = new byte[81920];
        long received = 0;
        int count, previous = -1;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            received += count;
            if (received > MaxBytes || (length.HasValue && received > length))
                throw new InvalidDataException("更新文件超过允许大小。");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (length is > 0)
            {
                int percent = (int)(received * 100 / length.Value);
                if (previous != percent) progress?.Report(previous = percent);
            }
        }
        if ((length.HasValue && received != length) ||
            !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文件不完整或 SHA-256 校验失败，已取消更新。");
    }

    internal static void ValidateBundle(string path, Version expected)
    {
        const string marker = "8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE";
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.OriginalFilename != "SB2.dll" || !Version.TryParse(info.FileVersion, out var v) || v != expected)
            throw new InvalidDataException("更新程序名称或文件版本与发布标签不匹配。");

        using var file = File.OpenRead(path);
        using var pe = new PEReader(file);
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => Machine.Amd64, Architecture.X86 => Machine.I386,
            Architecture.Arm64 => Machine.Arm64, _ => Machine.Unknown
        };
        if (pe.PEHeaders.CoffHeader.Machine != arch) throw new InvalidDataException("更新程序架构与当前应用不符。");

        // 普通 apphost 也可能叫 SB2.exe，但它的 bundle 偏移为 0，单独替换不能更新应用。
        var data = pe.GetSectionData(".data").GetContent().AsSpan();
        int index = data.IndexOf(Convert.FromHexString(marker));
        long offset = index < 8 ? 0 : BitConverter.ToInt64(data[(index - 8)..]);
        if (offset <= 0 || offset >= file.Length)
            throw new InvalidDataException("更新附件不是 .NET 单文件发布包。");
    }

    // Windows 允许在同一卷内重命名当前映像。保留旧文件，失败时恢复原名。
    internal static void ReplaceAndStart(string exe, string partial, Action<string> start)
    {
        var backup = $"{exe}.{CurrentVersion}.{Guid.NewGuid():N}.bak";
        File.Move(exe, backup);
        try
        {
            File.Move(partial, exe);
            try { start(exe); }
            catch
            {
                File.Move(exe, partial);
                throw;
            }
        }
        catch
        {
            File.Move(backup, exe);
            throw;
        }
    }
}
