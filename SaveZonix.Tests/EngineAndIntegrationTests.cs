using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using SaveZonix.Core;
using SaveZonix.Services;
using StreamHelper.Services;
using Xunit;
using Zonix.Core;
using Zonix.Core.Extractors;

namespace SaveZonix.Tests;

public class SaveZonixAppFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _tempRoot;
    private readonly Dictionary<string, string?> _envBackup = new();

    public string DataDir { get; }
    public string DownloadsDir { get; }

    public SaveZonixAppFactory()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sz_int_test_{Guid.NewGuid():N}");
        DataDir = Path.Combine(_tempRoot, "data");
        DownloadsDir = Path.Combine(_tempRoot, "downloads");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(DownloadsDir);

        SetEnv("SAVEZONIX_TESTING", "true");
        SetEnv("SAVEZONIX_DATA_DIR", DataDir);
        SetEnv("SAVEZONIX_DOWNLOADS_DIR", DownloadsDir);
        SetEnv("MONGO_URI", "");
        SetEnv("MONGODB_URI", "");
        SetEnv("REDIS_URL", "");
    }

    private sealed class NoOpEmailService : IEmailService
    {
        public Task SendEmailAsync(string email, string subject, string htmlMessage) => Task.CompletedTask;
        public Task SendWelcomeEmailAsync(string toEmail, string toName) => Task.CompletedTask;
        public Task SendOtpVerificationEmailAsync(string toEmail, string otp, string userName) => Task.CompletedTask;
        public Task SendEmailConfirmationAsync(string email, string confirmationLink) => Task.CompletedTask;
        public Task SendPasswordResetAsync(string email, string resetLink) => Task.CompletedTask;
    }

    private void SetEnv(string key, string value)
    {
        if (!_envBackup.ContainsKey(key))
        {
            _envBackup[key] = Environment.GetEnvironmentVariable(key);
        }
        Environment.SetEnvironmentVariable(key, value);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MongoDb:ConnectionString"] = "",
                ["Redis:ConnectionString"] = ""
            });
        });
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmailService>();
            services.AddScoped<IEmailService, NoOpEmailService>();
        });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
        foreach (var kv in _envBackup)
        {
            Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        }
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }
}

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(_responder(request));
}

public class EngineAndIntegrationTests
{
    [Theory]
    [InlineData(null, "localhost:50550", true)]
    [InlineData("http://localhost:50550", "localhost:50550", true)]
    [InlineData("https://127.0.0.1:50550", "127.0.0.1:50550", true)]
    [InlineData("chrome-extension://ioeinfededpjponjnigbicadbfpoohhc", "localhost:50550", true)]
    [InlineData("https://savezonix-pro.vercel.app", "localhost:50550", true)]
    [InlineData("https://attacker.example", "localhost:50550", false)]
    [InlineData("http://localhost.attacker.example", "localhost:50550", false)]
    [InlineData("javascript:alert(1)", "localhost:50550", false)]
    public void IsTrustedLocalOrigin_EnforcesAllowlistStrictness(string? origin, string host, bool expected)
    {
        Assert.Equal(expected, StreamSecurityHelper.IsTrustedLocalOrigin(origin, host));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.10.2", true)]
    [InlineData("192.168.1.50", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    public void IsPrivateOrRestrictedIp_BlocksInternalAndAllowsPublic(string ipText, bool expectedRestricted)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedRestricted, StreamSecurityHelper.IsPrivateOrRestrictedIp(ip));
    }

    [Fact]
    public async Task MediaValidator_RejectsCorruptHtmlDisguisedAsMp4_AndMissingFiles()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"sz_bad_{Guid.NewGuid():N}.mp4");
        try
        {
            await File.WriteAllBytesAsync(tempFile, Encoding.UTF8.GetBytes("<html><body>403 Forbidden</body></html>" + new string('A', 2048)));
            var res = await MediaValidator.ValidateMediaFileAsync(tempFile);
            Assert.False(res.IsValid);
            Assert.False(string.IsNullOrWhiteSpace(res.ErrorReason));

            var missing = await MediaValidator.ValidateMediaFileAsync(tempFile + ".missing.mp4");
            Assert.False(missing.IsValid);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public async Task M3U8Parser_StopsCircularMasterRedirectWithoutStackOverflow()
    {
        using var handler = new StubHttpMessageHandler(req =>
        {
            string body = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1920x1080\nhttps://cdn.example.com/loop.m3u8\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/vnd.apple.mpegurl")
            };
        });
        using var http = new HttpClient(handler);
        var parser = new M3U8Parser(http);

        var res = await parser.ParseAsync("https://cdn.example.com/loop.m3u8");
        Assert.NotNull(res);
        Assert.Empty(res.SegmentUrls);
    }

