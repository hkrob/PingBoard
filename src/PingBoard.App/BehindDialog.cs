using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PingBoard.App.ViewModels;
using PingBoard.Core;

namespace PingBoard.App;

/// <summary>
/// Puts one or many targets behind another. The target dialog has the same choice for one; this
/// exists because a router usually has a whole board behind it.
/// </summary>
public static class BehindDialog
{
    private const string Nothing = "none";

    /// <summary>The choices for a set of targets: every other one that would not make a loop.</summary>
    public static void Fill(ComboBox box, MainViewModel vm, IReadOnlyCollection<string> hosts, string current)
    {
        var board = vm.Rows.Select(r => r.Target.Config).ToList();

        box.Items.Add(Nothing);
        foreach (var config in board
                     .Where(c => hosts.All(h => HostDependencies.CanSitBehind(board, h, c.Name)))
                     .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            box.Items.Add(config.Name);
        }

        var match = box.Items.OfType<string>().Skip(1)
            .FirstOrDefault(name => string.Equals(name, current, StringComparison.OrdinalIgnoreCase));
        box.SelectedItem = match ?? Nothing;
    }

    /// <summary>The name chosen, or empty for nothing.</summary>
    public static string Read(ComboBox box) => box.SelectedIndex > 0 ? (string)box.SelectedItem : "";

    /// <summary>Named, not only counted: saving this for the wrong host would silence its alerts.</summary>
    private static string Names(IReadOnlyList<TargetRow> rows)
    {
        if (rows.Count == 1) return $"{rows[0].Name} is";

        var shown = rows.Count > 4 ? 3 : rows.Count - 1;
        var last = rows.Count > 4 ? $"{rows.Count - shown} more" : rows[^1].Name;
        return $"{string.Join(", ", rows.Take(shown).Select(r => r.Name))} and {last} are";
    }

    public static async Task ShowAsync(XamlRoot root, MainViewModel vm, IReadOnlyList<TargetRow> rows)
    {
        if (rows.Count == 0) return;

        var box = new ComboBox
        {
            Header = new TextBlock { Text = $"{Names(rows)} reached through", TextWrapping = TextWrapping.Wrap, MaxWidth = 380 },
            MinWidth = 320,
        };

        // Preselected only when they all agree; otherwise it would look as if they did.
        var now = rows.Select(r => r.Target.Config.Behind).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Fill(box, vm, rows.Select(r => r.Name).ToList(), now.Count == 1 ? now[0] : "");
        if (now.Count > 1)
        {
            box.SelectedIndex = -1;
            box.PlaceholderText = "Different for each";
        }

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, "Reached through");

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(box);
        body.Children.Add(new TextBlock
        {
            Text = "If that router or switch goes down, you get one alert, for the router. The targets behind "
                + "it show BEHIND, send no alerts, and the time is not counted as their outage.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.65, MaxWidth = 380,
            HorizontalAlignment = HorizontalAlignment.Left,
        });

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = rows.Count == 1 ? $"What is “{rows[0].Name}” behind?" : $"What are these {rows.Count} targets behind?",
            Content = body,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = box.SelectedIndex >= 0,
        };
        box.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.SelectedIndex >= 0;

        if (await dialog.ShowAsync() == ContentDialogResult.Primary) vm.SetBehind(rows, Read(box));
    }
}
