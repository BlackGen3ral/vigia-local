using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace Vigia;

internal sealed record ArrivalItem(string Id, DateTimeOffset Time, int People, ImageSource? Photo, bool Latest = false)
{
    public string Title => People == 1 ? "1 pessoa" : $"{People} pessoas";
    public string Clock => Time.ToString("HH:mm");
    public string Spoken => $"{Title} às {Clock}";
}

// Today's arrivals. Times and counts survive a restart; photos stay in memory only.
internal sealed class ArrivalLog
{
    private const int PhotosKept = 40;
    private sealed record Entry(string Id, DateTimeOffset Time, int People);
    private static string FilePath => Path.Combine(LocalSettings.DirectoryPath, "chegadas-hoje.json");
    private DateTime day = DateTime.Today;

    public ArrivalHistory History { get; } = new();
    public ObservableCollection<ArrivalItem> Items { get; } = [];
    public int Total => Items.Sum(item => item.People);

    public ArrivalLog()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var saved = JsonSerializer.Deserialize<Entry[]>(File.ReadAllBytes(FilePath)) ?? [];
            foreach (var date in saved.GroupBy(entry => entry.Time.LocalDateTime.Date))
                History.Put(DateOnly.FromDateTime(date.Key), PerHour(date.Select(entry => (entry.Time, entry.People))));
            foreach (var entry in saved.Where(entry => entry.Time.LocalDateTime.Date == day))
                Items.Add(new ArrivalItem(entry.Id, entry.Time, entry.People, null));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public int[] Hours => PerHour(Items.Select(item => (item.Time, item.People)));

    private static int[] PerHour(IEnumerable<(DateTimeOffset Time, int People)> entries)
    {
        var hours = new int[24];
        foreach (var (time, people) in entries) hours[time.LocalDateTime.Hour] += people;
        return hours;
    }

    // Returns true when a new day cleared the list.
    public bool StartNewDay()
    {
        if (day == DateTime.Today) return false;
        day = DateTime.Today;
        Items.Clear();
        return true;
    }

    public void Record(CameraArrival arrival)
    {
        StartNewDay();
        int index = -1;
        for (int i = 0; i < Items.Count && index < 0; i++)
            if (Items[i].Id == arrival.Id) index = i;
        if (index < 0)
        {
            if (Items.Count > 0 && Items[0].Latest) Items[0] = Items[0] with { Latest = false };
            Items.Insert(0, new ArrivalItem(arrival.Id, arrival.Time, arrival.People, ArrivalNotice.DecodePhoto(arrival.Photo), Latest: true));
            if (Items.Count > PhotosKept && Items[PhotosKept].Photo is not null)
                Items[PhotosKept] = Items[PhotosKept] with { Photo = null };
        }
        else if (Items[index].People != arrival.People)
            Items[index] = Items[index] with { People = arrival.People };
        else return;
        History.Put(DateOnly.FromDateTime(day), Hours);

        try
        {
            Directory.CreateDirectory(LocalSettings.DirectoryPath);
            File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(
                Items.Select(item => new Entry(item.Id, item.Time, item.People))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
