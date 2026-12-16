using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace XNvoid.Core;

internal sealed class TrayStealthService
{
    private const string NotifySettingsSubKey = @"Control Panel\NotifyIconSettings";

    // Windows 11 replaces KnownFolder prefixes in NotifyIconSettings\*\ExecutablePath with GUIDs
    private static readonly (string GuidToken, string FolderPath)[] KnownFolders = BuildKnownFolders();

    private readonly string _journalPath;
    private readonly object _sync = new();
    // Map: RegistrySubKeyName -> OriginalIsPromoted (1)
    private Dictionary<string, int> _journal = new(StringComparer.OrdinalIgnoreCase);

    public TrayStealthService(string dataDirectory)
    {
        _journalPath = Path.Combine(dataDirectory, "tray-journal.json");
        RecoverCrashJournalIfAny();
    }

    private static (string, string)[] BuildKnownFolders()
    {
        var list = new List<(string, string)>();
        void Add(string guid, Environment.SpecialFolder sf)
        {
            string p = Environment.GetFolderPath(sf);
            if (!string.IsNullOrEmpty(p)) list.Add((guid, p));
        }
        Add("{6D809377-6AF0-444B-8957-A3773F02200E}", Environment.SpecialFolder.ProgramFiles);
        Add("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", Environment.SpecialFolder.ProgramFilesX86);
        Add("{F38BF404-1D43-42F2-9305-67DE0B28FC23}", Environment.SpecialFolder.Windows);
        Add("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", Environment.SpecialFolder.System);
        Add("{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}", Environment.SpecialFolder.SystemX86);
        Add("{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", Environment.SpecialFolder.LocalApplicationData);
        Add("{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}", Environment.SpecialFolder.ApplicationData);
        return list.ToArray();
    }

    public static string NormalizeNotifyExePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "";
        foreach (var (guid, folder) in KnownFolders)
        {
            if (rawPath.StartsWith(guid, StringComparison.OrdinalIgnoreCase))
            {
                return folder.TrimEnd('\\') + rawPath[guid.Length..];
            }
        }
        return rawPath;
    }

    private void RecoverCrashJournalIfAny()
    {
        lock (_sync)
        {
            if (!File.Exists(_journalPath)) return;
            try
            {
                var leftover = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(_journalPath));
                if (leftover != null && leftover.Count > 0)
                {
                    using RegistryKey? root = Registry.CurrentUser.OpenSubKey(NotifySettingsSubKey, writable: true);
                    if (root != null)
                    {
                        foreach (var (subKeyName, origVal) in leftover)
                        {
                            using RegistryKey? sub = root.OpenSubKey(subKeyName, writable: true);
                            sub?.SetValue("IsPromoted", origVal, RegistryValueKind.DWord);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                try { File.Delete(_journalPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Reconciles Windows 11 system tray promotion state against active hidden executable paths/folders.
    /// Instantly demotes active tray icons of hidden apps off the visible bottom-right taskbar (IsPromoted=0),
    /// and restores exact original IsPromoted=1 state as soon as an app is unhidden!
    /// </summary>
    public void Reconcile(IReadOnlySet<string> hiddenExePaths, IReadOnlySet<string> hiddenAppFolders)
    {
        lock (_sync)
        {
            bool journalDirty = false;
            try
            {
                using RegistryKey? root = Registry.CurrentUser.OpenSubKey(NotifySettingsSubKey, writable: true);
                if (root == null) return;

                foreach (string subName in root.GetSubKeyNames())
                {
                    using RegistryKey? sub = root.OpenSubKey(subName, writable: true);
                    if (sub == null) continue;

                    string? rawExe = sub.GetValue("ExecutablePath") as string;
                    if (string.IsNullOrWhiteSpace(rawExe)) continue;

                    string normExe = NormalizeNotifyExePath(rawExe);
                    bool shouldHide = MatchesHidden(normExe, rawExe, hiddenExePaths, hiddenAppFolders);

                    if (shouldHide)
                    {
                        object? valObj = sub.GetValue("IsPromoted");
                        int curVal = valObj is int iv ? iv : 0;
                        if (curVal != 0)
                        {
                            if (!_journal.ContainsKey(subName))
                            {
                                _journal[subName] = curVal;
                                journalDirty = true;
                            }
                            sub.SetValue("IsPromoted", 0, RegistryValueKind.DWord);
                        }
                    }
                    else if (_journal.TryGetValue(subName, out int origVal))
                    {
                        sub.SetValue("IsPromoted", origVal, RegistryValueKind.DWord);
                        _journal.Remove(subName);
                        journalDirty = true;
                    }
                }
            }
            catch { }

            if (journalDirty)
            {
                SaveJournalLocked();
            }
        }
    }

    public void RestoreAll()
    {
        lock (_sync)
        {
            if (_journal.Count == 0)
            {
                if (File.Exists(_journalPath)) try { File.Delete(_journalPath); } catch { }
                return;
            }

            try
            {
                using RegistryKey? root = Registry.CurrentUser.OpenSubKey(NotifySettingsSubKey, writable: true);
                if (root != null)
                {
                    foreach (var (subName, origVal) in _journal)
                    {
                        using RegistryKey? sub = root.OpenSubKey(subName, writable: true);
                        sub?.SetValue("IsPromoted", origVal, RegistryValueKind.DWord);
                    }
                }
            }
            catch { }

            _journal.Clear();
            if (File.Exists(_journalPath)) try { File.Delete(_journalPath); } catch { }
        }
    }

    private static bool MatchesHidden(
        string normExe,
        string rawExe,
        IReadOnlySet<string> hiddenExePaths,
        IReadOnlySet<string> hiddenAppFolders)
    {
        if (hiddenExePaths.Contains(normExe)) return true;

        foreach (string folder in hiddenAppFolders)
        {
            if (normExe.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Also match packaged VFS suffix paths in NotifyIconSettings (e.g. ...\VFS\ProgramFilesX86\Vendor\App.exe)
        string fileName = Path.GetFileName(normExe);
        if (!string.IsNullOrEmpty(fileName) && rawExe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string target in hiddenExePaths)
            {
                if (string.Equals(Path.GetFileName(target), fileName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private void SaveJournalLocked()
    {
        try
        {
            if (_journal.Count == 0)
            {
                if (File.Exists(_journalPath)) File.Delete(_journalPath);
                return;
            }
            string tmp = _journalPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_journal));
            File.Move(tmp, _journalPath, true);
        }
        catch { }
    }
}
