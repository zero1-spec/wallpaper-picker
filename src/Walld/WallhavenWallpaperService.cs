using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using WallpaperSuite.Core;

namespace Walld;

/// <summary>
/// Opt-in Wallhaven wallpaper source: searches wallhaven.cc for high-resolution SFW
/// wallpapers and applies the first new one into %APPDATA%\WallpaperPicker\wallhaven.
/// Follows <see cref="DailyWallpaperService"/>: one-shot timers (5 s initial, 4 h
/// interval, 30 min retry), a resume-from-sleep re-check, and absolutely no timer,
/// HttpClient or network while <see cref="AppConfig.WallhavenEnabled"/> is false.
/// </summary>
internal sealed class WallhavenWallpaperService : IDisposable
{
    private const string WallhavenHost = "https://wallhaven.cc";
    private const string ImageHost = "w.wallhaven.cc";
    private const int KeepFiles = 60;
    private const int NextMaxPages = 3; // "Wallhaven: next" looks at up to 3 result pages for an unseen image
    private const long MaxBytes = 25L * 1024 * 1024; // 25 MB
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(30);

    private readonly WalldContext _owner;
    private System.Windows.Forms.Timer? _timer;
    private HttpClient? _http;
    private bool _busy;
    private bool _disposed;

    public WallhavenWallpaperService(WalldContext owner) => _owner = owner;

