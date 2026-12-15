using System.ComponentModel;
using Groovelight.Core.Library;
using Groovelight.Model;
using Groovelight.Support;
using Groovelight.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Groovelight.Dialogs;

/// <summary>
/// Settings, Backup (the Mac's BackupSettingsView): the library backup, automatic backups (to a NAS or another disk, at
/// night, also while Groovelight is closed), the NAS login, and the music backup with its restore.
/// </summary>
internal static class BackupSettings
{
    private static AppModel Model => AppModel.Current;

    public static FrameworkElement Build(SettingsPage page)
    {
        var backup = Model.Backup;
        var preferences = Model.Preferences;
        var panel = Ui.Column(4);

        // The parts that follow the backup as it runs (rebuilt on each change; the rest keeps what is being typed).
        var library = Ui.Column(4);
        var folder = Ui.Column(4);
        var status = Ui.Column(4);
        var music = Ui.Column(4);
        void Update()
        {
            BuildLibrary(library);
            BuildFolder(folder);
            BuildStatus(status);
            BuildMusicStatus(music);
        }
        Update();
        PropertyChangedEventHandler handler = (_, _) => page.DispatcherQueue.TryEnqueue(Update);
        backup.PropertyChanged += handler;
        page.Track(new Disposer(() => backup.PropertyChanged -= handler));

        panel.Children.Add(library);
        panel.Children.Add(SettingsPage.Footer("Playlists and their covers, smart playlist rules, play counts, ratings, loved songs, metadata fixes, lyrics, artwork, credits, album and artist info, equalizer presets and settings. Your music files are not included (see Music below). Backups are folders in the Mac's format: either computer restores them."));

        panel.Children.Add(SettingsPage.Header("Automatic Backups"));
        var automatic = preferences.Bool(BackupManager.AutomaticKey, true);
        panel.Children.Add(new SettingsCard("Back up automatically", null, SettingsPage.Toggle(automatic, on =>
        {
            preferences.Set(BackupManager.AutomaticKey, on);
            backup.WriteNextBackup();
            page.Refresh();
        })));
        var keep = new NumberBox { Minimum = 1, Maximum = 30, Value = preferences.Integer(BackupManager.KeepKey, 5), SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 130 };
        keep.ValueChanged += (_, args) => { if (!double.IsNaN(args.NewValue)) preferences.Set(BackupManager.KeepKey, (long)args.NewValue); };
        var adjustable = Ui.Column(4,
            new SettingsCard("Every", null, SettingsPage.Choice(["Day", "Week"], preferences.String(BackupManager.FrequencyKey) == "daily" ? 0 : 1, index =>
            {
                preferences.Set(BackupManager.FrequencyKey, index == 0 ? "daily" : "weekly");
                backup.WriteNextBackup();
                BuildStatus(status);
            })),
            new SettingsCard("When", "A night missed (the PC off or asleep) is made up later in the day.",
                SettingsPage.Choice([$"At night, {Hour(2)} to {Hour(6)}", "Any time"], preferences.String(BackupManager.WindowKey) == "anyTime" ? 1 : 0, index =>
                {
                    preferences.Set(BackupManager.WindowKey, index == 0 ? "night" : "anyTime");
                    backup.WriteNextBackup();
                    BuildStatus(status);
                })),
            new SettingsCard("Only when this PC is plugged in", null, SettingsPage.Toggle(preferences.Bool(BackupManager.OnlyOnPowerKey), on => preferences.Set(BackupManager.OnlyOnPowerKey, on))),
            new SettingsCard("Also when Groovelight is closed", "Groovelight opens hidden at night for a backup that is due, then quits (a task in Task Scheduler). The PC has to be on and you signed in; a night it was off runs when it is on again.",
                SettingsPage.Toggle(backup.RunsWhenClosed, on => _ = backup.SetRunsWhenClosedAsync(on))),
            new SettingsCard("Keep the last backups", null, keep));
        adjustable.Opacity = automatic ? 1 : 0.5;
        adjustable.IsHitTestVisible = automatic;
        panel.Children.Add(adjustable);

        panel.Children.Add(SettingsPage.Header("Folder"));
        panel.Children.Add(folder);
        if (backup.HasChosenFolder) panel.Children.Add(Login(backup));
        panel.Children.Add(status);

        if (backup.HasChosenFolder)
        {
            panel.Children.Add(SettingsPage.Header("Music"));
            var mirrors = preferences.Bool(BackupManager.MirrorKey);
            panel.Children.Add(new SettingsCard("Back up the music library", null, SettingsPage.Toggle(mirrors, on =>
            {
                preferences.Set(BackupManager.MirrorKey, on);
                page.Refresh();
            })));
            if (mirrors)
            {
                var days = new[] { 7L, 30L, 90L, 0L };
                var kept = Array.IndexOf(days, preferences.Integer(BackupManager.KeepRemovedDaysKey, 30));
                panel.Children.Add(new SettingsCard("Keep removed songs", "Songs gone from the library are set aside in the backup's Music\\.Removed folder, then deleted after this.",
                    SettingsPage.Choice(["7 days", "30 days", "90 days", "Forever"], kept < 0 ? 1 : kept, index => preferences.Set(BackupManager.KeepRemovedDaysKey, days[index]))));
                panel.Children.Add(Folders(backup));
                panel.Children.Add(music);
            }
            panel.Children.Add(SettingsPage.Footer("Copies your library folders to the backup folder's Music folder, as they are, with each backup: only new and changed files, and renamed files are moved, not copied again. Songs you remove are set aside, never deleted at once, and a folder that is offline or lost many files is left alone. On a NAS, turn on its snapshots of the shared folder to keep older versions too."));
        }
        return panel;
    }

