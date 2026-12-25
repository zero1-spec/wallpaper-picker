namespace WallpaperSuite.Core;

/// <summary>Persisted shape of history.json.</summary>
public sealed class HistoryData
{
    /// <summary>Applied wallpaper paths, oldest first.</summary>
    public List<string> Paths { get; set; } = [];

    /// <summary>Position of the currently applied entry, or -1 when unknown.</summary>
    public int Index { get; set; } = -1;

    /// <summary>Per-monitor mode: applied sets (monitor id -> path), oldest first.</summary>
    public List<Dictionary<string, string>> Sets { get; set; } = [];

    /// <summary>Position of the current set in <see cref="Sets"/>, or -1.</summary>
    public int SetIndex { get; set; } = -1;
}

/// <summary>
/// Last-50 applied wallpapers, shared by the daemon and the picker through
/// %APPDATA%\WallpaperPicker\history.json (atomic JsonStore saves).
/// All methods are thread-safe and never throw.
/// </summary>
public static class HistoryStore
{
    public const int MaxEntries = 50;

    private static readonly object Gate = new();
    private static readonly JsonStore<HistoryData> Store = new(AppPaths.HistoryFile);

    /// <summary>The wallpaper at the history cursor, or null when history is empty.</summary>
    public static string? CurrentPath
    {
        get
        {
            lock (Gate)
            {
                HistoryData data = LoadNormalized();
                return data.Index >= 0 && data.Index < data.Paths.Count ? data.Paths[data.Index] : null;
            }
        }
    }

    /// <summary>
    /// Records a newly applied wallpaper. Consecutive duplicates are ignored;
    /// applying something new after going back discards the forward branch.
    /// </summary>
    public static void Record(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string full = SafeFullPath(path);
        lock (Gate)
        {
            Store.Update(data =>
            {
                Normalize(data);
                if (data.Index >= 0
                    && data.Index < data.Paths.Count
                    && SamePath(data.Paths[data.Index], full))
                {
                    return data; // already the current entry
                }

                // Applying something new after going back replaces the forward history.
                if (data.Index >= 0 && data.Index < data.Paths.Count - 1)
                {
                    data.Paths.RemoveRange(data.Index + 1, data.Paths.Count - data.Index - 1);
                }

                if (data.Paths.Count == 0 || !SamePath(data.Paths[^1], full))
                {
                    data.Paths.Add(full);
                }

                Trim(data);
                data.Index = data.Paths.Count - 1;
                return data;
            });
        }
    }

    /// <summary>Moves the cursor one entry back and returns it, or null at the oldest entry.</summary>
    public static string? Previous()
    {
        lock (Gate)
        {
            string? previous = null;
            Store.Update(data =>
            {
                Normalize(data);
                if (data.Paths.Count == 0)
                {
                    return data;
                }

                if (data.Index < 0)
                {
                    data.Index = data.Paths.Count - 1;
                }

                if (data.Index <= 0)
                {
                    return data;
                }

                data.Index--;
                previous = data.Paths[data.Index];
                return data;
            });
            return previous;
        }
    }

    /// <summary>
    /// Per-monitor mode: records what is now on every screen so Previous can
    /// restore the whole arrangement. Same forward-branch rules as <see cref="Record"/>.
    /// </summary>
    public static void RecordSet(IReadOnlyDictionary<string, string> monitorPaths)
    {
        if (monitorPaths.Count == 0)
        {
            return;
        }

        lock (Gate)
        {
            Store.Update(data =>
            {
                Normalize(data);
                if (data.SetIndex >= 0 && data.SetIndex < data.Sets.Count - 1)
                {
                    data.Sets.RemoveRange(data.SetIndex + 1, data.Sets.Count - data.SetIndex - 1);
                }

                data.Sets.Add(new Dictionary<string, string>(monitorPaths, StringComparer.OrdinalIgnoreCase));
                if (data.Sets.Count > MaxEntries)
                {
                    data.Sets.RemoveRange(0, data.Sets.Count - MaxEntries);
                }

                data.SetIndex = data.Sets.Count - 1;
                return data;
            });
        }
    }

    /// <summary>Per-monitor mode: steps back one set and returns it, or null at the oldest set.</summary>
    public static Dictionary<string, string>? PreviousSet()
    {
        lock (Gate)
        {
            Dictionary<string, string>? previous = null;
            Store.Update(data =>
            {
                Normalize(data);
                if (data.SetIndex <= 0)
                {
                    return data;
                }

                data.SetIndex--;
                previous = data.Sets[data.SetIndex];
                return data;
            });
            return previous;
        }
    }

