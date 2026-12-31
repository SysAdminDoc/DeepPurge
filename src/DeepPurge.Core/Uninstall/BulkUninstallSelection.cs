using DeepPurge.Core.Models;

namespace DeepPurge.Core.Uninstall;

/// <summary>
/// Which ticked programs a bulk uninstall may act on: only the ones the
/// current search shows. A tick on a row the search hides stays as it is and
/// is counted, so the user can be told rather than surprised.
/// </summary>
public static class BulkUninstallSelection
{
    public static (List<InstalledProgram> Visible, int HiddenTicked) Split(
        IEnumerable<InstalledProgram> allPrograms,
        IEnumerable<InstalledProgram> visiblePrograms)
    {
        var visible = visiblePrograms.Where(p => p.IsSelected).ToList();
        var shown = new HashSet<InstalledProgram>(visiblePrograms, ReferenceEqualityComparer.Instance);
        var hidden = allPrograms.Count(p => p.IsSelected && !shown.Contains(p));
        return (visible, hidden);
    }

    public static string HiddenNote(int hiddenTicked)
        => hiddenTicked switch
        {
            0 => string.Empty,
            1 => " 1 ticked program hidden by the search was left alone.",
            _ => $" {hiddenTicked} ticked programs hidden by the search were left alone.",
        };
}