    private static string Hour(int hour) => DateTime.Today.AddHours(hour).ToString("t", System.Globalization.CultureInfo.CurrentCulture);

    private static void BuildLibrary(StackPanel panel)
    {
        var backup = Model.Backup;
        panel.Children.Clear();
        var buttons = Ui.Row(8, Ui.Button("Back Up…", backup.ChooseAndBackUp), Ui.Button("Restore…", backup.ChooseAndRestore));
        buttons.IsHitTestVisible = !backup.IsWorking;
        buttons.Opacity = backup.IsWorking ? 0.5 : 1;
        panel.Children.Add(new SettingsCard("Library Backup", backup.LastBackup is { } last ? $"Last backup {Format.DateTime(last)}" : "Never backed up", buttons, ""));
    }

    private static void BuildFolder(StackPanel panel)
    {
        var backup = Model.Backup;
        panel.Children.Clear();
        FrameworkElement description = backup.Status switch
        {
            BackupManager.DestinationStatus.Ready ready => Ui.Text(ready.Available is { } free ? $"{ready.Path}, {LibraryMirror.Bytes(free)} free" : ready.Path, "SecondaryText"),
            BackupManager.DestinationStatus.Checking => Ui.Row(6, new ProgressRing { IsActive = true, Width = 12, Height = 12 }, Ui.Text("Connecting…", "SecondaryText")),
            BackupManager.DestinationStatus.Unavailable unavailable => Ui.Text(unavailable.Reason, "WrappingSecondaryText").With(text => text.Foreground = Ui.Brush("SystemFillColorCriticalBrush")),
            _ => Ui.Text("Inside Groovelight's data (choose a NAS or another disk to survive losing this PC)", "WrappingSecondaryText"),
        };
        var buttons = Ui.Row(8);
        if (backup.Status is BackupManager.DestinationStatus.Ready) buttons.Children.Add(Ui.Button("Show", backup.ShowDestination));
        if (backup.Status is BackupManager.DestinationStatus.Unavailable) buttons.Children.Add(Ui.Button("Try Again", () => _ = backup.CheckDestinationAsync()));
        buttons.Children.Add(Ui.Button("Choose…", () => { backup.ChooseAutomaticFolder(); }));
        if (backup.HasChosenFolder) buttons.Children.Add(Ui.Button("Use Groovelight's Data", backup.ForgetAutomaticFolder));
        var text = Ui.Column(2, Ui.Text("Folder", "BodyText"), description);
        if (backup.ChosenFolder is { } chosen) text.Children.Add(Ui.Text(chosen, "CaptionText"));
        var row = Ui.Grid("*,auto");
        row.ColumnSpacing = 16;
        row.Children.Add(text);
        row.Children.Add(buttons.At(1).With(element => element.VerticalAlignment = VerticalAlignment.Center));
        panel.Children.Add(Card(row));
        panel.Children.Add(SettingsPage.Footer(@"A folder on a NAS (\\nas.local\Backups\Groovelight, or a mapped drive) or another disk. Data backups go in its Data folder, the music in its Music folder."));
    }

