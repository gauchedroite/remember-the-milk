using System.Text.Json;
using System.Text.Json.Serialization;

namespace RememberTheMilk;

public class TaskRepository
{
    // Data lives in %LOCALAPPDATA%, not next to the exe: publish/deploy folders get wiped.
    private static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GaucheDroite", "RememberTheMilk", "tasks.json");
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly List<ScheduledTask> _tasks = new();
    private readonly object _lock = new();

    public TaskRepository()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);

        // A corrupt tasks.json must not stop the app: fall back to the .bak copy, else start empty.
        var loaded = TryLoad(FileName);
        if (loaded is null)
        {
            loaded = TryLoad(FileName + ".bak");
            if (loaded is not null)
                Log.Info($"tasks.json is corrupt; loaded {FileName}.bak instead.");
        }
        _tasks = loaded ?? [];
    }

    internal static List<ScheduledTask>? TryLoad(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<ScheduledTask>>(File.ReadAllText(path), JsonOpts);
        }
        catch (Exception ex) // invalid JSON or unreadable file
        {
            Log.Info($"Could not load {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    // Copy the last good version first: even a bad write or an accidental delete leaves it recoverable.
    // Write to a temp file and move: a crash mid-write must not destroy the task list.
    private void Persist()
    {
        if (File.Exists(FileName))
        {
            File.Copy(FileName, FileName + ".bak", overwrite: true);
        }

        var tmp = FileName + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_tasks, JsonOpts));
        File.Move(tmp, FileName, overwrite: true);
    }

    public void Add(ScheduledTask task)
    {
        lock (_lock) { _tasks.Add(task); Persist(); }
    }

    public List<ScheduledTask> GetAll()
    {
        lock (_lock) { return _tasks.ToList(); }
    }

    public ScheduledTask? GetById(Guid id)
    {
        lock (_lock) { return _tasks.FirstOrDefault(t => t.Id == id); }
    }

    // Replaces the editable fields of the stored task; the id and RawQuery stay as they were.
    public bool Update(ScheduledTask updated)
    {
        lock (_lock)
        {
            var stored = _tasks.FirstOrDefault(t => t.Id == updated.Id);
            if (stored is null) return false;
            var wasPaused = stored.IsPaused;
            stored.Description = updated.Description;
            stored.ScheduleType = updated.ScheduleType;
            stored.Weekdays = updated.Weekdays;
            stored.NextOccurrence = updated.NextOccurrence;
            stored.IsMuted = updated.IsMuted;
            stored.IsPaused = updated.IsPaused;
            stored.NtfyTitle = updated.NtfyTitle;

            if (wasPaused && !stored.IsPaused && !PrepareForResume(stored, DateTime.Now))
                _tasks.Remove(stored);

            Persist();
            return true;
        }
    }

    public bool RemoveById(Guid id)
    {
        lock (_lock)
        {
            if (_tasks.RemoveAll(t => t.Id == id) == 0) return false;
            Persist();
            return true;
        }
    }

    public List<ScheduledTask> GetDue(DateTime now)
    {
        lock (_lock)
        {
            // Paused one-time reminders have no next date to advance; leave them until resumed.
            return _tasks.Where(t => t.NextOccurrence.HasValue && t.NextOccurrence.Value <= now &&
                (!t.IsPaused || t.ScheduleType != ScheduleType.Single)).ToList();
        }
    }

    // Move recurring tasks past missed occurrences, without replaying them one by one.
    public void Advance(ScheduledTask task)
    {
        lock (_lock)
        {
            var stored = _tasks.FirstOrDefault(t => t.Id == task.Id);
            if (stored?.NextOccurrence is not { } next || next > DateTime.Now) return;
            stored.NextOccurrence = NextOccurrenceAfter(stored, DateTime.Now);
            Persist();
        }
    }

    internal static bool PrepareForResume(ScheduledTask task, DateTime now)
    {
        if (task.NextOccurrence is not { } next || next > now) return true;
        if (task.ScheduleType == ScheduleType.Single) return false;
        task.NextOccurrence = NextOccurrenceAfter(task, now);
        return true;
    }

    internal static DateTime NextOccurrenceAfter(ScheduledTask task, DateTime now)
    {
        var next = task.NextOccurrence!.Value;

        // Step the calendar date, keep the wall-clock time: tick arithmetic would drift an hour at DST changes.
        var days = task.ScheduleType switch
        {
            ScheduleType.Daily => 1,
            ScheduleType.Weekly => 7,
            ScheduleType.Monthly => 30,
            _ => throw new InvalidOperationException("Only recurring reminders can be advanced.")
        };
        var timeOfDay = new TimeOnly(next.TimeOfDay.Ticks);
        var weekdays = task.ScheduleType == ScheduleType.Weekly ? task.Weekdays : null;
        // A weekday list can never be reached by stepping a whole week: walk day by day instead.
        var step = weekdays is { Count: > 0 } ? 1 : days;
        do next = DateOnly.FromDateTime(next).AddDays(step).ToDateTime(timeOfDay);
        while (next <= now || weekdays is { Count: > 0 } && !weekdays.Contains(next.DayOfWeek));

        return next;
    }
}