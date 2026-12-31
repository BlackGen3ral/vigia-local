using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Vigia;

// People per hour of each day, kept only on this computer. No photos and nothing that identifies anyone.
internal sealed class ArrivalHistory
{
    private const int DaysKept = 400;
    private static string FilePath => Path.Combine(LocalSettings.DirectoryPath, "movimento.json");
    private readonly SortedDictionary<DateOnly, int[]> days = [];

    public event Action? Changed;
    public DateOnly? First => days.Count == 0 ? null : days.Keys.First();

    public ArrivalHistory()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            foreach (var (day, hours) in JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllBytes(FilePath)) ?? [])
                if (hours is { Length: 24 } && DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    days[date] = hours;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public int[] Hours(DateOnly day) => days.TryGetValue(day, out var hours) ? hours : new int[24];

    // The whole day at once, so repeating it never counts anyone twice.
    public void Put(DateOnly day, int[] hours)
    {
        if (Hours(day).SequenceEqual(hours)) return;
        days[day] = hours;
        while (days.Count > DaysKept) days.Remove(days.Keys.First());
        try
        {
            Directory.CreateDirectory(LocalSettings.DirectoryPath);
            File.WriteAllBytes(FilePath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(
                days.ToDictionary(item => item.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), item => item.Value)));
            File.Move(FilePath + ".tmp", FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Changed?.Invoke();
    }
}
