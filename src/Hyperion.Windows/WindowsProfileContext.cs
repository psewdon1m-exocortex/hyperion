using System.Text.RegularExpressions;

namespace Hyperion.Windows;

public sealed partial record WindowsProfileContext(string ProfileId, string StateDirectory, bool StartMinimized, bool LegacyLayout = false)
{
    public string MainDatabaseName => LegacyLayout ? "neptune.db" : "hyperion.db";
    internal static WindowsProfileContext FromLegacyArguments(string[] arguments)
    {
        var profile = FromArguments(arguments);
        return profile with { StateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Neptune", "profiles", profile.ProfileId), LegacyLayout = true };
    }
    public static WindowsProfileContext FromArguments(string[] arguments)
    {
        var index = Array.FindIndex(arguments, item => item == "--profile");
        var profile = index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : "default";
        if (!ProfilePattern().IsMatch(profile))
            throw new ArgumentException("Profile must contain only ASCII letters, digits, '-' or '_'.");
        profile = profile.ToLowerInvariant();
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new WindowsProfileContext(profile, Path.Combine(root, "Hyperion", "profiles", profile), arguments.Contains("--minimized", StringComparer.Ordinal));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfilePattern();
}
