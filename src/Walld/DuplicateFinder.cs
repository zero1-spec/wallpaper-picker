using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using WallpaperSuite.Core;

namespace Walld;

/// <summary>
/// Finds duplicate wallpaper images across configured folders and lists
/// missing/broken library entries. Scanning and hashing run on a background
/// thread; the UI stays responsive.
/// </summary>
internal sealed class DuplicateFinder : Form
{
    private readonly List<string> _folders;
    private readonly JsonStore<Dictionary<string, List<string>>> _collectionsStore = new(AppPaths.CollectionsFile);

    private readonly ListView _list;
    private readonly Button _recycleBtn;
    private readonly Button _removeBtn;
    private readonly Button _closeBtn;
    private readonly ProgressBar _progress;
    private readonly Label _status;

    private List<ListViewItem> _allItems = new();
    private List<string> _missingEntries = new();

    public DuplicateFinder(List<string> folders)
    {
        _folders = folders;

        Text = "Find Duplicate Wallpapers";
        Size = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        MaximizeBox = false;

        // Window icon from the embedded ApplicationIcon in the exe.
        try
        {
            var exeLocation = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exeLocation))
            {
                Icon = Icon.ExtractAssociatedIcon(exeLocation);
            }
        }
        catch { }

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable
        };
        _list.Columns.Add("Type", 90, HorizontalAlignment.Left);
        _list.Columns.Add("Path", -2, HorizontalAlignment.Left);
        _list.Columns.Add("Size", 80, HorizontalAlignment.Right);
        _list.Columns.Add("Hash", 64, HorizontalAlignment.Left);

        _progress = new ProgressBar { Dock = DockStyle.Bottom, Height = 18, Visible = false };

        _status = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 20,
            TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
            Text = "Scanning..."
        };

        _recycleBtn = new Button { Text = "Send Checked to Recycle Bin", Dock = DockStyle.Bottom, Height = 30, Enabled = false };
        _removeBtn = new Button { Text = "Remove Checked Missing Entries", Dock = DockStyle.Bottom, Height = 30, Enabled = false };
        _closeBtn = new Button { Text = "Close", Dock = DockStyle.Bottom, Height = 30 };

        _recycleBtn.Click += OnRecycle;
        _removeBtn.Click += OnRemoveFromLibrary;
        _closeBtn.Click += (_, _) => Close();
        _list.ItemCheck += OnItemCheck;

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 110, Padding = new Padding(8) };
        bottom.Controls.Add(_closeBtn);
        bottom.Controls.Add(_removeBtn);
        bottom.Controls.Add(_recycleBtn);
        bottom.Controls.Add(_progress);
        bottom.Controls.Add(_status);

        Controls.Add(_list);
        Controls.Add(bottom);

        Load += async (_, _) => await ScanAndFindDuplicatesAsync();
    }

    private void OnItemCheck(object? sender, ItemCheckEventArgs e)
    {
        if (e.Index >= 0 && e.Index < _list.Items.Count && _list.Items[e.Index].Tag is not string)
        {
            // Separator rows must never be checkable.
            e.NewValue = CheckState.Unchecked;
        }

        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(UpdateButtonStates);
        }
    }

    private sealed record DuplicateGroup(string Hash, long Size, List<WallpaperFile> Files);

    private async Task ScanAndFindDuplicatesAsync()
    {
        try
        {
            _progress.Visible = true;
            _progress.Style = ProgressBarStyle.Marquee;

            // Run filesystem scanning, hashing, and missing-entry checks off the UI thread.
            var (dupGroups, missingEntries) = await Task.Run(() =>
            {
                // 1. Scan all folders and deduplicate overlapping canonical file paths.
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var allFiles = new List<WallpaperFile>();
                foreach (string folder in _folders)
                {
                    if (string.IsNullOrWhiteSpace(folder))
                    {
                        continue;
                    }

                    foreach (WallpaperFile file in WallpaperLibrary.Scan(folder))
                    {
                        string canonical;
                        try
                        {
                            canonical = Path.GetFullPath(file.Path);
                        }
                        catch
                        {
                            canonical = file.Path;
                        }

                        if (seenPaths.Add(canonical))
                        {
                            allFiles.Add(file);
                        }
                    }
                }

                // 2. Group by size (skip zero-length).
                var bySize = allFiles
                    .Where(f => f.Size > 0)
                    .GroupBy(f => f.Size)
                    .Where(g => g.Count() > 1)
                    .ToList();

                // 3. Hash candidates and group by hash (preserving hash for UI display).
                var groups = new List<DuplicateGroup>();
                foreach (var sizeGroup in bySize)
                {
                    var byHash = new Dictionary<string, List<WallpaperFile>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in sizeGroup)
                    {
                        string hash;
                        try
                        {
                            hash = ComputeSha256(file.Path);
                        }
                        catch (Exception ex)
                        {
                            SimpleLogger.Warn($"Duplicate finder skipped unreadable file '{file.Path}': {ex.Message}");
                            continue;
                        }

                        if (!byHash.TryGetValue(hash, out var list))
                        {
                            list = [];
                            byHash[hash] = list;
                        }
                        list.Add(file);
                    }

                    foreach (var kvp in byHash)
                    {
                        if (kvp.Value.Count > 1)
                        {
                            groups.Add(new DuplicateGroup(kvp.Key, kvp.Value[0].Size, kvp.Value));
                        }
                    }
                }

                // 4. Find missing entries in collections and history (including per-monitor Sets).
                var missing = new List<string>();
                var collections = _collectionsStore.Load() ?? new Dictionary<string, List<string>>();
                foreach (var kvp in collections)
                {
                    foreach (string path in kvp.Value ?? [])
                    {
                        try { if (!File.Exists(path)) missing.Add(path); } catch { missing.Add(path); }
                    }
                }

                try
                {
                    foreach (string path in HistoryStore.GetTrackedPaths())
                    {
                        try { if (!File.Exists(path)) missing.Add(path); } catch { missing.Add(path); }
                    }
                }
                catch { }

                var distinctMissing = missing.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return (groups, distinctMissing);
            });

            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            _missingEntries = missingEntries;

            // 5. Populate UI on the UI thread (no disk I/O or hashing here).
            _list.BeginUpdate();
            try
            {
                _progress.Visible = false;
                _status.Text = $"Found {dupGroups.Count} duplicate group(s) and {_missingEntries.Count} missing entr(y/ies).";

                foreach (var group in dupGroups)
                {
                    for (int i = 0; i < group.Files.Count; i++)
                    {
                        var file = group.Files[i];
                        var item = new ListViewItem(new[] { "Duplicate", file.Path, FormatSize(group.Size), group.Hash })
                        {
                            Tag = file.Path,
                            // Keep index 0 (the first copy) unchecked by default to prevent deleting all copies.
                            Checked = i > 0,
                        };
                        _list.Items.Add(item);
                        _allItems.Add(item);
                    }

                    // Separator row (Tag is intentionally null; handled safely everywhere).
                    _list.Items.Add(new ListViewItem(new[] { "", "", "", "" }));
                }

                foreach (string path in _missingEntries)
                {
                    var item = new ListViewItem(new[] { "Missing", path, "-", "-" })
                    {
                        Tag = path,
                        Checked = true
                    };
                    _list.Items.Add(item);
                    _allItems.Add(item);
                }
            }
            finally
            {
                _list.EndUpdate();
            }

            UpdateButtonStates();
        }
        catch (Exception ex)
        {
            SimpleLogger.Error("Duplicate finder scan failed", ex);
            if (!IsDisposed && IsHandleCreated)
            {
                _progress.Visible = false;
                _status.Text = "Scan failed: " + ex.Message;
            }
        }
    }

    private static string ComputeSha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string FormatSize(long bytes)
    {
        string[] su = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int i = 0;
        while (val >= 1024 && i < su.Length - 1)
        {
            val /= 1024;
            i++;
        }
        return $"{val:0.##} {su[i]}";
    }

    private void UpdateButtonStates()
    {
        int dupChecked = 0;
        int missingChecked = 0;
        foreach (ListViewItem item in _list.Items)
        {
            if (item.Tag is not string path)
            {
                continue;
            }

            if (!item.Checked)
            {
                continue;
            }

            if (item.Text == "Duplicate")
            {
                dupChecked++;
            }
            else if (item.Text == "Missing")
            {
                missingChecked++;
            }
        }

        _recycleBtn.Enabled = dupChecked > 0;
        _removeBtn.Enabled = missingChecked > 0;
    }

    private void OnRecycle(object? sender, EventArgs e)
    {
        var allDupPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toRecycleSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groupItems = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (ListViewItem item in _list.Items)
        {
            if (item.Tag is not string path)
            {
                continue;
            }

            if (item.Text != "Duplicate")
            {
                continue;
            }

            allDupPaths.Add(path);
            if (item.Checked)
            {
                toRecycleSet.Add(path);
            }

            if (item.SubItems.Count > 3)
            {
                string hash = item.SubItems[3].Text;
                if (!groupItems.TryGetValue(hash, out var list))
                {
                    list = [];
                    groupItems[hash] = list;
                }
                list.Add(path);
            }
        }

        var toRecycle = toRecycleSet.ToList();
        if (toRecycle.Count == 0)
        {
            return;
        }

        int keepCount = Math.Max(0, allDupPaths.Count - toRecycle.Count);

        // Warn if the user manually checked every copy of any duplicate hash group.
        int allDeletedGroups = groupItems.Values
            .Count(paths => paths.Count > 0 && paths.All(p => toRecycleSet.Contains(p)));

        string warning = allDeletedGroups > 0
            ? $"WARNING: All copies are checked in {allDeletedGroups} duplicate group(s).\n\n"
            : string.Empty;

        var result = MessageBox.Show(
            this,
            $"{warning}Keep {keepCount} duplicate file(s) and send {toRecycle.Count} file(s) to the Recycle Bin?\n\nThis cannot be undone easily.",
            "WallpaperSuite",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);

        if (result != DialogResult.Yes)
        {
            return;
        }

        // Build multi-string: path1\0path2\0\0
        var sb = new StringBuilder();
        foreach (string path in toRecycle)
        {
            sb.Append(path);
            sb.Append('\0');
        }
        sb.Append('\0');

        var op = new SHFILEOPSTRUCT
        {
            hwnd = Handle,
            wFunc = FO_DELETE,
            pFrom = Marshal.StringToHGlobalAuto(sb.ToString()),
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT,
        };

        try
        {
            int rc = SHFileOperation(ref op);
            if (rc != 0 || op.fAnyOperationsAborted)
            {
                string detail = op.fAnyOperationsAborted
                    ? "The Recycle Bin operation was cancelled."
                    : $"SHFileOperation failed with error code {rc}.";
                SimpleLogger.Warn($"DuplicateFinder recycle incomplete: {detail}");
                MessageBox.Show(this, detail, "WallpaperSuite", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // Only remove items that were actually recycled (no longer exist on disk).
            var recycled = new HashSet<string>(
                toRecycle.Where(path =>
                {
                    try
                    {
                        return !File.Exists(path);
                    }
                    catch
                    {
                        return false;
                    }
                }),
                StringComparer.OrdinalIgnoreCase);

            if (recycled.Count > 0)
            {
                _list.BeginUpdate();
                try
                {
                    for (int i = _list.Items.Count - 1; i >= 0; i--)
                    {
                        ListViewItem item = _list.Items[i];
                        if (item.Tag is not string path)
                        {
                            continue;
                        }

                        if (recycled.Contains(path))
                        {
                            _list.Items.RemoveAt(i);
                        }
                    }

                    RemoveDanglingSeparators();
                }
                finally
                {
                    _list.EndUpdate();
                }

                _allItems.RemoveAll(a => a.Tag is string path && recycled.Contains(path));
                SimpleLogger.Info($"Recycled {recycled.Count} of {toRecycle.Count} duplicate file(s)");
            }

            UpdateButtonStates();
        }
        catch (Exception ex)
        {
            SimpleLogger.Error("Failed to recycle files", ex);
            MessageBox.Show(this, "Failed to send files to Recycle Bin: " + ex.Message, "WallpaperSuite", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (op.pFrom != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(op.pFrom);
            }
        }
    }

    private void OnRemoveFromLibrary(object? sender, EventArgs e)
    {
        var removeList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ListViewItem item in _list.Items)
        {
            if (item.Tag is not string path)
            {
                continue;
            }

            if (item.Checked && item.Text == "Missing")
            {
                removeList.Add(path);
            }
        }

        var toRemove = removeList.ToList();

        if (toRemove.Count == 0)
        {
            return;
        }

        var result = MessageBox.Show(
            this,
            $"Remove {toRemove.Count} missing entr(y/ies) from collections and history?\n\nThe files themselves are NOT deleted.",
            "WallpaperSuite",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);

        if (result != DialogResult.Yes)
        {
            return;
        }

        try
        {
            var removeSet = new HashSet<string>(toRemove, StringComparer.OrdinalIgnoreCase);

            // Atomically update collections under JsonStore's cross-process mutex.
            bool changed = false;
            _collectionsStore.Update(collections =>
            {
                collections ??= new Dictionary<string, List<string>>();
                foreach (var kvp in collections.ToList())
                {
                    var original = kvp.Value ?? [];
                    var filtered = original.Where(p => !removeSet.Contains(p)).ToList();
                    if (filtered.Count != original.Count)
                    {
                        if (filtered.Count == 0)
                            collections.Remove(kvp.Key);
                        else
                            collections[kvp.Key] = filtered;
                        changed = true;
                    }
                }
                return collections;
            });

            // Use HistoryStore's locked RemovePaths so both Paths and per-monitor Sets are pruned safely.
            int histRemoved = HistoryStore.RemovePaths(toRemove);

            if (changed || histRemoved > 0)
            {
                SimpleLogger.Info($"Removed {toRemove.Count} missing entr(y/ies) from library (history entries removed: {histRemoved})");
            }
        }
        catch (Exception ex)
        {
            SimpleLogger.Error("Failed to remove missing entries", ex);
            MessageBox.Show(this, "Failed to remove entries: " + ex.Message, "WallpaperSuite", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // Remove missing items from the list safely (ignoring separator rows with null Tag).
        var removedSet = new HashSet<string>(toRemove, StringComparer.OrdinalIgnoreCase);
        _list.BeginUpdate();
        try
        {
            for (int i = _list.Items.Count - 1; i >= 0; i--)
            {
                ListViewItem item = _list.Items[i];
                if (item.Tag is not string path)
                {
                    continue;
                }

                if (removedSet.Contains(path))
                {
                    _list.Items.RemoveAt(i);
                }
            }

            RemoveDanglingSeparators();
        }
        finally
        {
            _list.EndUpdate();
        }

        _allItems.RemoveAll(a => a.Tag is string path && removedSet.Contains(path));
        _missingEntries.RemoveAll(m => removedSet.Contains(m));
        UpdateButtonStates();
    }

    private void RemoveDanglingSeparators()
    {
        for (int i = _list.Items.Count - 1; i >= 0; i--)
        {
            bool isSeparator = _list.Items[i].Tag is not string;
            if (!isSeparator)
            {
                continue;
            }

            bool atStart = i == 0;
            bool atEnd = i == _list.Items.Count - 1;
            bool prevIsSeparator = i > 0 && _list.Items[i - 1].Tag is not string;
            if (atStart || atEnd || prevIsSeparator)
            {
                _list.Items.RemoveAt(i);
            }
        }
    }

    // ---- Win32: SHFileOperation for Recycle Bin ----
    private const int FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
}
