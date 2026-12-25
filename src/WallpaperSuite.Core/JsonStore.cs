using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WallpaperSuite.Core;

/// <summary>
/// Generic JSON load/save for a settings file.
/// Load never throws (missing or corrupt file returns a default instance);
/// Save is atomic and cross-process synchronized using a named mutex and unique temp file.
/// </summary>
public sealed class JsonStore<T> where T : class, new()
{
    private static readonly TimeSpan MutexTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        // Keep hotkey strings like "Alt+Shift+W" readable in the file.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _filePath;
    private readonly string _mutexName;

    public JsonStore(string filePath)
    {
        _filePath = filePath;
        _mutexName = BuildMutexName(filePath);
    }

    public string FilePath => _filePath;

    public T Load()
    {
        return WithFileMutex(LoadCore, () => new T());
    }

    public bool Save(T value)
    {
        return WithFileMutex(() => SaveCore(value), () => false);
    }

    /// <summary>
    /// Performs an atomic cross-process read-modify-write cycle under the store's named mutex.
    /// Returns true if the updated value was saved successfully.
    /// </summary>
    public bool Update(Func<T, T> updater)
    {
        return WithFileMutex(() =>
        {
            T current = LoadCore();
            T updated = updater(current);
            return SaveCore(updated);
        }, () => false);
    }

    private T LoadCore()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new T();
            }

            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return JsonSerializer.Deserialize<T>(stream, SerializerOptions) ?? new T();
        }
        catch (Exception ex)
        {
            // Corrupt or unreadable file must never take the daemon down.
            SimpleLogger.Error($"failed to load {typeof(T).Name} from '{_filePath}'; using defaults", ex);
            return new T();
        }
    }

    private bool SaveCore(T value)
    {
        string? tempPath = null;
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Write to a unique temp file next to the target, then swap it in atomically.
            tempPath = $"{_filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(_filePath))
            {
                try
                {
                    File.Replace(tempPath, _filePath, destinationBackupFileName: null);
                }
                catch (IOException)
                {
                    // File.Replace needs NTFS; fall back to a plain overwrite.
                    File.Move(tempPath, _filePath, overwrite: true);
                }
            }
            else
            {
                File.Move(tempPath, _filePath, overwrite: true);
            }

            tempPath = null;
            return true;
        }
        catch (Exception ex)
        {
            SimpleLogger.Error($"failed to save {typeof(T).Name} to '{_filePath}'", ex);
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    private TResult WithFileMutex<TResult>(Func<TResult> action, Func<TResult> onTimeout)
    {
        Mutex? mutex = null;
        bool acquired = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, _mutexName);
            try
            {
                acquired = mutex.WaitOne(MutexTimeout);
            }
            catch (AbandonedMutexException)
            {
                // Previous owner exited abruptly; we now hold the mutex.
                acquired = true;
            }

            if (!acquired)
            {
                SimpleLogger.Warn($"timed out waiting for JSON file mutex '{_mutexName}' on '{_filePath}'");
                return onTimeout();
            }

            return action();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            SimpleLogger.Warn($"JSON file mutex unavailable for '{_filePath}' ({ex.Message}); proceeding without cross-process lock");
            return action();
        }
        finally
        {
            if (acquired && mutex is not null)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                    // Ignore release errors during shutdown.
                }
            }

            mutex?.Dispose();
        }
    }

    private static string BuildMutexName(string filePath)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(filePath).ToUpperInvariant();
        }
        catch
        {
            normalized = filePath.ToUpperInvariant();
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"Local\\WallpaperSuite.Json.{Convert.ToHexString(hash)[..16]}";
    }
}
