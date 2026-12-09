using System;
using System.IO;
using SaveZonix.Core;
using Xunit;

namespace SaveZonix.Tests;

public class CoreTests
{
    [Theory]
    [InlineData("ValidFileName.mp4", "ValidFileName.mp4")]
    [InlineData("File:with*invalid?chars\"<>|.mp4", "File-with-invalid-chars-.mp4")]
    [InlineData("../../etc/passwd.mp4", "etc-passwd.mp4")]
    [InlineData("", "video.mp4")]
    public void SanitizeFileName_CleansDangerousCharacters(string input, string expected)
    {
        string sanitized = MediaHelper.SanitizeFileName(input);
        Assert.DoesNotContain(":", sanitized);
        Assert.DoesNotContain("*", sanitized);
        Assert.DoesNotContain("?", sanitized);
        Assert.DoesNotContain("\"", sanitized);
        Assert.DoesNotContain("<", sanitized);
        Assert.DoesNotContain(">", sanitized);
        Assert.DoesNotContain("|", sanitized);
        Assert.DoesNotContain("/", sanitized);
        Assert.DoesNotContain("\\", sanitized);
        Assert.Equal(expected, sanitized);
    }

    [Theory]
    [InlineData("https://example.com/watch?season=2&episode=5", 2, 5, "S02E05")]
    [InlineData("Show Name S01E03 1080p", 1, 3, "S01E03")]
    [InlineData("Random Video Title", null, null, null)]
    public void ExtractSeasonAndEpisode_IdentifiesPatterns(string input, int? expectedSeason, int? expectedEpisode, string? expectedTag)
    {
        var (season, episode, tag) = MediaHelper.ExtractSeasonAndEpisode(input);
        Assert.Equal(expectedSeason, season);
        Assert.Equal(expectedEpisode, episode);
        Assert.Equal(expectedTag, tag);
    }

    [Fact]
    public void PasswordHashing_UsesBCrypt_AndVerifiesCorrectly()
    {
        string rawPassword = "StrongPassword@2026";
        string hash = MediaHelper.HashPassword(rawPassword);

        // Assert BCrypt prefix
        Assert.StartsWith("$2", hash);

        // Verify password passes
        Assert.True(MediaHelper.VerifyPassword(rawPassword, hash));

        // Verify incorrect password fails
        Assert.False(MediaHelper.VerifyPassword("WrongPassword", hash));
    }

    [Fact]
    public void LegacyPasswordHash_FallbackVerification_Works()
    {
        string rawPassword = "LegacyUser123!";
        // Construct legacy SHA-256 hash
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var bytes = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(rawPassword + "SaveZonix_Salt_2026"));
        string legacyHash = Convert.ToBase64String(bytes);

        // Verify legacy password passes through fallback
        Assert.True(MediaHelper.VerifyPassword(rawPassword, legacyHash));

