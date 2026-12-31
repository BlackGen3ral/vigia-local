using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Vigia;

// How busy the shop was, by day and by hour.
public partial class MainWindow
{
    private static readonly CultureInfo Portuguese = CultureInfo.GetCultureInfo("pt-BR");
    private int historyDays = 7;

    private void Week_Click(object sender, RoutedEventArgs e) => ShowHistory(7);
    private void Month_Click(object sender, RoutedEventArgs e) => ShowHistory(30);

    internal void ShowHistory(int length)
    {
        historyDays = length;
        foreach (var (button, selected) in new[] { (WeekButton, length == 7), (MonthButton, length == 30) })
        {
            button.Background = (Brush)FindResource(selected ? "Accent" : "SurfaceRaised");
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, selected ? "Selecionado" : "");
        }

        var history = Camera.History;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var days = Enumerable.Range(0, length).Select(index => today.AddDays(index - length + 1))
            .Select(day => (Day: day, Hours: history.Hours(day), Total: history.Hours(day).Sum())).ToArray();
        int total = days.Sum(item => item.Total), busyDays = days.Count(item => item.Total > 0);
        var hours = Enumerable.Range(0, 24).Select(hour => days.Sum(item => item.Hours[hour])).ToArray();

        HistoryContentCards.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryEmpty.Visibility = total > 0 ? Visibility.Collapsed : Visibility.Visible;
        HistorySince.Text = history.First is { } first && first > days[0].Day
            ? $"O histórico começou em {first.ToString("d 'de' MMMM", Portuguese)}. Os dias anteriores aparecem vazios." : "";
        HistorySince.Visibility = HistorySince.Text.Length > 0 && total > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (total == 0) return;

        var best = days.MaxBy(item => item.Total);
        int peak = Array.IndexOf(hours, hours.Max());
        HistoryTotal.Text = total.ToString();
        HistoryAverage.Text = (total / (double)busyDays).ToString("0.#", Portuguese);
        HistoryAverageHelp.Text = busyDays == 1 ? "em 1 dia com gente" : $"em {busyDays} dias com gente";
        HistoryBestDay.Text = best.Day == today ? "Hoje" : Capital(best.Day.ToString(length == 7 ? "dddd" : "ddd, d/M", Portuguese)).Replace("-feira", "").Replace(".", "");
        HistoryBestDayHelp.Text = BarChart.People(best.Total);
        HistoryBestHour.Text = $"{peak}h às {peak + 1}h";
        HistoryBestHourHelp.Text = $"{BarChart.People(hours[peak])} no período";

        BarChart.Fill(DayBars, [.. days.Select((item, index) => new ChartBar(
            length == 7 ? Capital(item.Day.ToString("ddd", Portuguese)).TrimEnd('.') : (length - 1 - index) % 5 == 0 ? item.Day.ToString("d/M", Portuguese) : "",
            item.Total, $"{Capital(item.Day.ToString("dddd, d/M", Portuguese))}: {BarChart.People(item.Total)}"))], allValues: length == 7);
        BarChart.Fill(PeriodHourBars, BarChart.Hours(hours, " no período"));
    }

    private static string Capital(string text) => char.ToUpper(text[0], Portuguese) + text[1..];
}
