using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace SB2;

internal static class UpdateTests
{
    private static void Check(bool value, string detail)
    {
        if (!value) throw new InvalidOperationException("更新测试失败 · " + detail);
    }

    private static AppRelease? Select(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return UpdateService.SelectLatest(doc.RootElement);
    }

    private sealed class FakeGitCode(string response) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(request.RequestUri!.Host switch
            {
                "api.gitcode.com" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                "web-api.gitcode.com" => new HttpResponseMessage { Content = new StringContent(response) },
                _ => throw new InvalidOperationException("意外请求")
            });
        }
    }

    private sealed class Redirect(string location) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.RequestUri!.Host == "gitcode.com")
            {
                response.StatusCode = HttpStatusCode.Found;
                response.Headers.Location = new Uri(location);
            }
            return Task.FromResult(response);
        }
    }

    public static async Task RunAsync()
    {
        byte[] bytes = "test data"u8.ToArray();
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        const string root = UpdateService.ReleasesPage;
        Check(Select("[]") == null && Select("""{"content":[]}""") == null, "空发布列表");
        Check(Select("""[{"tag_name":"v1.0"}]""")?.Version == new Version(1, 0, 0, 0), "版本补零");
        foreach (string tag in new[] { "1.0.0", "v1.0.1", "1.1.0", "v1.1.0", "1.1.1", "v1.1.1",
                                        "1.2.0", "v1.2.0", "1.3.0", "v1.3.0", "1.4.0", "v1.4.0",
                                        "1.5.0", "v1.5.0", "1.5.1", "v1.5.1" })
        {
            var parsed = Select($$"""[{"tag_name":"{{tag}}","name":"99.0.0","body":"标题和说明不参与比较"}]""");
            var expected = Version.Parse(tag.TrimStart('v') + ".0");
            Check(parsed != null && parsed.Version == expected && parsed.IsNewer == (expected > UpdateService.CurrentVersion),
                $"按 tag 判定 {tag}");
        }
        Check(Select($$"""
          [{"tag_name":"1.0.0","assets":[{"name":"SB2.exe","digest":"{{sha}}","browser_download_url":"{{root}}/download/1.0.0/SB2.exe"}]},
           {"tag_name":"1.0.1","assets":[{"name":"SB2.hex"}]}]
          """) is { Tag: "1.0.1", FileName: null }, "缺少安装包也应识别较新的 tag，不能安装固件或旧版");
        var release = Select($$"""
          [{"tag_name":"1.0.0","assets":[{"name":"SB2.hex"}]},
           {"tag_name":"v2.10.0","body":"改进","assets":[
             {"name":"SB2.exe","digest":"sha256:{{sha}}","browser_download_url":"{{root}}/download/v2.10.0/SB2.exe"}]},
           {"tag_name":"2.9","assets":[
             {"name":"SB2.exe","digest":"{{sha}}","browser_download_url":"{{root}}/download/2.9/SB2.exe"}]},
           {"tag_name":"v3.0-beta"},{"tag_name":"4.0","prerelease":true},
           {"tag_name":"5.0","release_status":"pre"},{"tag_name":"7.0","draft":true}]
          """);
        Check(release is { Tag: "v2.10.0", Notes: "改进", FileName: "SB2.exe" }, "稳定版排序与资产筛选");
        Check(Select("""[{"tag_name":"v3.0-beta"},{"tag_name":"4.0","prerelease":true},{"tag_name":"v3.2","release_status":1}]""") == null, "拒绝预发布版本");
        Check(Select($$"""
          [{"tag_name":"2.0.0","assets":[
            {"name":"SB2.exe","digest":"{{sha}}","browser_download_url":"https://example.com/SB2.exe"},
            {"name":"SB2.exe","browser_download_url":"{{root}}/download/2.0.0/SB2.exe"}]}]
          """) is { FileName: null }, "不使用外站或缺失摘要的附件");

        var fallback = new FakeGitCode($$"""
          {"content":[{"tag_name":"v2.0.1","release_status":2,"assets":{"sources":[{"format":"zip"}],
             "links":[{"name":"SB2.exe","url":"{{root}}/download/v2.0.1/SB2.exe","sha256":"{{sha}}"}]} }]}
          """);
        using var client = new HttpClient(fallback);
        Check(await UpdateService.CheckAsync(client, default) is { FileName: "SB2.exe", Tag: "v2.0.1" } &&
              fallback.Calls == 2, "GitCode 429 后切换网页接口");

        var cdn = new Redirect("https://cdn-static.gitcode.com/binary");
        using var cdnClient = new HttpClient(cdn);
        using var redirected = await UpdateService.FetchAssetAsync(cdnClient, release!, default);
        Check(redirected.IsSuccessStatusCode && cdn.Calls == 2, "允许 GitCode CDN 的 HTTPS 重定向");
        foreach (var url in new[] { "http://gitcode.com/file", "https://evilgitcode.com/file", root })
        {
            var invalid = new Redirect(url);
            using var bad = new HttpClient(invalid);
            try
            {
                using var result = await UpdateService.FetchAssetAsync(bad, release!, default);
                throw new InvalidOperationException("未拦截非法跳转");
            }
            catch (InvalidDataException) { }
            Check(invalid.Calls == (url == root ? 5 : 1), "跳转域名、协议和次数限制");
        }

        var dir = Directory.CreateTempSubdirectory("sb2-update-test-");
        var current = Path.Combine(dir.FullName, "current");
        var incoming = Path.Combine(dir.FullName, "incoming");
        try
        {
            using var content = new ByteArrayContent(bytes);
            await UpdateService.DownloadAsync(content, current, sha, null, default);
            Check(File.ReadAllBytes(current).SequenceEqual(bytes), "流式下载校验");
            using var corrupted = new ByteArrayContent([0]);
            try
            {
                await UpdateService.DownloadAsync(corrupted, incoming, sha, null, default);
                throw new InvalidOperationException("未拒绝校验失败的内容");
            }
            catch (InvalidDataException) { }

            File.WriteAllText(current, "old");
            File.WriteAllText(incoming, "new");
            using (File.Open(current, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try
                {
                    UpdateService.ReplaceProgram(current, incoming);
                    throw new InvalidOperationException("占用时错误地覆盖了程序");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            Check(File.ReadAllText(current) == "old" && dir.GetFiles().Length == 2, "替换受阻保留原程序并清理临时文件");
            using (var locked = File.Open(current, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var retry = Task.Run(() => UpdateService.ReplaceProgram(current, incoming));
                await Task.Delay(400);
                locked.Dispose();
                await retry;
            }
            Check(File.ReadAllText(current) == "new" && dir.GetFiles().Length == 2, "占用解除后自动重试且无备份");

            string token = Guid.NewGuid().ToString("N");
            string folder = UpdateService.UpdateFolder(token);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "install.cmd"), "test");
            File.WriteAllText(Path.Combine(folder, "SB2.exe"), "package");
            File.WriteAllText(Path.Combine(folder, "download.part"), "partial");
            await UpdateService.CleanupAsync(token);
            Check(!Directory.Exists(folder), "新版启动后清除专用更新目录");
            await UpdateService.CleanupAsync(dir.FullName);
            Check(File.Exists(current), "清理过程拒绝外部路径");
        }
        finally
        {
            foreach (var file in dir.GetFiles()) file.Delete();
            dir.Delete();
        }
    }
}