        // Wrong password fails
        Assert.False(MediaHelper.VerifyPassword("IncorrectLegacy", legacyHash));
    }

    [Fact]
    public void ConcurrencyBounds_RespectsStrictAndOpenCdnLimits()
    {
        using var downloader = new Zonix.Core.ParallelDownloader();
        Assert.Equal(24, downloader.GetOptimizedConcurrency("https://cdn.pornhub.com/video/1080p.mp4", 128));
        Assert.Equal(128, downloader.GetOptimizedConcurrency("https://cdn.example.com/media/1080p.mp4", 128));
        Assert.Equal(256, downloader.GetOptimizedConcurrency("https://cdn.example.com/media/1080p.mp4", 512));
        Assert.Equal(1, downloader.GetOptimizedConcurrency(null, 0));
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin", false)]
    [InlineData("http://localhost:5000", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("http://10.0.0.1/internal", false)]
    [InlineData("http://192.168.1.100/router", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("gopher://evil.com/1", false)]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", true)]
    [InlineData("https://commondatastorage.googleapis.com/gtv-videos-bucket/sample/BigBuckBunny.mp4", true)]
    [InlineData("dQw4w9WgXcQ", true)]
    public void IsSafePublicDownloadUrl_ValidatesCorrectly(string url, bool expectedSafe)
    {
        bool isSafe = Zonix.Core.StreamSecurityHelper.IsSafePublicDownloadUrl(url, out var reason);
        Assert.Equal(expectedSafe, isSafe);
        if (!expectedSafe)
        {
            Assert.NotNull(reason);
        }
    }

    [Fact]
    public void GetAvailableUniqueFilePath_PreventsPathTraversalEscape()
    {
        string baseFolder = Path.Combine(Path.GetTempPath(), "savezonix_safe_dir");
        Directory.CreateDirectory(baseFolder);

        try
        {
            string maliciousFileName = "../../Windows/System32/malicious.dll";
            string resolvedPath = MediaHelper.GetAvailableUniqueFilePath(baseFolder, maliciousFileName);

            Assert.StartsWith(Path.GetFullPath(baseFolder), Path.GetFullPath(resolvedPath), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("malicious.dll", Path.GetFileName(resolvedPath));
        }
        finally
        {
            try { Directory.Delete(baseFolder, true); } catch { }
        }
    }

    [Fact]
    public void DotEnvLoader_ParsesSaveZonixEnvAndMapsConfigurationKeys()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"sz_env_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string[] trackedVars =
        {
            "SZ_TEST_QUOTED_KEY",
            "BREVO_API_KEY",
            "Brevo__ApiKey",
            "MONGO_URI",
            "MongoDb__ConnectionString"
        };
        var backup = new System.Collections.Generic.Dictionary<string, string?>();
        foreach (var k in trackedVars)
        {
            backup[k] = Environment.GetEnvironmentVariable(k);
            Environment.SetEnvironmentVariable(k, null);
        }

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "SaveZonix.env"),
                "# comment line\n" +
                "SZ_TEST_QUOTED_KEY=\"synthetic_value_123\"\n" +
                "BREVO_API_KEY=synthetic_brevo_key_value\n" +
                "MONGO_URI=\"mongodb://synthetic.local:27017/TestDb\"\n");

            SaveZonix.Extensions.DotEnvLoader.Load(tempDir, includeProcessDirs: false);

            Assert.Equal("synthetic_value_123", Environment.GetEnvironmentVariable("SZ_TEST_QUOTED_KEY"));
            Assert.Equal("synthetic_brevo_key_value", Environment.GetEnvironmentVariable("Brevo__ApiKey"));
            Assert.Equal("mongodb://synthetic.local:27017/TestDb", Environment.GetEnvironmentVariable("MongoDb__ConnectionString"));
        }
        finally
        {
            foreach (var kv in backup)
            {
                Environment.SetEnvironmentVariable(kv.Key, kv.Value);
            }
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void MediaHelper_FormatsResolutionCodecsAndRepairsBareYouTubeWatchUrl()
    {
        Assert.Equal("4320p (8K)", MediaHelper.FormatDatabaseResolutionLabel(4320));
        Assert.Equal("2160p (4K)", MediaHelper.FormatDatabaseResolutionLabel(2160));
        Assert.Equal("1440p (2K)", MediaHelper.FormatDatabaseResolutionLabel(1440));
        Assert.Equal("1080p", MediaHelper.FormatDatabaseResolutionLabel(1080));

        Assert.Equal("VP9", MediaHelper.NormalizeVideoCodecName("vp09.00.51.08"));
        Assert.Equal("AV1", MediaHelper.NormalizeVideoCodecName("av01.0.12M.08"));
        Assert.Equal("H.264", MediaHelper.NormalizeVideoCodecName("avc1.640028"));

        Assert.Equal(
            "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            MediaHelper.NormalizeYouTubeSourceUrl("https://www.youtube.com/watch", "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg"));

        Assert.Equal(
            "Dilbar Ki Aankhon Ka",
            MediaHelper.CleanDisplayTitle("(12) Dilbar Ki Aankhon Ka - YouTube"));
    }

    [Fact]
    public void SubtitleHelpers_ParseModesMapIso6392AndPrioritizeManualTracks()
    {
        Assert.False(MediaHelper.ParseSubtitleSelection(null).Enabled);
        Assert.False(MediaHelper.ParseSubtitleSelection("none").Enabled);

        var enHi = MediaHelper.ParseSubtitleSelection("en_hi");
        Assert.True(enHi.Enabled);
        Assert.False(enHi.IncludeAll);
        Assert.Equal(new[] { "en", "hi" }, enHi.PreferredLanguages);

        var allPref = MediaHelper.ParseSubtitleSelection("all");
        Assert.True(allPref.Enabled);
        Assert.True(allPref.IncludeAll);

        Assert.Equal("eng", MediaHelper.ToIso6392LanguageCode("en-US"));
        Assert.Equal("hin", MediaHelper.ToIso6392LanguageCode("hi"));
        Assert.Equal("jpn", MediaHelper.ToIso6392LanguageCode("ja"));
        Assert.Equal("und", MediaHelper.ToIso6392LanguageCode("unknown"));

        var candidates = new[]
        {
            new Zonix.Core.SubtitleTrackDescriptor { LanguageCode = "en", LanguageName = "English (auto)", IsAutoGenerated = true },
            new Zonix.Core.SubtitleTrackDescriptor { LanguageCode = "en-US", LanguageName = "English (US)", IsAutoGenerated = false },
            new Zonix.Core.SubtitleTrackDescriptor { LanguageCode = "hi", LanguageName = "Hindi (auto)", IsAutoGenerated = true },
            new Zonix.Core.SubtitleTrackDescriptor { LanguageCode = "es", LanguageName = "Spanish", IsAutoGenerated = false }
        };

        var selectedEnHi = Zonix.Core.Extractors.YouTubeExtractor.SelectSubtitleDescriptors(candidates, "en_hi");
        Assert.Equal(2, selectedEnHi.Count);
        Assert.Equal("en-US", selectedEnHi[0].LanguageCode);
        Assert.False(selectedEnHi[0].IsAutoGenerated);
        Assert.Equal("hi", selectedEnHi[1].LanguageCode);

        var selectedAll = Zonix.Core.Extractors.YouTubeExtractor.SelectSubtitleDescriptors(candidates, "all");
        Assert.Equal(3, selectedAll.Count);
        Assert.Equal(new[] { "en-US", "es", "hi" }, System.Linq.Enumerable.Select(selectedAll, t => t.LanguageCode).ToArray());
    }

    [Fact]
    public async System.Threading.Tasks.Task MuxVideoAndAudioAsync_EmbedsMultiLanguageSoftSubtitlesIntoMp4Losslessly()
    {
        string ffmpeg = MediaHelper.GetFfmpegPath();
        string ffprobe = MediaHelper.GetFfprobePath();
        if (!File.Exists(ffmpeg) || !File.Exists(ffprobe))
        {
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"sz_sub_mux_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string rawVideo = Path.Combine(tempDir, "video.mp4");
            string rawAudio = Path.Combine(tempDir, "audio.m4a");
            string subHi = Path.Combine(tempDir, "sub_00_hi.srt");
            string subEn = Path.Combine(tempDir, "sub_01_en.srt");
            string finalOut = Path.Combine(tempDir, "output_with_subs.mp4");

            var vRes = await MediaHelper.RunProcessAsync(ffmpeg, new[]
            {
                "-nostdin", "-f", "lavfi", "-i", "color=c=blue:s=320x180:d=2",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", rawVideo
            }, TimeSpan.FromSeconds(20));
            Assert.True(vRes.Success, vRes.StdErr);

            var aRes = await MediaHelper.RunProcessAsync(ffmpeg, new[]
            {
                "-nostdin", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
                "-c:a", "aac", "-y", rawAudio
            }, TimeSpan.FromSeconds(20));
            Assert.True(aRes.Success, aRes.StdErr);

            await File.WriteAllTextAsync(subHi,
                "1\r\n00:00:00,000 --> 00:00:01,500\r\nनमस्ते SaveZonix\r\n\r\n",
                System.Text.Encoding.UTF8);
            await File.WriteAllTextAsync(subEn,
                "1\r\n00:00:00,000 --> 00:00:01,500\r\nHello SaveZonix\r\n\r\n",
                System.Text.Encoding.UTF8);

            var subs = new[]
            {
                new MediaHelper.SubtitleTrackInput(subHi, "hi", "Hindi", false),
                new MediaHelper.SubtitleTrackInput(subEn, "en", "English", false)
            };

            bool muxOk = await MediaHelper.MuxVideoAndAudioAsync(rawVideo, rawAudio, finalOut, subs);
            Assert.True(muxOk);
            Assert.True(File.Exists(finalOut));

            var probe = await MediaHelper.RunProcessAsync(ffprobe, new[]
            {
                "-v", "error", "-show_streams", "-of", "json", finalOut
            }, TimeSpan.FromSeconds(10));
            Assert.True(probe.Success, probe.StdErr);

            using var json = System.Text.Json.JsonDocument.Parse(probe.StdOut);
            var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToList();
            var subtitleStreams = streams.Where(s => s.GetProperty("codec_type").GetString() == "subtitle").ToList();

            Assert.Equal(2, subtitleStreams.Count);
            Assert.Equal("mov_text", subtitleStreams[0].GetProperty("codec_name").GetString());
            Assert.Equal("hin", subtitleStreams[0].GetProperty("tags").GetProperty("language").GetString());
            Assert.Equal("mov_text", subtitleStreams[1].GetProperty("codec_name").GetString());
            Assert.Equal("eng", subtitleStreams[1].GetProperty("tags").GetProperty("language").GetString());

            var savedExternal = MediaHelper.SaveExternalSubtitlesAlongsideVideo(finalOut, subs);
            Assert.Equal(2, savedExternal.Count);
            Assert.All(savedExternal, p => Assert.True(File.Exists(p)));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void OfficialUpgradeGuardrails_VerifyChannelDurationVariantSimilarityAndCleaning()
    {
        string cleaned = Zonix.Core.Extractors.YouTubeExtractor.CleanTitleForUpgradeSearch(
            "Taras - Full Video [Official Video] | Munjya | Sharvari & Abhay Verma (4K HD Audio)");
        Assert.Equal("Taras Munjya Sharvari & Abhay Verma", cleaned);

        var origDur = TimeSpan.FromSeconds(167);

        // Passes all guardrails (same channel, within ±5s, clean title overlap >= 70%)
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.PassesPreManifestGuardrails(
            "orig123", "UC_OFFICIAL", origDur,
            "Taras - Full Video | Munjya | Sharvari & Abhay Verma",
            "upgr456", "UC_OFFICIAL", TimeSpan.FromSeconds(170),
            "Taras (4K UHD) | Munjya | Sharvari & Abhay Verma"));

        // Rejects wrong channel (prevents third-party AI upscales)
        Assert.False(Zonix.Core.Extractors.YouTubeExtractor.PassesPreManifestGuardrails(
            "orig123", "UC_OFFICIAL", origDur,
            "Taras | Munjya | Sharvari",
            "upgr456", "UC_RANDOM_REUPLOADER", origDur,
            "Taras 4K | Munjya | Sharvari"));

        // Rejects duration diff > ±5 seconds
        Assert.False(Zonix.Core.Extractors.YouTubeExtractor.PassesPreManifestGuardrails(
            "orig123", "UC_OFFICIAL", origDur,
            "Taras | Munjya | Sharvari",
            "upgr456", "UC_OFFICIAL", TimeSpan.FromSeconds(173),
            "Taras 4K | Munjya | Sharvari"));

        // Rejects variant keywords unless original has them
        foreach (var variant in new[] { "Remix", "Unplugged", "Reprise", "Acoustic", "Slowed", "Lo-Fi", "Mashup", "Cover", "Instrumental" })
        {
            Assert.False(Zonix.Core.Extractors.YouTubeExtractor.PassesPreManifestGuardrails(
                "orig123", "UC_OFFICIAL", origDur,
                "Taras | Munjya | Sharvari",
                "upgr456", "UC_OFFICIAL", origDur,
                $"Taras {variant} | Munjya | Sharvari"));
        }

        // Allows variant keyword if the original video ALSO explicitly contains it
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.PassesPreManifestGuardrails(
            "orig123", "UC_OFFICIAL", origDur,
            "Taras Acoustic | Munjya | Sharvari",
            "upgr456", "UC_OFFICIAL", origDur,
            "Taras Acoustic 4K | Munjya | Sharvari"));

        // Rejects low title similarity (< 70% word overlap)
        Assert.False(Zonix.Core.Extractors.YouTubeExtractor.PassesPreManifestGuardrails(
            "orig123", "UC_OFFICIAL", origDur,
            "Taras | Munjya | Sharvari",
            "upgr456", "UC_OFFICIAL", origDur,
            "Taras Complete Film Munjya Full Jukebox Hits Collection 2024"));

        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("Best"));
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("4320p"));
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("2160p"));
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("1440p"));
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("1080p"));
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("720p"));
        Assert.True(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("480p"));
        Assert.False(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("360p"));
        Assert.False(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("AudioOnly"));
        Assert.False(Zonix.Core.Extractors.YouTubeExtractor.IsAutoUpgradeEligibleQuality("MP3"));

        Assert.Equal("8K", Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(4320));
        Assert.Equal("4K", Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(2160));
        Assert.Equal("2K", Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(1440));
        Assert.Equal("1080p", Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(1080));
        Assert.Equal("720p", Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(720));
        Assert.Equal("480p", Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(480));
        Assert.Equal("144p", Zonix.Core.Extractors.YouTubeExtractor.FormatResolutionTierLabel(144));
    }
}
