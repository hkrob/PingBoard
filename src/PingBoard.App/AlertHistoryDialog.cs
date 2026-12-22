using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PingBoard.App.Controls;
using PingBoard.App.ViewModels;
using PingBoard.Core;

namespace PingBoard.App;

/// <summary>
/// Every webhook and email alert, newest first, and what became of it.
/// <para>
/// The status bar says that alerting is in trouble; this says which alerts were affected. Without it
/// the only way to learn whether a message was sent was to go and look for it at the other end.
/// </para>
/// </summary>
public static class AlertHistoryDialog
{
    public static async Task ShowAsync(XamlRoot root, MainViewModel vm)
    {
        var summary = new TextBlock { Opacity = 0.75, Margin = new Thickness(2, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None, Height = 400, MinWidth = 660,
            ItemContainerStyle = new Style(typeof(ListViewItem))
            {
                Setters =
                {
                    new Setter(Control.PaddingProperty, new Thickness(0)),
                    new Setter(FrameworkElement.MinHeightProperty, 30d),
                    new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                    new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Top),
                },
            },
        };
        AutomationProperties.SetName(list, "Alerts");

        var retry = new Button { Content = "Try again now", MinWidth = 120 };
        var clear = new Button { Content = "Clear history", MinWidth = 120 };
        var headings = Columns(new Thickness(2, 0, 2, 2));
        foreach (var (column, text) in new[] { (0, "Happened"), (1, "Alert"), (2, "Sent by"), (3, "Result") })
            Add(headings, column, text, 0.65);

        var armed = false;
        var shown = -1;

        void Fill()
        {
            shown = vm.AlertHistoryVersion;
            var all = vm.AlertHistory();

            list.Items.Clear();
            foreach (var alert in all) list.Items.Add(Row(alert, vm.NextAlertTry(alert.Channel)));
            headings.Visibility = all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            var waiting = all.Count(a => a.State == AlertState.Waiting);
            var failed = all.Count(a => a.State == AlertState.Failed);

            summary.Text = all.Count == 0
                ? vm.AnyAlertSink
                    ? "No alerts yet. Webhook and email alerts will be listed here as they are sent."
                    : "No alerts yet. Webhook and email alerts are switched off; turn them on under Settings."
                : $"{all.Count(a => a.State == AlertState.Sent)} sent"
                    + (waiting > 0 ? $" · {waiting} waiting to be sent" : "")
                    + (failed > 0 ? $" · {failed} failed" : "");

            // Says what it will act on: with nothing waiting, "try again" alone could mean resending
            // everything.
            var recent = all.Count(a => a.State == AlertState.Failed && a.Queued > DateTimeOffset.Now - AlertOutbox.GiveUpAfter);
            retry.IsEnabled = waiting + recent > 0;
            retry.Content = waiting + recent == 0 ? "Try again now" : $"Try {waiting + recent} again now";
            clear.IsEnabled = all.Count > waiting;
        }

        void Disarm()
        {
            armed = false;
            clear.Content = "Clear history";
        }

        retry.Click += (_, _) =>
        {
            Disarm();
            vm.RetryAlerts();
            Fill();
        };

        // Confirmed on the button itself: only one ContentDialog can be open. See OutageLogDialog.
        clear.Click += (_, _) =>
        {
            if (!armed)
            {
                armed = true;
                clear.Content = "Confirm clear";
                return;
            }

            Disarm();
            vm.ClearAlertHistory();
            Fill();
        };

        Fill();

        // A retry can finish while this is open. Redrawn only when something changed, so reading
        // further down the list is not interrupted.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { if (vm.AlertHistoryVersion != shown) Fill(); };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0),
        };
        buttons.Children.Add(retry);
        buttons.Children.Add(clear);

        var body = new StackPanel();
        body.Children.Add(summary);
        body.Children.Add(headings);
        body.Children.Add(list);
        body.Children.Add(buttons);

        var dialog = new ContentDialog { XamlRoot = root, Title = "Alert history", Content = body, CloseButtonText = "Close" };

        // The default cap is narrower than the list, and cut off its last column.
        dialog.Resources["ContentDialogMaxWidth"] = 760d;

        timer.Start();
        try { await dialog.ShowAsync(); }
        finally { timer.Stop(); }
    }

    /// <summary>Shared by the headings and every row, so they line up.</summary>
    private static Grid Columns(Thickness padding)
    {
        var grid = new Grid { Padding = padding, ColumnSpacing = 8 };
        foreach (var width in new[] { new GridLength(130), new GridLength(1, GridUnitType.Star), new GridLength(80), new GridLength(140) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return grid;
    }

    /// <summary>
    /// The second line: why an alert has not arrived and what happens next. One that is only behind
    /// another in the queue has no error of its own, and looked no different from one that was sent.
    /// </summary>
    private static string Detail(AlertRecord alert, DateTimeOffset? nextTry)
    {
        if (alert.State != AlertState.Waiting) return alert.Note;

        var next = nextTry is { } at ? $"Next try at {at.ToString("T", CultureInfo.CurrentCulture)}." : "Sending…";
        return alert.Note.Length > 0 ? $"{next} Last time: {alert.Note}" : nextTry is null ? next : $"Not tried yet. {next}";
    }

    private static UIElement Row(AlertRecord alert, DateTimeOffset? nextTry)
    {
        var grid = Columns(new Thickness(2, 5, 2, 5));
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Add(grid, 0, alert.Payload.When.LocalDateTime.ToString("dd MMM HH:mm:ss", CultureInfo.CurrentCulture), 0.85, mono: true);
        Add(grid, 1, alert.Payload.Event == WeeklySummary.EventName
            ? $"Weekly summary: {alert.Payload.Status}"
            : $"{alert.Payload.Target} {What(alert.Payload.Event)}", 1.0);
        Add(grid, 2, alert.Channel == AlertChannel.Webhook ? "Webhook" : "Email", 0.85);

        var (glyph, text, brush) = alert.State switch
        {
            AlertState.Sent => ("\uE73E", alert.Attempts > 1 ? $"Sent, try {alert.Attempts}" : "Sent", "StatusOkBrush"),
            AlertState.Failed => ("\uE711", "Failed", "StatusUnreachableBrush"),
            AlertState.Cancelled => ("\uE738", "Not sent", "StatusIdleBrush"),
            _ => ("\uE823", alert.Attempts == 0 ? "Waiting" : $"Waiting, {alert.Attempts} tried", "StatusTimeoutBrush"),
        };

        var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var color = BoardPalette.Resolve(brush, Microsoft.UI.Colors.Gray);
        state.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Foreground = color });
        state.Children.Add(new TextBlock { Text = text, Foreground = color });
        Grid.SetColumn(state, 3);
        grid.Children.Add(state);

        if (Detail(alert, nextTry) is { Length: > 0 } detail)
        {
            var note = new TextBlock { Text = detail, Opacity = 0.65, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(note, 1);
            Grid.SetColumn(note, 1);
            Grid.SetColumnSpan(note, 3);
            grid.Children.Add(note);
        }

        return grid;
    }

    private static string What(string alertEvent) => alertEvent switch
    {
        "down" => "went down",
        "degraded" => "is degraded",
        "degraded_cleared" => "is back to normal",
        "cert_expiring" => "has a certificate expiring",
        _ => alertEvent,
    };

    private static void Add(Grid grid, int column, string text, double opacity, bool mono = false)
    {
        var block = new TextBlock { Text = text, Opacity = opacity, TextTrimming = TextTrimming.CharacterEllipsis };
        if (mono) block.FontFamily = new FontFamily("Consolas");
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }
}
