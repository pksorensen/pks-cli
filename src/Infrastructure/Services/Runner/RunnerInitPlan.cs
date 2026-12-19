using PKS.Infrastructure.Services.Models;

namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// What <c>pks github runner init</c> will change, computed from the repositories offered, the
/// existing registrations and the user's selection.
///
/// Turning a repository off sets <c>Enabled = false</c> instead of deleting it, so its labels,
/// Expo access and deploy-repos survive being switched back on. A registration whose repository
/// was not offered (not listed, not eligible, or filtered away) is never touched: absence from the
/// list is not a deselection.
/// </summary>
public sealed record RunnerInitPlan(
    IReadOnlyList<RunnerRepoCandidate> ToAdd,
    IReadOnlyList<RunnerRegistration> ToEnable,
    IReadOnlyList<RunnerRegistration> ToDisable,
    IReadOnlyList<RunnerRegistration> Unchanged)
{
    public bool HasChanges => ToAdd.Count > 0 || ToEnable.Count > 0 || ToDisable.Count > 0;

    public static RunnerInitPlan Compute(
        IEnumerable<RunnerRepoCandidate> offered,
        IEnumerable<RunnerRegistration> registrations,
        IEnumerable<string> selected)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var offeredByName = offered
            .GroupBy(c => c.FullName, comparer)
            .ToDictionary(g => g.Key, g => g.First(), comparer);
        var selectedSet = new HashSet<string>(selected, comparer);
        var regs = registrations.ToList();

        var registeredNames = new HashSet<string>(regs.Select(r => $"{r.Owner}/{r.Repository}"), comparer);

        var toAdd = selectedSet
            .Where(n => offeredByName.ContainsKey(n) && !registeredNames.Contains(n))
            .Select(n => offeredByName[n])
            .OrderBy(c => c.FullName, comparer)
            .ToList();

        var toEnable = new List<RunnerRegistration>();
        var toDisable = new List<RunnerRegistration>();
        var unchanged = new List<RunnerRegistration>();

        // Duplicate registrations for one repo (see `prune`) are switched together.
        foreach (var reg in regs)
        {
            var name = $"{reg.Owner}/{reg.Repository}";
            if (!offeredByName.ContainsKey(name)) { unchanged.Add(reg); continue; }

            var want = selectedSet.Contains(name);
            if (want && !reg.Enabled) toEnable.Add(reg);
            else if (!want && reg.Enabled) toDisable.Add(reg);
            else unchanged.Add(reg);
        }

        return new RunnerInitPlan(toAdd, toEnable, toDisable, unchanged);
    }
}
