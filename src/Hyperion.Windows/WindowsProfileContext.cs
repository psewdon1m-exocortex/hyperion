using System.Text.RegularExpressions;

namespace Hyperion.Windows;

public sealed partial record WindowsProfileContext(string ProfileId, string StateDirectory, bool StartMinimized, bool LegacyLayout = false)
{
    public string MainDatabaseName => LegacyLayout ? "neptune.db" : "hyperion.db";
    internal static WindowsProfileContext FromLegacyArguments(string[] arguments)
    {
        var profile = FromArguments(arguments);
        return profile with { StateDirectory = Path.Combine(WindowsProfileLocation.RootAt(WindowsProfileLocation.LocalDataRoot(),"Neptune"), "profiles", profile.ProfileId), LegacyLayout = true };
    }
    public static WindowsProfileContext FromArguments(string[] arguments)
    {
        var index = Array.FindIndex(arguments, item => item == "--profile");
        var profile = index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : "default";
        profile = NormalizeProfileId(profile);
        var root = WindowsProfileLocation.LocalDataRoot();
        return new WindowsProfileContext(profile, Path.Combine(WindowsProfileLocation.RootAt(root,"Hyperion"), "profiles", profile), arguments.Contains("--minimized", StringComparer.Ordinal));
    }
    internal static string NormalizeProfileId(string profile)
    {if(!ProfilePattern().IsMatch(profile))throw new ArgumentException("Profile must contain only ASCII letters, digits, '-' or '_'.");return profile.ToLowerInvariant();}

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfilePattern();
}