    /// <summary>The NAS login: Groovelight connects with it when the share is not connected (after a restart), with no dialog.</summary>
    private static FrameworkElement Login(BackupManager backup)
    {
        var share = new TextBox { PlaceholderText = @"\\nas.local\Backups", Text = backup.Server ?? "", MinWidth = 220 };
        var user = new TextBox { PlaceholderText = "User", Text = backup.LoginUser, MinWidth = 140 };
        var hasPassword = backup.HasLogin;
        var password = new PasswordBox { PlaceholderText = hasPassword ? "Saved" : "Password", MinWidth = 140 };
        var save = Ui.Button(hasPassword ? "Connect" : "Save", async () =>
        {
            await backup.SaveLoginAsync(share.Text, user.Text, password.Password);
            password.Password = "";
        });
        password.PasswordChanged += (_, _) => { if (save is Button button) button.Content = password.Password.Length > 0 || !hasPassword ? "Save" : "Connect"; };
        var fields = Ui.Row(8, share, user, password, save);
        if (hasPassword) fields.Children.Add(Ui.Button("Forget", () => { backup.ForgetLogin(); user.Text = ""; }));
        var column = Ui.Column(8, Ui.Text("Connect to the NAS as", "BodyText"), fields,
            Ui.Text("A user of the NAS's own, with access to this shared folder only. The password is kept in Windows Credential Manager. A share connected already (in File Explorer) is used as it is.", "CaptionText")
                .With(text => text.TextWrapping = TextWrapping.Wrap));
        return Card(column);
    }

    private static void BuildStatus(StackPanel panel)
    {
        var backup = Model.Backup;
        panel.Children.Clear();
        var lines = Ui.Column(2);
        if (backup.DataProgress is { } progress)
        {
            lines.Children.Add(Ui.Text(progress.Total > 0 ? $"Backing up the data, {progress.Done:N0} of {progress.Total:N0} files" : "Backing up the data", "BodyText"));
            lines.Children.Add(new ProgressBar { Maximum = Math.Max(1, progress.Total), Value = progress.Done, IsIndeterminate = progress.Total == 0, Margin = new Thickness(0, 4, 0, 0) });
        }
        else
        {
            var next = backup.NextBackup is { } date ? date > DateTime.Now ? Format.DateTime(date.ToUniversalTime()) : "Soon" : Model.Preferences.Bool(BackupManager.AutomaticKey) ? "Soon" : "Off";
            lines.Children.Add(Ui.Text($"Next backup: {next}", "BodyText"));
            if (backup.LastBackup is { } last) lines.Children.Add(Ui.Text($"Last backup {Format.DateTime(last)}", "SecondaryText"));
            if (backup.LastError is { } error)
                lines.Children.Add(Ui.Text($"Last try {Format.DateTime(backup.LastAttempt)} failed: {error}", "WrappingSecondaryText").With(text => text.Foreground = Ui.Brush("SystemFillColorCriticalBrush")));
        }
        var row = Ui.Grid("*,auto");
        row.ColumnSpacing = 16;
        row.Children.Add(lines);
        var now = Ui.Button("Back Up Now", () => _ = backup.BackUpAutomaticallyAsync());
        now.IsEnabled = !backup.IsWorking;
        row.Children.Add(now.At(1).With(element => element.VerticalAlignment = VerticalAlignment.Center));
        panel.Children.Add(Card(row));
    }

