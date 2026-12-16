namespace WhyLag.App;

/// <summary>
/// Groups automatic incidents with the same cause: on a line that spikes all evening, twenty entries "delay behind
/// the router" become one entry "×20", also when other causes come in between. An incident joins the group of its
/// cause when it is automatic, not kept, from the same day and at most an hour older than the group's previous
/// member. The newest incident of a group stays visible and carries the others.
/// </summary>
internal static class IncidentGrouping
{
    public static readonly TimeSpan Gap = TimeSpan.FromHours(1);

    private sealed class Group(int head, DateTime previous)
    {
        public int Head { get; } = head;
        public DateTime Previous { get; set; } = previous;
        public List<string> Members { get; } = [];
        public int Others { get; set; }
    }

    /// <param name="items">Newest first.</param>
    public static List<IncidentListItem> Apply(IReadOnlyList<IncidentListItem> items, bool enabled)
    {
        var result = items.Select(i => i with { Hidden = false, Members = [], Others = 0 }).ToList();
        if (!enabled) return result;

        var groups = new List<Group>();
        var latest = new Dictionary<string, Group>(); // the open group of each cause
        for (var n = 0; n < result.Count; n++)
        {
            var item = result[n];
            if (!item.Automatic || item.Pinned || item.Category is null) continue;
            var key = item.CauseKey.Length > 0 ? item.CauseKey : item.Headline;
            if (latest.TryGetValue(key, out var group)
                && result[group.Head].Local.Date == item.Local.Date && group.Previous - item.Local <= Gap)
            {
                result[n] = item with { Hidden = true };
                group.Members.Add(item.Id);
                group.Others += 1 + item.Repeats;
                group.Previous = item.Local;
            }
            else
            {
                latest[key] = new Group(n, item.Local);
                groups.Add(latest[key]);
            }
        }
        foreach (var group in groups.Where(g => g.Members.Count > 0))
            result[group.Head] = result[group.Head] with { Members = group.Members, Others = group.Others };
        return result;
    }
}
