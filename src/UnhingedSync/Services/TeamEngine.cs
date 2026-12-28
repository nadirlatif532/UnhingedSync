using System.Text.RegularExpressions;
using UnhingedSync.Models;

namespace UnhingedSync.Services;

public enum EngineStanding
{
    /// <summary>Same engine build as the team.</summary>
    Match,
    /// <summary>Behind the team: must update before building or installing.</summary>
    Older,
    /// <summary>Ahead of the team: may build, and publishing moves the team to this build.</summary>
    Newer
}

/// <summary>
/// Which engine build the team is on, and where this machine stands against it.
///
/// The team's build is the newest one a usable published build was made with, so nobody has
/// to edit the config on every preview or hotfix drop. engine.expectedBuildId is the floor
/// for when nothing newer has been published. Epic cannot be asked what its latest build is:
/// "newest" always means newest that a teammate has published with.
/// </summary>
public sealed record TeamEngine(string BuildId, string Version, string BuiltBy)
{
    public static TeamEngine Resolve(
        EngineConfig config, IEnumerable<BuildRecord> records, string association, EngineInfo local)
    {
        // A source build's association is a GUID, which says nothing about the version.
        var minor = Minor(Regex.IsMatch(association ?? "", @"^\d+\.\d+$") ? association! : local.Version);
        var team = new TeamEngine(config.ExpectedBuildId, "", "");

        // Only builds still on offer count. Failed ones never set the bar, and deleting a
        // build published by mistake lowers it again.
        foreach (var r in records)
        {
            if (r.IsFetchable && Minor(r.EngineVersion) == minor && Number(r.EngineBuildId) > Number(team.BuildId))
                team = new TeamEngine(r.EngineBuildId, r.EngineVersion, r.BuiltBy);
        }
        return team;
    }

    public EngineStanding Compare(EngineConfig config, EngineInfo local)
    {
        if (!config.EnforceBuildIdMatch || BuildId.Length == 0 || BuildId == local.BuildId)
            return EngineStanding.Match;

        // As numbers: a source build's "9391" is older than "61469031", not newer.
        return Number(local.BuildId) > Number(BuildId) ? EngineStanding.Newer : EngineStanding.Older;
    }

    public string UpdatePrompt(EngineInfo local)
    {
        var target = Version.Length > 0 ? $"UE {Version}, BuildId {BuildId}" : $"BuildId {BuildId}";
        var source = BuiltBy.Length > 0 ? $" (published by {BuiltBy})" : "";
        return $"Update Unreal Engine to the latest {Minor(local.Version)} release.\n\n" +
               $"The team is on {target}{source}. This machine has UE {local.Version}, " +
               $"BuildId {local.BuildId}.\n\n" +
               "Update it in the Epic Games Launcher, then press Refresh.";
    }

    private static string Minor(string version) => string.Join('.', version.Split('.').Take(2));

    private static long Number(string buildId) => long.TryParse(buildId, out var n) ? n : 0;
}