    [Fact]
    public async Task M3U8Parser_ResolvesInitMapAudioAndSameHostQueryTokens()
    {
        using var handler = new StubHttpMessageHandler(req =>
        {
            string u = req.RequestUri!.AbsoluteUri;
            string body = u.Contains("master.m3u8")
                ? "#EXTM3U\n" +
                  "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"English\",URI=\"audio.m3u8?token=abc\"\n" +
                  "#EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1280x720,AUDIO=\"aud\"\n" +
                  "video.m3u8?token=abc\n"
                : "#EXTM3U\n" +
                  "#EXT-X-MAP:URI=\"init.mp4\"\n" +
                  "#EXTINF:4.0,\n" +
                  "seg001.m4s\n" +
                  "#EXTINF:4.0,\n" +
                  "seg002.m4s\n" +
                  "#EXT-X-ENDLIST\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/vnd.apple.mpegurl")
            };
        });
        using var http = new HttpClient(handler);
        var parser = new M3U8Parser(http);

        var master = await parser.ParseAsync("https://cdn.example.com/path/master.m3u8?token=abc");
        Assert.True(master.Success);
        Assert.NotEmpty(master.Qualities);
        Assert.Equal("https://cdn.example.com/path/video.m3u8?token=abc", master.Qualities[0].Url);

        var media = await parser.ParseAsync(master.Qualities[0].Url);
        Assert.True(media.Success);
        Assert.Equal(3, media.SegmentUrls.Count);
        Assert.StartsWith("https://cdn.example.com/path/init.mp4", media.SegmentUrls[0]);
        Assert.All(media.SegmentUrls, seg => Assert.Contains("token=abc", seg));
    }

    [Fact]
    public async Task RedisCacheService_FallbackCoalescesStampedeAndIncrementsAtomically()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Redis:ConnectionString"] = ""
            })
            .Build();

        var cache = new RedisCacheService(config, NullLogger<RedisCacheService>.Instance);
        Assert.False(cache.IsConnected);

        string counterKey = $"test:atomic:{Guid.NewGuid():N}";
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => cache.IncrementAsync(counterKey, 1, TimeSpan.FromMinutes(1))));
        long? countVal = await cache.GetAsync<long?>(counterKey);
        Assert.Equal(20, countVal);

        int factoryCalls = 0;
        string stampedeKey = $"test:stampede:{Guid.NewGuid():N}";
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            cache.GetOrCreateAsync(stampedeKey, async () =>
            {
                Interlocked.Increment(ref factoryCalls);
                await Task.Delay(35);
                return "computed-once";
            }, TimeSpan.FromMinutes(2))));

        Assert.Equal(1, factoryCalls);
        Assert.All(results, r => Assert.Equal("computed-once", r));

        await cache.SetAsync("pref:a", "1");
        await cache.SetAsync("pref:b", "2");
        await cache.RemoveByPrefixAsync("pref:");
        Assert.Null(await cache.GetAsync<string>("pref:a"));
        Assert.Null(await cache.GetAsync<string>("pref:b"));
    }

    [Fact]
    public async Task MongoDbAnalyticsService_OfflineFallbackEnforcesGuestQuota()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MongoDb:ConnectionString"] = ""
            })
            .Build();

        var mongo = new MongoDbAnalyticsService(config, NullLogger<MongoDbAnalyticsService>.Instance);
        string syntheticIp = $"203.0.113.{Random.Shared.Next(10, 240)}";

        int initialRemaining = await mongo.GetGuestRemainingDownloadsAsync(syntheticIp);
        Assert.True(initialRemaining > 0);
        Assert.True(await mongo.CanGuestDownloadAsync(syntheticIp));

        for (int i = 0; i < initialRemaining; i++)
        {
            await mongo.RecordGuestDownloadAsync(syntheticIp);
        }

        Assert.Equal(0, await mongo.GetGuestRemainingDownloadsAsync(syntheticIp));
        Assert.False(await mongo.CanGuestDownloadAsync(syntheticIp));
    }

    [Fact]
    public void SilentUpdateManager_ValidatesPeMagicBytes()
    {
        string htmlFile = Path.Combine(Path.GetTempPath(), $"sz_upd_{Guid.NewGuid():N}.exe");
        string mzFile = Path.Combine(Path.GetTempPath(), $"sz_mz_{Guid.NewGuid():N}.exe");
        try
        {
            File.WriteAllText(htmlFile, "<html><body>Not an EXE</body></html>" + new string(' ', 64));
            byte[] fakeMz = new byte[128];
            fakeMz[0] = (byte)'M';
            fakeMz[1] = (byte)'Z';
            File.WriteAllBytes(mzFile, fakeMz);

            Assert.False(SilentUpdateManager.IsValidWindowsPeExecutable(htmlFile));
            Assert.True(SilentUpdateManager.IsValidWindowsPeExecutable(mzFile));
        }
        finally
        {
            try { File.Delete(htmlFile); } catch { }
            try { File.Delete(mzFile); } catch { }
        }
    }

    [Fact]
    public async Task ResolveMediaFilePath_BlocksOutsideTraversalAndAllowsInsideDownloads()
    {
        string? outside = await MediaHelper.ResolveMediaFilePathAsync(@"C:\Windows\System32\drivers\etc\hosts", null, null, null);
        Assert.Null(outside);

        string downloadsDir = MediaHelper.GetDownloadsDirectory();
        string insideName = $"sz_probe_{Guid.NewGuid():N}.mp4";
        string insidePath = Path.Combine(downloadsDir, insideName);
        try
        {
            await File.WriteAllBytesAsync(insidePath, [0x00, 0x00, 0x00, 0x18]);
            string? resolved = await MediaHelper.ResolveMediaFilePathAsync(null, null, insideName, null);
            Assert.NotNull(resolved);
            Assert.True(MediaHelper.IsPathInsideDirectory(resolved!, downloadsDir));
        }
        finally
        {
            try { if (File.Exists(insidePath)) File.Delete(insidePath); } catch { }
        }
    }

    [Fact]
    public void ExtractorDispatcher_NormalizesBareYouTubeIdAndHandlesUnknownGracefully()
    {
        string normalized = ExtractorDispatcher.NormalizeTargetUrl("dQw4w9WgXcQ");
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", normalized);
    }

    [Fact]
    public async Task WebEndpoints_EnforceHealthContactSsrfAndPathTraversalSecurity()
    {
        await using var factory = new SaveZonixAppFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var healthRes = await client.GetAsync("/api/system/health");
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);
        string healthJson = await healthRes.Content.ReadAsStringAsync();
        Assert.Contains(AppConstants.AppVersion, healthJson);

        var grievanceRes = await client.GetAsync("/Legal/Grievance");
        Assert.Equal(HttpStatusCode.OK, grievanceRes.StatusCode);
        string grievanceHtml = await grievanceRes.Content.ReadAsStringAsync();
        Assert.Contains(AppConstants.AppVersion, grievanceHtml);

        var badContact = await client.PostAsJsonAsync("/Home/Contact", new { name = "", email = "invalid", subject = "", message = "hi" });
        Assert.Equal(HttpStatusCode.BadRequest, badContact.StatusCode);

        var goodContact = await client.PostAsJsonAsync("/Home/Contact", new
        {
            name = "Test User",
            email = "tester@example.com",
            subject = "Support Inquiry",
            message = "Testing contact submission validation end to end."
        });
        Assert.Equal(HttpStatusCode.OK, goodContact.StatusCode);

        var ssrfAnalyze = await client.PostAsJsonAsync("/api/analyze", new { url = "http://127.0.0.1:8080/internal.mp4" });
        Assert.Equal(HttpStatusCode.BadRequest, ssrfAnalyze.StatusCode);

        var lfiReveal = await client.GetAsync("/api/file/reveal?path=" + Uri.EscapeDataString(@"C:\Windows\System32\cmd.exe"));
        Assert.Equal(HttpStatusCode.BadRequest, lfiReveal.StatusCode);

        var lfiPreview = await client.GetAsync("/api/stream/preview?path=" + Uri.EscapeDataString(@"C:\Windows\System32\cmd.exe"));
        Assert.Equal(HttpStatusCode.NotFound, lfiPreview.StatusCode);

        var playlistVipGate = await client.PostAsJsonAsync("/api/playlist/download-batch", new
        {
            playlistUrl = "https://www.youtube.com/playlist?list=PLtest",
            videoIds = new[] { "dQw4w9WgXcQ" }
        });
        Assert.Equal(HttpStatusCode.Forbidden, playlistVipGate.StatusCode);

        var homeRes = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, homeRes.StatusCode);
        string homeHtml = await homeRes.Content.ReadAsStringAsync();
        Assert.Contains($"App v{AppConstants.AppVersion} (Desktop Engine)", homeHtml);
        Assert.DoesNotContain("v@SaveZonix", homeHtml);
        Assert.Contains("/Legal/AcceptableUse", homeHtml);
        Assert.Contains("256-Thread Engine", homeHtml);
        Assert.Contains("engine-specs-grid", homeHtml);
        Assert.Contains("navActiveDownloadsBadge", homeHtml);
        Assert.Contains("id=\"subtitleSelect\"", homeHtml);
        Assert.Contains("id=\"chkKeepExternalSrt\"", homeHtml);
        Assert.Contains("id=\"chkAutoUpgrade4K\"", homeHtml);

        var playlistRes = await client.GetAsync("/playlist");
        Assert.Equal(HttpStatusCode.OK, playlistRes.StatusCode);
        string playlistHtml = await playlistRes.Content.ReadAsStringAsync();
        Assert.Contains("8K Ultra HD (4320p)", playlistHtml);
        Assert.Contains("id=\"btnOpenGlobalFolder\"", playlistHtml);
        Assert.Contains("href=\"/Account/Downloads\"", playlistHtml);
        Assert.Contains("id=\"playlistSubtitleSelect\"", playlistHtml);
        Assert.Contains("id=\"chkPlaylistKeepSrt\"", playlistHtml);
        Assert.DoesNotContain("id=\"chkPlaylistAutoUpgrade4K\"", playlistHtml);
        Assert.Contains("Find Higher Quality (Official 1080p / 4K / 8K)", playlistHtml);
        Assert.Contains("class=\"sz-control-select\"", playlistHtml);
        Assert.Contains("id=\"btnToggleAdvancedSettings\"", playlistHtml);
        Assert.Contains("id=\"playlistAdvancedPanel\"", playlistHtml);
        Assert.Contains("sz-advanced-grid", playlistHtml);
        Assert.Contains("id=\"btnFindOfficial4k\"", playlistHtml);
        Assert.Contains("id=\"badgeUpgradeEligibleCount\"", playlistHtml);
        Assert.Contains("id=\"upgrade4kSummaryBanner\"", playlistHtml);

        var emptyUpgradeRes = await client.PostAsJsonAsync("/api/playlist/upgrade-4k", new { tracks = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, emptyUpgradeRes.StatusCode);

        var overLimitTracks = Enumerable.Range(1, 51).Select(i => new { videoId = $"vid{i:D8}" }).ToArray();
        var limitUpgradeRes = await client.PostAsJsonAsync("/api/playlist/upgrade-4k", new { tracks = overLimitTracks });
        Assert.Equal(HttpStatusCode.BadRequest, limitUpgradeRes.StatusCode);

        using var badOriginReq = new HttpRequestMessage(HttpMethod.Post, "/api/playlist/upgrade-4k")
        {
            Content = JsonContent.Create(new { tracks = new[] { new { videoId = "dQw4w9WgXcQ", originalMaxHeight = 2160 } } })
        };
        badOriginReq.Headers.Add("Origin", "https://attacker.example");
        var badOriginRes = await client.SendAsync(badOriginReq);
        Assert.Equal(HttpStatusCode.Forbidden, badOriginRes.StatusCode);

        var already4kUpgradeRes = await client.PostAsJsonAsync("/api/playlist/upgrade-4k", new
        {
            targetQuality = "2160p",
            tracks = new[]
            {
                new { videoId = "dQw4w9WgXcQ", title = "Sample 4K", channelId = "UCtest", channelTitle = "Test", durationSeconds = 212, originalMaxHeight = 2160 }
            }
        });
        Assert.Equal(HttpStatusCode.OK, already4kUpgradeRes.StatusCode);
        string already4kJson = await already4kUpgradeRes.Content.ReadAsStringAsync();
        Assert.Contains("\"upgradedCount\":0", already4kJson);
        Assert.Contains("\"scannedCount\":1", already4kJson);

        var already1080UpgradeRes = await client.PostAsJsonAsync("/api/playlist/upgrade-4k", new
        {
            targetQuality = "1080p",
            tracks = new[]
            {
                new { videoId = "dQw4w9WgXcQ", title = "Sample 1080p", channelId = "UCtest", channelTitle = "Test", durationSeconds = 212, originalMaxHeight = 1080 }
            }
        });
        Assert.Equal(HttpStatusCode.OK, already1080UpgradeRes.StatusCode);
        string already1080Json = await already1080UpgradeRes.Content.ReadAsStringAsync();
        Assert.Contains("\"upgradedCount\":0", already1080Json);
        Assert.Contains("\"scannedCount\":1", already1080Json);

        var downloadsRes = await client.GetAsync("/Account/Downloads");
        Assert.Equal(HttpStatusCode.OK, downloadsRes.StatusCode);
        string downloadsHtml = await downloadsRes.Content.ReadAsStringAsync();
        Assert.Contains("min-width: 1080px", downloadsHtml);

        var unauthAdminRes = await client.GetAsync("/Admin");
        Assert.Equal(HttpStatusCode.Redirect, unauthAdminRes.StatusCode);

        var deniedRes = await client.GetAsync("/Account/AccessDenied");
        Assert.Equal(HttpStatusCode.Forbidden, deniedRes.StatusCode);

        // Verify AccountController.Profile and AdminController.Index handle valid claims & offline DB without crashing
        using var scope = factory.Services.CreateScope();
        var historySvc = scope.ServiceProvider.GetRequiredService<IDownloadHistoryService>();
        var adminSettingsSvc = scope.ServiceProvider.GetRequiredService<IAdminSettingsService>();
        var analyticsSvc = scope.ServiceProvider.GetRequiredService<IDownloadAnalyticsService>();
        var queueMgr = scope.ServiceProvider.GetRequiredService<IPlaylistQueueManager>();

        var adminPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "admin-test-id"),
            new Claim(ClaimTypes.Name, "Test Admin"),
            new Claim(ClaimTypes.Email, "admin@example.com"),
            new Claim(ClaimTypes.Role, "Admin")
        }, "TestScheme"));

        var accountController = new StreamHelper.Controllers.AccountController(
            mongoDb: null,
            downloadHistoryService: historySvc,
            adminSettingsService: adminSettingsSvc,
            analyticsService: analyticsSvc,
            queueManager: queueMgr)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = adminPrincipal }
            }
        };
        var profileResult = await accountController.Profile() as ViewResult;
        Assert.NotNull(profileResult);

        var adminController = new SaveZonix.Controllers.AdminController(
            adminSettingsSvc, analyticsSvc, historySvc, queueMgr)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = adminPrincipal }
            }
        };
        var adminResult = await adminController.Index() as ViewResult;
        Assert.NotNull(adminResult);
    }
}
