using System;
using System.Collections.Generic;
using System.IO;

namespace SaveZonix.Extensions;

public static class DotEnvLoader
{
    public static void Load(string? rootDir = null, bool includeProcessDirs = true)
    {
        var candidates = new List<string>();
        var searchDirs = includeProcessDirs
            ? new[] { rootDir, Directory.GetCurrentDirectory(), AppContext.BaseDirectory }
            : new[] { rootDir };

        var fileNames = new[] { ".env", ".env.render", "SaveZonix.env" };

        foreach (var startDir in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(startDir) || !Directory.Exists(startDir)) continue;
            var dir = new DirectoryInfo(startDir);
            int maxDepth = includeProcessDirs ? 5 : 1;
            for (int depth = 0; depth < maxDepth && dir != null; depth++)
            {
                foreach (var name in fileNames)
                {
                    var full = Path.Combine(dir.FullName, name);
                    if (File.Exists(full) && !candidates.Contains(full, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(full);
                    }
                }
                dir = dir.Parent;
            }
        }

        foreach (var filePath in candidates)
        {
            LoadFile(filePath);
        }

        // Map standard MERN / Render environment variables onto ASP.NET IConfiguration keys
        MapAlias("MongoDb__ConnectionString", "MONGO_URI", "MONGODB_URI");
        MapAlias("Brevo__ApiKey", "BREVO_API_KEY");
        MapAlias("Brevo__SenderEmail", "BREVO_SENDER_EMAIL");
        MapAlias("Smtp__Host", "SMTP_HOST", "SMTP_SERVER");
        MapAlias("Smtp__Port", "SMTP_PORT");
        MapAlias("Smtp__User", "SMTP_USER", "SMTP_EMAIL");
        MapAlias("Smtp__Password", "SMTP_PASS", "SMTP_PASSWORD");
        MapAlias("Smtp__From", "SMTP_FROM");
        MapAlias("Authentication__Google__ClientId", "GOOGLE_CLIENT_ID");
        MapAlias("Authentication__Google__ClientSecret", "GOOGLE_CLIENT_SECRET");
    }

    private static void LoadFile(string path)
    {
        try
        {
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;

                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0) continue;

                string key = line.Substring(0, eqIdx).Trim();
                string value = line.Substring(eqIdx + 1).Trim();

                if ((value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2) ||
                    (value.StartsWith('\'') && value.EndsWith('\'') && value.Length >= 2))
                {
                    value = value.Substring(1, value.Length - 2).Trim();
                }

                if (!string.IsNullOrEmpty(key) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                {
                    Environment.SetEnvironmentVariable(key, value);
                }
            }
        }
        catch
        {
            // Ignore unreadable optional env files
        }
    }

    private static void MapAlias(string targetKey, params string[] sourceKeys)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(targetKey))) return;
        foreach (var src in sourceKeys)
        {
            var val = Environment.GetEnvironmentVariable(src);
            if (!string.IsNullOrWhiteSpace(val))
            {
                Environment.SetEnvironmentVariable(targetKey, val.Trim());
                return;
            }
        }
    }
}
