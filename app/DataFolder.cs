// Per-session data folder (config.json + log.txt) and the override used to
// hand it across an auto-elevation relaunch (fork addition, 2026-12-04).
//
// The user runs G-Helper unelevated from a non-administrator daily account.
// When a feature needs administrator rights (the slate watcher's HKLM write,
// the ASUS service purge), the app relaunches itself elevated - and an
// elevated process on a split-account machine runs under the ADMIN account,
// whose %AppData% is a different profile. Without a hand-off, the elevated
// instance would silently read and write the admin's own GHelper config:
// the user's settings would appear to reset, and records written while
// elevated (such as the purge's list of disabled scheduled tasks) would land
// in a profile the user's next unelevated session never looks at.
//
// So every self-relaunch via ProcessHelper.RunAsAdmin carries the data
// folder this session actually uses as a "configdir=<path>" argument, and
// Program.Main stores it here before anything touches AppConfig or Logger
// (both resolve the folder from the current user's profile on first use).
// The elevated instance then reads AND writes the caller's config for its
// whole session. Writing into the caller's profile folder from the elevated
// process is intended and safe: files created there inherit the profile
// folder's ACLs, so the user's unelevated instance keeps full write access
// to them afterwards - no admin-locked files are left behind.
//
// The override is honoured only when it names an existing folder literally
// called "GHelper" (validated in Program.Main); anything else is ignored
// and the instance uses its own profile folder, exactly like stock.
public static class DataFolder
{
    public const string ArgPrefix = "configdir=";

    public static string? Override { get; set; }
}
