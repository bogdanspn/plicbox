using System.Globalization;
using System.Text;
using System.Text.Json;
using Plicbox.Core;

namespace Plicbox.Dav;

/// <summary>
/// A task list read from a file: its name, if the file gives one, and its tasks in the file's order. Each task's
/// <see cref="TaskItem.RemoteId"/> is its id in the file, and a step's <see cref="TaskItem.ParentRemoteId"/> points at its parent's.
/// </summary>
public sealed record TaskFileList(string? Title, IReadOnlyList<TaskItem> Tasks);

/// <summary>
/// Task files. Writes iCalendar to-dos (RFC 5545 VTODO, what Thunderbird, Apple Reminders and CalDAV servers use), and reads
/// those as well as the Tasks.json of a Google Takeout export. Steps keep their parent: RELATED-TO in .ics, "parent" in Takeout.
/// </summary>
public static class TaskFiles
{
    // ───────── writing ─────────

    /// <summary>One list as an .ics file. Give parents before their steps, so apps that read top to bottom find the parent first.</summary>
    public static string Write(string listTitle, IEnumerable<TaskItem> tasks)
    {
        var sb = new StringBuilder();
        void Line(string text) => IcsFormat.AppendFolded(sb, text);

        Line("BEGIN:VCALENDAR");
        Line("VERSION:2.0");
        Line("PRODID:-//Plicbox//Plicbox//EN");
        Line("X-WR-CALNAME:" + IcsFormat.Escape(listTitle));
        var stamp = Utc(DateTimeOffset.UtcNow);
        foreach (var t in tasks)
        {
            Line("BEGIN:VTODO");
            Line("UID:" + IcsFormat.Escape(IdOf(t)));
            Line("DTSTAMP:" + stamp);
            Line("LAST-MODIFIED:" + Utc(t.Updated));
            Line("SUMMARY:" + IcsFormat.Escape(t.Title));
            if (!string.IsNullOrEmpty(t.Notes)) Line("DESCRIPTION:" + IcsFormat.Escape(t.Notes));
            if (t.Due is { } due) Line("DUE;VALUE=DATE:" + due.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            if (t.IsCompleted)
            {
                Line("STATUS:COMPLETED");
                Line("COMPLETED:" + Utc(t.CompletedAt ?? t.Updated));
                Line("PERCENT-COMPLETE:100");
            }
            else Line("STATUS:NEEDS-ACTION");
            if (t.ParentRemoteId is { } parent) Line("RELATED-TO;RELTYPE=PARENT:" + IcsFormat.Escape(parent));
            if (WebUrl(t.WebLink) is { } url) Line("URL:" + url);
            Line("END:VTODO");
        }
        Line("END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>A task not yet sent to Google has no id of its own; its steps can't point at it then, so this one is only for itself.</summary>
    private static string IdOf(TaskItem t) => t.RemoteId ?? "plicbox-" + t.Id.ToString(CultureInfo.InvariantCulture);

    private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static string? WebUrl(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? url : null;

    // ───────── reading ─────────

    /// <summary>The lists in a task file, .ics or Takeout's Tasks.json, told apart by their content. Anything it can't read is skipped.</summary>
    public static IReadOnlyList<TaskFileList> Read(string text)
    {
        var start = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return start.StartsWith('{') || start.StartsWith('[') ? ReadTakeout(start) : [ReadIcs(text)];
    }

    private static TaskFileList ReadIcs(string text)
    {
        string? title = null;
        var tasks = new List<TaskItem>();
        Dictionary<string, (Dictionary<string, string> Params, string Value)>? current = null;
        var depth = new Stack<string>();
        foreach (var raw in IcsFormat.Unfold(text))
        {
            var (name, parameters, value) = IcsFormat.Split(raw);
            if (name.Length == 0) continue;
            if (name == "BEGIN")
            {
                depth.Push(value.ToUpperInvariant());
                if (depth.Peek() == "VTODO") current = [];
                continue;
            }
            if (name == "END")
            {
                var ended = depth.Count > 0 ? depth.Pop() : "";
                if (ended == "VTODO" && current is not null)
                {
                    if (ToTask(current) is { } task) tasks.Add(task);
                    current = null;
                }
                continue;
            }
            if (depth.Count == 1 && name == "X-WR-CALNAME" && value.Length > 0) title = IcsFormat.Unescape(value);
            // The to-do's own lines only, not those of an alarm inside it; the first of each kind counts.
            if (current is not null && depth.Peek() == "VTODO") current.TryAdd(name, (parameters, value));
        }
        return new TaskFileList(title, tasks);
    }

    private static TaskItem? ToTask(Dictionary<string, (Dictionary<string, string> Params, string Value)> p)
    {
        string? Text(string name) => p.TryGetValue(name, out var v) && v.Value.Length > 0 ? IcsFormat.Unescape(v.Value) : null;
        string? Raw(string name) => p.TryGetValue(name, out var v) ? v.Value.Trim() : null;
        var status = Raw("STATUS")?.ToUpperInvariant();
        if (status == "CANCELLED") return null;
        var title = Text("SUMMARY")?.Trim();
        var notes = Text("DESCRIPTION");
        if (string.IsNullOrEmpty(title) && string.IsNullOrWhiteSpace(notes)) return null;

        var completedAt = p.TryGetValue("COMPLETED", out var c) ? Moment(c.Value) : null;
        var parent = p.TryGetValue("RELATED-TO", out var rel)
                     && (rel.Params.GetValueOrDefault("RELTYPE") is not { } type || type.Equals("PARENT", StringComparison.OrdinalIgnoreCase))
                     && rel.Value.Length > 0
            ? IcsFormat.Unescape(rel.Value) : null;
        return new TaskItem
        {
            RemoteId = Text("UID") ?? "ics-" + Guid.NewGuid().ToString("N"),
            ParentRemoteId = parent,
            Title = title ?? "",
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes,
            Due = p.TryGetValue("DUE", out var d) ? DueDate(d.Params, d.Value) : null,
            IsCompleted = status == "COMPLETED" || completedAt is not null || Raw("PERCENT-COMPLETE") == "100",
            CompletedAt = completedAt,
            WebLink = WebUrl(Text("URL")),
            Updated = (p.TryGetValue("LAST-MODIFIED", out var m) ? Moment(m.Value) : null) ?? DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// A due day. Tasks keep a date only, so a time is dropped; a UTC time is that day where you are, except midnight UTC,
    /// which is how Google writes a plain date.
    /// </summary>
    private static DateOnly? DueDate(Dictionary<string, string> parameters, string value)
    {
        value = value.Trim();
        if (value.Length < 8 || !DateOnly.TryParseExact(value[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return null;
        if (parameters.GetValueOrDefault("VALUE")?.Equals("DATE", StringComparison.OrdinalIgnoreCase) == true || !value.EndsWith('Z')
            || value.EndsWith("T000000Z", StringComparison.Ordinal))
            return day;
        return Moment(value) is { } at ? DateOnly.FromDateTime(at.LocalDateTime) : day;
    }

    /// <summary>"20270115T090000Z", or a time with no zone, taken as this computer's.</summary>
    private static DateTimeOffset? Moment(string value)
    {
        value = value.Trim();
        var utc = value.EndsWith('Z');
        if (!DateTime.TryParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        return utc ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : new DateTimeOffset(t, TimeZoneInfo.Local.GetUtcOffset(t));
    }

    /// <summary>
    /// Takeout's Tasks.json: {"kind": "tasks#taskLists", "items": [list, ...]}, each list with its tasks under "items", as Google Tasks
    /// gives them. A file holding one list, or only tasks, is read too. Deleted tasks and the done ones cleared from view are left out.
    /// </summary>
    private static IReadOnlyList<TaskFileList> ReadTakeout(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
        var root = doc.RootElement;
        var result = new List<TaskFileList>();
        IEnumerable<JsonElement> Items(JsonElement e) =>
            e.ValueKind == JsonValueKind.Array ? e.EnumerateArray()
            : e.ValueKind == JsonValueKind.Object && e.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray()
            : [];
        bool IsList(JsonElement e) =>
            e.ValueKind == JsonValueKind.Object && (Str(e, "kind") == "tasks#taskList" || (Str(e, "kind") is null && e.TryGetProperty("items", out _)));

        var top = Items(root).ToList();
        if (top.Count > 0 && top.All(IsList))
            foreach (var list in top) result.Add(new TaskFileList(Str(list, "title"), Tasks(Items(list))));
        else
            result.Add(new TaskFileList(root.ValueKind == JsonValueKind.Object ? Str(root, "title") : null, Tasks(top)));
        return result;
    }

    /// <summary>The list's tasks in Google's order (by position; steps by their position under the parent).</summary>
    private static List<TaskItem> Tasks(IEnumerable<JsonElement> items) =>
        items.Where(e => e.ValueKind == JsonValueKind.Object && !True(e, "deleted") && !True(e, "hidden"))
            .Select(GoogleTasksApi.Parse).OfType<TaskItem>()
            .Where(t => t.Title.Trim().Length > 0 || !string.IsNullOrWhiteSpace(t.Notes))
            .OrderBy(t => t.Position is null ? 1 : 0).ThenBy(t => t.Position, StringComparer.Ordinal)
            .Select(t => t with { Position = null })
            .ToList();

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool True(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
