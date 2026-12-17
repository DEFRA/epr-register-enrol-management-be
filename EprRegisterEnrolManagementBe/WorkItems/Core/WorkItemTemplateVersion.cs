using System.Globalization;

namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// RA-884: compares template versions (<c>"v&lt;n&gt;"</c>), so a snapshot
/// migration never takes a snapshot already past its target back to the
/// target: the type has since moved on.
/// </summary>
internal static class WorkItemTemplateVersion
{
    /// <summary>
    /// Whether <paramref name="version"/> is older than <paramref name="target"/>.
    /// An unreadable version is treated as older.
    /// </summary>
    public static bool IsBefore(string? version, string target) =>
        !(TryRead(version, out var current) && TryRead(target, out var wanted) && current >= wanted);

    /// <summary>
    /// The version a migration to <paramref name="target"/> leaves a snapshot
    /// on <paramref name="version"/> at: the target, unless it is already past it.
    /// </summary>
    public static string Migrated(string? version, string target) =>
        IsBefore(version, target) ? target : version!;

    private static bool TryRead(string? version, out int number)
    {
        number = 0;
        return version is { Length: > 1 }
            && (version[0] == 'v' || version[0] == 'V')
            && int.TryParse(version.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }
}
