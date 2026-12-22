using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PingBoard.App.ViewModels;
using PingBoard.Core;
using Windows.System;

namespace PingBoard.App;

/// <summary>
/// The board's backups, and the way back to one. Code-only, like the other small dialogs. Returns
/// the backup to restore, so that the board is replaced once nothing is open on top of it.
/// </summary>
public static class BackupsDialog
{
    public static async Task<BackupInfo?> ShowAsync(XamlRoot root, MainViewModel vm)
    {
        var note = new TextBlock
        {
            Text = $"PingBoard copies this board, its statistics and its outage log once a day and keeps the last {BoardBackup.KeepDaily} days.",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(2, 0, 0, 8),
        };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Height = 300, MinWidth = 480 };
        var info = new InfoBar { IsClosable = false, IsOpen = false, Margin = new Thickness(0, 10, 0, 0) };
        var backUp = new Button { Content = "Back up now", MinWidth = 110 };
        var folder = new Button { Content = "Open folder", MinWidth = 110 };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(backUp);
        buttons.Children.Add(folder);

        var body = new StackPanel();
        body.Children.Add(note);
        body.Children.Add(list);
        body.Children.Add(info);
        body.Children.Add(buttons);

        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Backups", Content = body,
            PrimaryButtonText = "Restore", CloseButtonText = "Close",
            IsPrimaryButtonEnabled = false,
        };

        void Say(InfoBarSeverity severity, string text) =>
            (info.Severity, info.Message, info.IsOpen) = (severity, text, true);

        void Fill()
        {
            list.Items.Clear();
            var backups = vm.Backups();
            foreach (var backup in backups) list.Items.Add(Row(backup));
            if (backups.Count == 0)
                list.Items.Add(new ListViewItem { Content = "No backups yet. The first is made a minute after PingBoard starts.", IsEnabled = false });
            folder.IsEnabled = backups.Count > 0;
        }

        // Asked in place: WinUI allows one ContentDialog at a time, so a second to confirm would throw.
        BackupInfo? armed = null;

        BackupInfo? Selected() => (list.SelectedItem as ListViewItem)?.Tag as BackupInfo;

        list.SelectionChanged += (_, _) =>
        {
            armed = null;
            info.IsOpen = false;
            dialog.PrimaryButtonText = "Restore";
            dialog.IsPrimaryButtonEnabled = Selected() is { Targets: not null };
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (Selected() is not { } backup) { args.Cancel = true; return; }
            if (armed == backup) return;

            args.Cancel = true;
            armed = backup;
            dialog.PrimaryButtonText = "Restore this one";
            Say(InfoBarSeverity.Warning,
                $"This puts back the hosts, settings, statistics and outage log of {When(backup)}. "
                + "The board as it is now is backed up first, so you can return to it.");
        };

        backUp.Click += async (_, _) =>
        {
            backUp.IsEnabled = false;
            try
            {
                await vm.BackUpNowAsync();
                Fill();
                Say(InfoBarSeverity.Success, "Backed up.");
            }
            catch (Exception ex)
            {
                Say(InfoBarSeverity.Error, $"Could not back up: {ex.Message}");
            }
            finally { backUp.IsEnabled = true; }
        };

        folder.Click += async (_, _) =>
        {
            try { await Launcher.LaunchFolderPathAsync(BoardBackup.FolderFor(vm.ConfigPath)); }
            catch (Exception ex) { CrashLog.Write(ex); }
        };

        Fill();
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? armed : null;
    }

    public static string When(BackupInfo backup) => backup.Taken.ToString("ddd d MMM yyyy HH:mm", CultureInfo.CurrentCulture);

    private static ListViewItem Row(BackupInfo backup)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(130), new GridLength(90) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });

        var kind = backup.Kind switch
        {
            BackupKind.Manual => "Made by you",
            BackupKind.BeforeRestore => "Before a restore",
            _ => "Daily",
        };
        var targets = backup.Targets switch { null => "Damaged", 1 => "1 target", { } n => $"{n} targets" };

        string[] cells = [When(backup), kind, targets];
        for (var i = 0; i < cells.Length; i++)
        {
            var text = new TextBlock { Text = cells[i], Opacity = i == 0 ? 1 : 0.75 };
            Grid.SetColumn(text, i);
            grid.Children.Add(text);
        }

        var item = new ListViewItem { Content = grid, Tag = backup, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, string.Join(", ", cells));
        return item;
    }
}
