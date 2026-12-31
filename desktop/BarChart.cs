using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Vigia;

internal sealed record ChartBar(string Label, int Value, string Description);

internal static class BarChart
{
    public static string People(int count) => count == 1 ? "1 pessoa" : $"{count} pessoas";

    // Only the highest bar carries its number, unless there is room for all of them.
    public static void Fill(UniformGrid chart, IReadOnlyList<ChartBar> bars, bool allValues = false)
    {
        int peak = bars.Max(bar => bar.Value), best = bars.Select(bar => bar.Value).ToList().IndexOf(peak);
        chart.Children.Clear();
        chart.Columns = bars.Count;
        for (int index = 0; index < bars.Count; index++)
        {
            var (label, count, description) = bars[index];
            var column = new Grid { Background = Brushes.Transparent, ToolTip = description };
            ToolTipService.SetInitialShowDelay(column, 0);
            AutomationProperties.SetName(column, description);
            column.RowDefinitions.Add(new RowDefinition());
            column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // Star rows keep the bars in proportion at any height; the top 20 px hold the numbers.
            var plot = new Grid { Margin = new Thickness(0, 20, 0, 0) };
            plot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(peak - count, GridUnitType.Star) });
            plot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(count, GridUnitType.Star) });
            if (count > 0)
            {
                var bar = new Border { Background = (Brush)chart.FindResource("AccentSoft"), CornerRadius = new CornerRadius(4, 4, 0, 0), MaxWidth = 24,
                    Margin = new Thickness(bars.Count > 24 ? 2 : 3, 0, bars.Count > 24 ? 2 : 3, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
                Grid.SetRow(bar, 1);
                plot.Children.Add(bar);
                if (allValues || index == best)
                {
                    var value = new TextBlock { Text = count.ToString(), FontSize = 12, FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(-12, -18, -12, 0) };
                    Grid.SetRow(value, 1);
                    plot.Children.Add(value);
                }
            }
            var axis = new Border { BorderBrush = (Brush)chart.FindResource("Hairline"), BorderThickness = new Thickness(0, 1, 0, 0),
                Child = new TextBlock { Text = label, FontSize = 12, Foreground = (Brush)chart.FindResource("Muted"),
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(-12, 4, -12, 0) } };
            Grid.SetRow(axis, 1);
            column.Children.Add(plot);
            column.Children.Add(axis);
            chart.Children.Add(column);
        }
    }

    // Shop hours always show; earlier and later ones only when someone came.
    public static List<ChartBar> Hours(int[] counts, string suffix = "")
    {
        int first = Math.Min(8, counts.Any(count => count > 0) ? Array.FindIndex(counts, count => count > 0) : 8);
        int last = Math.Max(18, Array.FindLastIndex(counts, count => count > 0));
        return [.. Enumerable.Range(first, last - first + 1).Select(hour =>
            new ChartBar($"{hour}h", counts[hour], $"Das {hour}h às {hour + 1}h: {People(counts[hour])}{suffix}"))];
    }
}