    /// <summary>Starts or stops the service to match <see cref="AppConfig.WallhavenEnabled"/>.</summary>
    public void Reconfigure()
    {
        StopTimer();
        if (_disposed)
        {
            return;
        }

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        if (!_owner.Config.WallhavenEnabled)
        {
            ReleaseClientIfIdle();
            return;
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Schedule(FirstCheckDelay);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        StopTimer();
        ReleaseClientIfIdle();
    }

    private void ReleaseClientIfIdle()
    {
        if (!_busy && _http is not null)
        {
            _http.Dispose();
            _http = null;
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && !_disposed && _owner.Config.WallhavenEnabled)
        {
            _owner.RunOnUiThread(() =>
            {
                StopTimer();
                Schedule(TimeSpan.FromSeconds(30)); // give the network time to come back
            });
        }
    }

    private void Schedule(TimeSpan delay)
    {
        StopTimer();
        _timer = new System.Windows.Forms.Timer { Interval = (int)Math.Clamp(delay.TotalMilliseconds, 1000, int.MaxValue) };
        _timer.Tick += (_, _) =>
        {
            StopTimer();
            _ = RunCheckAsync();
        };
        _timer.Start();
    }

    private void StopTimer()
    {
        _timer?.Stop();
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>Manual trigger from Settings ("Fetch now"); returns a status/error message for the UI.</summary>
    public async Task<string> FetchNowAsync()
    {
        if (_disposed)
        {
            return "Wallpaper source is shut down.";
        }

        // A scheduled check (or an earlier click) is still running: don't start a second
        // download, and don't clear the flag that call owns.
        if (_busy)
        {
            return "A fetch is already in progress. Try again in a moment.";
        }

        _busy = true;
        try
        {
            return await CheckAsync();
        }
        catch (HttpRequestException ex)
        {
            SimpleLogger.Warn($"wallhaven: manual fetch failed ({ex.Message})");
            return $"Request failed: {ex.Message}";
        }
        catch (TaskCanceledException)
        {
            SimpleLogger.Warn("wallhaven: manual fetch timed out");
            return "Request timed out.";
        }
        catch (JsonException ex)
        {
            SimpleLogger.Warn($"wallhaven: manual fetch bad response ({ex.Message})");
            return $"Could not read the Wallhaven response: {ex.Message}";
        }
        catch (Exception ex)
        {
            SimpleLogger.Error("wallhaven: manual fetch unexpected failure", ex);
            return $"Error: {ex.Message}";
        }
        finally
        {
            _busy = false;
            if (_disposed || !_owner.Config.WallhavenEnabled)
            {
                ReleaseClientIfIdle();
            }
        }
    }

    /// <summary>
    /// Manual "Wallhaven: next": fetches a fresh, not-yet-downloaded wallpaper right now (random pick among
    /// the unseen results) and applies it. Only works while the source is enabled (no network otherwise).
    /// Returns whether a wallpaper was applied plus a message for the user.
    /// </summary>
    public async Task<(bool Applied, string Message)> NextAsync()
    {
        if (_disposed)
        {
            return (false, "Wallpaper source is shut down.");
        }

        if (!_owner.Config.WallhavenEnabled)
        {
            return (false, "Turn on \"Wallhaven wallpapers\" first (tray menu or Settings > General).");
        }

        if (_busy)
        {
            return (false, "Already fetching a wallpaper, please wait a moment.");
        }

        _busy = true;
        try
        {
            return await FetchRandomNewAsync();
        }
        catch (HttpRequestException ex)
        {
            SimpleLogger.Warn($"wallhaven: next failed ({ex.Message})");
            return (false, $"Request failed: {ex.Message}");
        }
        catch (TaskCanceledException)
        {
            SimpleLogger.Warn("wallhaven: next timed out");
            return (false, "Request timed out.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            SimpleLogger.Warn($"wallhaven: next failed ({ex.GetType().Name}: {ex.Message})");
            return (false, $"Wallhaven error: {ex.Message}");
        }
        catch (Exception ex)
        {
            SimpleLogger.Error("wallhaven: next unexpected failure", ex);
            return (false, $"Error: {ex.Message}");
        }
        finally
        {
            _busy = false;
            if (_disposed || !_owner.Config.WallhavenEnabled)
            {
                ReleaseClientIfIdle();
            }
        }
    }

    /// <summary>Searches up to <see cref="NextMaxPages"/> pages, picks a random unseen image, downloads and applies it.</summary>
    private async Task<(bool Applied, string Message)> FetchRandomNewAsync()
    {
        HttpClient client = _http ??= CreateClient();
        Directory.CreateDirectory(AppPaths.WallhavenDir);

        for (int page = 1; page <= NextMaxPages; page++)
        {
            string json = await client.GetStringAsync(BuildUrl(_owner.Config, page));

            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("unexpected Wallhaven response (missing data array)");
            }

            var candidates = new List<(string Id, string Url, string Ext, string Resolution)>();
            foreach (JsonElement item in data.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
                if (!IsValidId(id) || IsSaved(id))
                {
                    continue;
                }

                string image = GetImageUrl(item, out string ext);
                if (ext.Length == 0)
                {
                    continue;
                }

                string resolution = item.TryGetProperty("resolution", out JsonElement rEl) ? rEl.GetString() ?? "" : "";
                candidates.Add((id, image, ext, resolution));
            }

            if (candidates.Count == 0)
            {
                continue; // everything on this page is already downloaded; try the next page
            }

            var pick = candidates[Random.Shared.Next(candidates.Count)];
            string stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string target = Path.Combine(AppPaths.WallhavenDir, $"{stamp}_wh_{pick.Id}{pick.Ext}");

            await DownloadAsync(client, pick.Url, target);
            Cleanup();

            if (_disposed || !_owner.Config.WallhavenEnabled)
            {
                return (false, $"Downloaded wallpaper {pick.Id}; source is now off.");
            }

            SimpleLogger.Info($"wallhaven: next -> downloaded {pick.Id} ({pick.Resolution})");
            _owner.RunOnUiThread(() => _owner.ApplyWallhavenWallpaper(target, pick.Resolution, force: true));
            return (true, $"Applied wallpaper {pick.Id} ({pick.Resolution}).");
        }

        return (false, "No new wallpaper found. Try another keyword or sorting \"random\" in Settings > General.");
    }

    private async Task RunCheckAsync()
    {
        if (_busy || _disposed || !_owner.Config.WallhavenEnabled)
        {
            return;
        }

        _busy = true;
        TimeSpan next = RetryInterval;
        try
        {
            await CheckAsync();
            next = CheckInterval;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException
                                       or InvalidDataException or KeyNotFoundException or InvalidOperationException)
        {
            SimpleLogger.Warn($"wallhaven: check failed ({ex.GetType().Name}: {ex.Message}); retrying in {RetryInterval.TotalMinutes:0} min");
        }
        catch (Exception ex)
        {
            SimpleLogger.Error("wallhaven: unexpected failure", ex);
        }
        finally
        {
            _busy = false;
            if (_disposed || !_owner.Config.WallhavenEnabled)
            {
                ReleaseClientIfIdle();
            }
            else
            {
                Schedule(next);
            }
        }
    }

    /// <summary>Searches Wallhaven, then downloads and applies the first new wallpaper. Returns a status message.</summary>
    private async Task<string> CheckAsync()
    {
        AppConfig config = _owner.Config;
        HttpClient client = _http ??= CreateClient();

        string url = BuildUrl(config);
        string json = await client.GetStringAsync(url);

        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("unexpected Wallhaven response (missing data array)");
        }

        Directory.CreateDirectory(AppPaths.WallhavenDir);

        foreach (JsonElement item in data.EnumerateArray())
        {
            string id = item.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
            if (!IsValidId(id) || IsSaved(id))
            {
                continue;
            }

            string image = GetImageUrl(item, out string ext);
            if (ext.Length == 0)
            {
                continue;
            }

            string resolution = item.TryGetProperty("resolution", out JsonElement rEl) ? rEl.GetString() ?? "" : "";
            string stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string target = Path.Combine(AppPaths.WallhavenDir, $"{stamp}_wh_{id}{ext}");

            await DownloadAsync(client, image, target);
            Cleanup();

            if (_disposed || !_owner.Config.WallhavenEnabled)
            {
                return $"Downloaded wallpaper {id} ({resolution}); source is now off.";
            }

            SimpleLogger.Info($"wallhaven: downloaded {id} ({resolution})");
            _owner.RunOnUiThread(() => _owner.ApplyWallhavenWallpaper(target, resolution));
            return $"Applied wallpaper {id} ({resolution}).";
        }

        return "No new wallpaper found.";
    }

    /// <summary>Builds the Wallhaven search URL from the current config.</summary>
    private static string BuildUrl(AppConfig config, int page = 1)
    {
        string categories = AppConfig.WallhavenCategoryCodes(config.WallhavenCategory);
        string sorting = config.WallhavenSorting is ("toplist" or "random" or "views" or "favorites" or "date_added")
            ? config.WallhavenSorting
            : "toplist";
        string topRange = config.WallhavenTopRange is ("1d" or "3d" or "1w" or "1M")
            ? config.WallhavenTopRange
            : "1w";

        var sb = new StringBuilder($"{WallhavenHost}/api/v1/search?categories={categories}&purity=100&sorting={sorting}&topRange={topRange}&atleast=1920x1080&ratios=16x9,16x10,21x9");
        if (!string.IsNullOrWhiteSpace(config.WallhavenQuery))
        {
            sb.Append("&q=").Append(Uri.EscapeDataString(config.WallhavenQuery.Trim()));
        }

        if (page > 1)
        {
            sb.Append("&page=").Append(page.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>Resolves the image URL (w.wallhaven.cc over HTTPS only) and its file extension.</summary>
    private static string GetImageUrl(JsonElement item, out string ext)
    {
        ext = "";
        string? candidate = item.TryGetProperty("path", out JsonElement p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : item.TryGetProperty("url", out JsonElement u) && u.ValueKind == JsonValueKind.String
                ? u.GetString()
                : null;

        if (string.IsNullOrWhiteSpace(candidate)
            || !Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals(ImageHost, StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        string lower = uri.AbsolutePath.ToLowerInvariant();
        if (lower.EndsWith(".png", StringComparison.Ordinal))
        {
            ext = ".png";
        }
        else if (lower.EndsWith(".jpg", StringComparison.Ordinal) || lower.EndsWith(".jpeg", StringComparison.Ordinal))
        {
            ext = ".jpg";
        }
        else if (item.TryGetProperty("file_type", out JsonElement ft) && ft.ValueKind == JsonValueKind.String)
        {
            string type = ft.GetString() ?? "";
            if (type.Contains("png", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".png";
            }
            else if (type.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || type.Contains("jpg", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".jpg";
            }
        }

        return ext.Length == 0 ? "" : candidate!;
    }

    private static bool IsValidId(string id)
        => id.Length > 0 && id.All(char.IsAsciiLetterOrDigit);

    private static bool IsSaved(string id)
    {
        if (!IsValidId(id))
        {
            return false;
        }

        try
        {
            return Directory.EnumerateFiles(AppPaths.WallhavenDir, $"*_{id}.*").Any();
        }
        catch
        {
            return false;
        }
    }

    private async Task DownloadAsync(HttpClient client, string imageUrl, string target)
    {
        string tmp = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.part";
        try
        {
            using HttpResponseMessage response = await client.GetAsync(
                imageUrl,
                HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxBytes)
            {
                throw new InvalidDataException($"image too large ({contentLength / 1024} KB)");
            }

            long total = 0;
            var header = new byte[4];
            int headerRead = 0;
            var buffer = new byte[8192];

            await using (var source = await response.Content.ReadAsStreamAsync())
            await using (var dest = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    total += read;
                    if (total > MaxBytes)
                    {
                        throw new InvalidDataException($"image exceeded maximum size ({MaxBytes / 1024} KB)");
                    }

                    if (headerRead < header.Length)
                    {
                        int copy = Math.Min(read, header.Length - headerRead);
                        Array.Copy(buffer, 0, header, headerRead, copy);
                        headerRead += copy;
                    }

                    await dest.WriteAsync(buffer.AsMemory(0, read));
                }

                await dest.FlushAsync();
            }

            byte[] magic = headerRead == header.Length ? header : header[..headerRead];
            if (!IsJpeg(magic) && !IsPng(magic))
            {
                throw new InvalidDataException("not a JPEG or PNG");
            }

            File.Move(tmp, target, overwrite: true);
            SimpleLogger.Info($"wallhaven: saved {total / 1024} KB");
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
                // Nothing to clean up.
            }
        }
    }

    private static bool IsJpeg(byte[] b) => b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    private static bool IsPng(byte[] b) => b.Length >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47;

    /// <summary>Keeps the newest downloads (favorites are never removed).</summary>
    private void Cleanup()
    {
        try
        {
            AppConfig config = _owner.Config;
            foreach (string old in Directory.EnumerateFiles(AppPaths.WallhavenDir)
                         .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                         .Skip(KeepFiles)
                         .Where(path => !config.IsFavorite(path)))
            {
                File.Delete(old);
            }
        }
        catch (Exception ex)
        {
            SimpleLogger.Warn($"wallhaven: cleanup failed ({ex.Message})");
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"WallpaperSuite/{VersionString()}");
        return client;
    }

    private static string VersionString()
    {
        Version? version = Assembly.GetEntryAssembly()?.GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }
}