    /// <summary>Per-monitor mode: the set currently on screen, or null.</summary>
    public static Dictionary<string, string>? CurrentSet
    {
        get
        {
            lock (Gate)
            {
                HistoryData data = LoadNormalized();
                return data.SetIndex >= 0 && data.SetIndex < data.Sets.Count ? data.Sets[data.SetIndex] : null;
            }
        }
    }

    /// <summary>
    /// Returns distinct wallpaper paths referenced in main history (<see cref="HistoryData.Paths"/>)
    /// and per-monitor history (<see cref="HistoryData.Sets"/>) under the shared lock.
    /// </summary>
    public static List<string> GetTrackedPaths()
    {
        lock (Gate)
        {
            HistoryData data = LoadNormalized();
            var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in data.Paths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    tracked.Add(path);
                }
            }

            foreach (var set in data.Sets)
            {
                if (set is null)
                {
                    continue;
                }

                foreach (string path in set.Values)
                {
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        tracked.Add(path);
                    }
                }
            }

            return [.. tracked];
        }
    }

    /// <summary>
    /// Removes the specified paths from both main history (<see cref="HistoryData.Paths"/>)
    /// and per-monitor history (<see cref="HistoryData.Sets"/>) under the shared lock.
    /// Returns the total number of removed entries.
    /// </summary>
    public static int RemovePaths(IEnumerable<string> paths)
    {
        var removeSet = new HashSet<string>(
            paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(SafeFullPath),
            StringComparer.OrdinalIgnoreCase);
        if (removeSet.Count == 0)
        {
            return 0;
        }

        lock (Gate)
        {
            int removed = 0;
            bool saved = Store.Update(data =>
            {
                Normalize(data);

                int oldIndex = data.Index;
                var newPaths = new List<string>(data.Paths.Count);
                int newIndex = -1;
                for (int i = 0; i < data.Paths.Count; i++)
                {
                    string entry = data.Paths[i];
                    if (removeSet.Contains(SafeFullPath(entry)) || removeSet.Contains(entry))
                    {
                        removed++;
                        continue;
                    }

                    if (i <= oldIndex)
                    {
                        newIndex = newPaths.Count;
                    }

                    newPaths.Add(entry);
                }

                data.Paths = newPaths;
                data.Index = newPaths.Count == 0 ? -1 : Math.Clamp(newIndex, 0, newPaths.Count - 1);

                int oldSetIndex = data.SetIndex;
                var newSets = new List<Dictionary<string, string>>(data.Sets.Count);
                int newSetIndex = -1;
                for (int i = 0; i < data.Sets.Count; i++)
                {
                    var originalSet = data.Sets[i];
                    if (originalSet is null)
                    {
                        continue;
                    }

                    var filtered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in originalSet)
                    {
                        if (removeSet.Contains(SafeFullPath(pair.Value)) || removeSet.Contains(pair.Value))
                        {
                            removed++;
                            continue;
                        }

                        filtered[pair.Key] = pair.Value;
                    }

                    if (filtered.Count == 0)
                    {
                        continue;
                    }

                    if (i <= oldSetIndex)
                    {
                        newSetIndex = newSets.Count;
                    }

                    newSets.Add(filtered);
                }

                data.Sets = newSets;
                data.SetIndex = newSets.Count == 0 ? -1 : Math.Clamp(newSetIndex, 0, newSets.Count - 1);
                return data;
            });

            return saved ? removed : 0;
        }
    }

    private static HistoryData LoadNormalized()
    {
        HistoryData data = Store.Load();
        Normalize(data);
        return data;
    }

    private static void Normalize(HistoryData data)
    {
        data.Sets ??= [];
        if (data.Sets.Count == 0)
        {
            data.SetIndex = -1;
        }
        else if (data.SetIndex < 0 || data.SetIndex >= data.Sets.Count)
        {
            data.SetIndex = data.Sets.Count - 1;
        }

        data.Paths ??= [];
        if (data.Paths.Count == 0)
        {
            data.Index = -1;
        }
        else if (data.Index < 0 || data.Index >= data.Paths.Count)
        {
            data.Index = data.Paths.Count - 1;
        }
    }

    private static void Trim(HistoryData data)
    {
        int remove = data.Paths.Count - MaxEntries;
        if (remove <= 0)
        {
            return;
        }

        data.Paths.RemoveRange(0, remove);
        if (data.Index >= 0)
        {
            data.Index = Math.Max(-1, data.Index - remove);
        }
    }

    private static bool SamePath(string a, string b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