    private static FrameworkElement Folders(BackupManager backup)
    {
        var column = Ui.Column(6, Ui.Text("Library folders", "BodyText"));
        var roots = backup.LibraryFolders();
        foreach (var root in roots)
        {
            var box = new CheckBox { Content = root.Path, IsChecked = backup.IsMirrored(root.Path) };
            box.Click += (_, _) => backup.SetMirrored(root.Path, box.IsChecked == true);
            column.Children.Add(box);
        }
        if (roots.Count == 0) column.Children.Add(Ui.Text("Add a library folder first (Settings, Library).", "CaptionText"));
        return Card(column);
    }

    private static void BuildMusicStatus(StackPanel panel)
    {
        var backup = Model.Backup;
        panel.Children.Clear();
        if (!backup.MirrorsMusic) return;
        var lines = Ui.Column(2);
        var buttons = Ui.Row(8);
        if (backup.MirrorActivity is { } activity)
        {
            lines.Children.Add(Ui.Text(activity, "BodyText"));
            lines.Children.Add(new ProgressBar { Maximum = 1, Value = backup.MirrorFraction ?? 0, IsIndeterminate = backup.MirrorFraction is null, Margin = new Thickness(0, 4, 0, 0) });
            if (backup.Work == "backing up") buttons.Children.Add(Ui.Button("Stop", backup.StopMirror));
        }
        else if (backup.MirrorReport is { } report)
        {
            lines.Children.Add(Ui.Text($"Last music backup {Format.DateTime(report.Date)}", "BodyText"));
            lines.Children.Add(Ui.Text(report.FromBackupFolder
                ? $"{report.TotalFiles:N0} files ({LibraryMirror.Bytes(report.TotalBytes)}) in the backup folder; the next backup copies only what changed"
                : $"{report.TotalFiles:N0} files ({LibraryMirror.Bytes(report.TotalBytes)}); last time {report.Copied:N0} copied, {report.Moved:N0} moved, {report.Removed:N0} set aside", "SecondaryText"));
            foreach (var (folder, why) in report.Skipped.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                lines.Children.Add(Ui.Text($"Skipped {Path.GetFileName(folder.TrimEnd('\\', '/'))}: {why}", "SecondaryText"));
            if (report.Errors.Count > 0)
                lines.Children.Add(Ui.Text($"{report.Errors.Count} file{(report.Errors.Count == 1 ? "" : "s")} not copied: {report.Errors[0]}", "WrappingSecondaryText"));
            if (report.NeedsConfirmation.Count > 0)
            {
                var names = string.Join(", ", report.NeedsConfirmation.Select(drop => $"{Path.GetFileName(drop.Folder.TrimEnd('\\', '/'))} ({drop.Now:N0} of {drop.Before:N0} files)"));
                lines.Children.Add(Ui.Text($"Waiting for you: {names} lost many files since the last backup. Was that on purpose?", "WrappingSecondaryText")
                    .With(text => text.Foreground = Ui.Brush("SystemFillColorCautionBrush")));
                buttons.Children.Add(Ui.Button("Back Up Anyway", backup.ConfirmMirror));
            }
        }
        else
        {
            lines.Children.Add(Ui.Text("Not backed up yet", "BodyText"));
            lines.Children.Add(Ui.Text("The first copy can take hours (1 TB is about 3 hours on a wired network) and goes on over several nights if it has to.", "WrappingSecondaryText"));
        }
        if (!backup.IsWorking) buttons.Children.Add(Ui.Button("Restore…", () => _ = ShowRestoreAsync()));
        var row = Ui.Grid("*,auto");
        row.ColumnSpacing = 16;
        row.Children.Add(lines);
        row.Children.Add(buttons.At(1).With(element => element.VerticalAlignment = VerticalAlignment.Center));
        panel.Children.Add(Card(row));
    }

    private static Border Card(FrameworkElement content) => new()
    {
        Child = content, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
        Background = Ui.Brush("CardBackgroundFillColorDefaultBrush"), BorderBrush = Ui.Brush("CardStrokeColorDefaultBrush"),
    };

    // MARK: Restoring music

    /// <summary>Music from the backup: a library folder played from the NAS or copied back, and removed songs put back.</summary>
    private static async Task ShowRestoreAsync()
    {
        var backup = Model.Backup;
        var root = MainWindow.Current.RootXamlRoot;
        var dialog = new ContentDialog { XamlRoot = root, Title = "Restore Music", CloseButtonText = "Close" };
        var content = Ui.Column(10, Ui.Row(6, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, Ui.Text("Reading the backup…", "SecondaryText")));
        content.Width = 600;
        dialog.Content = new ScrollViewer { Content = content, MaxHeight = 560 };
        var shown = ContentDialogs.ShowAsync(dialog);
        var folders = await backup.MirroredFoldersAsync();
        var removed = await backup.RemovedFilesAsync();
        content.Children.Clear();

        content.Children.Add(Ui.Text("Library folders", "StrongText", 14));
        if (folders.Count == 0) content.Children.Add(Ui.Text("Nothing in the music backup yet.", "SecondaryText"));
        foreach (var folder in folders)
        {
            var row = Ui.Grid("*,auto");
            row.ColumnSpacing = 12;
            row.Children.Add(Ui.Column(1, Ui.Text(folder.Name, "StrongText", 13), Ui.Text($"{folder.Files:N0} files, {LibraryMirror.Bytes(folder.Bytes)}, from {folder.Path}", "CaptionText")));
            row.Children.Add(Ui.Row(8,
                Ui.Button("Play from NAS", async () => { dialog.Hide(); await backup.UseMirrorAsync(folder); }, tooltip: "The folder's songs point at their copy on the NAS, keeping their history"),
                Ui.Button("Copy Back…", async () => { dialog.Hide(); await backup.CopyBackAsync(folder); }, tooltip: "Copies the folder to one you choose (a new drive) and points the library at it")).At(1));
            content.Children.Add(row);
        }

        content.Children.Add(Ui.Text("Removed songs", "StrongText", 14).Margin(0, 12, 0, 0));
        // By day and album folder, newest first.
        var groups = removed.GroupBy(file => (file.Day, Folder: Path.GetDirectoryName(file.Key.Replace('/', Path.DirectorySeparatorChar)) ?? "")).ToList();
        if (groups.Count == 0) content.Children.Add(Ui.Text("None set aside.", "SecondaryText"));
        var selected = new HashSet<(string, string)>();
        var putBack = Ui.Button("Put Back", () => { });
        putBack.IsEnabled = false;
        foreach (var group in groups)
        {
            var box = new CheckBox { Content = Ui.Column(0, Ui.Text(group.Key.Folder, "BodyText"), Ui.Text($"{group.Count()} file{(group.Count() == 1 ? "" : "s")}, removed {group.Key.Day}", "CaptionText")) };
            box.Click += (_, _) =>
            {
                if (box.IsChecked == true) selected.Add(group.Key); else selected.Remove(group.Key);
                putBack.IsEnabled = selected.Count > 0;
            };
            content.Children.Add(box);
        }
        if (groups.Count > 0)
        {
            var note = Ui.Text("", "SecondaryText");
            if (putBack is Button button)
            {
                button.Click += async (_, _) =>
                {
                    button.IsEnabled = false;
                    note.Text = "Putting back…";
                    note.Text = await backup.PutBackAsync(groups.Where(group => selected.Contains(group.Key)).SelectMany(group => group).ToList());
                };
            }
            content.Children.Add(Ui.Row(10, putBack, note));
        }
        await shown;
    }
}
