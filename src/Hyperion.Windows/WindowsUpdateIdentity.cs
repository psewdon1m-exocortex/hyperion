using System.Text.Json;

namespace Hyperion.Windows;

/// <summary>Explicit, signed product handoff; branding is never used as authority.</summary>
internal sealed record WindowsUpdateIdentity(string Product, string Executable, string BundleName, string BundleSchema)
{
    internal static readonly WindowsUpdateIdentity LegacyNeptune = new("neptune-windows", "Neptune.Windows.exe", "neptune-windows-bundle.json", "exocortex.neptune.windows-bundle.v1");
    internal static readonly WindowsUpdateIdentity Hyperion = new("hyperion-windows", "Hyperion.Windows.exe", "hyperion-windows-bundle.json", "exocortex.hyperion.windows-bundle.v1");
    internal static WindowsUpdateIdentity? FromTag(string tag, out string text, out Version? version)
    {
        WindowsUpdateIdentity? identity = tag.StartsWith("neptune-v", StringComparison.Ordinal) ? LegacyNeptune
            : tag.StartsWith("hyperion-v", StringComparison.Ordinal) ? Hyperion : null;
        text = identity is null ? "" : tag[(identity == LegacyNeptune ? "neptune-v".Length : "hyperion-v".Length)..];
        version = null;
        if (identity is null || !Version.TryParse(text, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0
            || parsed.ToString(3) != text || identity == Hyperion && parsed < new Version(0, 3, 0)) return null;
        version = parsed;
        return identity;
    }

    internal void ValidateBundle(JsonElement root, string version, Version current)
    {
        if (root.GetProperty("schema").GetString() != BundleSchema || root.GetProperty("product").GetString() != Product
            || root.GetProperty("runtime").GetString() != "win-x64" || root.GetProperty("version").GetString() != version)
            throw new InvalidDataException("Windows bundle product/tag identity mismatch.");
        if (this != Hyperion) return;
        if (!root.TryGetProperty("transition", out var transition)
            || transition.GetProperty("schema").GetString() != "exocortex.neptune-hyperion.transition.v1"
            || transition.GetProperty("from_product").GetString() != LegacyNeptune.Product
            || transition.GetProperty("minimum_neptune_version").GetString() != "0.2.5" || current < new Version(0, 2, 5)
            || transition.GetProperty("executable").GetString() != Executable
            || transition.GetProperty("health").GetString() != "legacy-profiles-readonly-v1"
            || transition.GetProperty("profile_layout").GetString() != "neptune-v1"
            || transition.GetProperty("target_layout").GetString() != "retain-install-directory")
            throw new InvalidDataException("The signed Hyperion handoff requires the qualified Neptune 0.2.5 bridge and read-only legacy-profile health.");
    }

    internal static void RequirePair(string product, string executable)
    {
        if (product == LegacyNeptune.Product && executable == LegacyNeptune.Executable || product == Hyperion.Product && executable == Hyperion.Executable) return;
        throw new InvalidDataException("Unknown update product/executable pair.");
    }

    internal static bool MatchesArtifactUri(Uri actual, string declared, string tag, string artifact)
    {
        if (actual.AbsoluteUri == declared) return true;
        if (!Uri.TryCreate(declared, UriKind.Absolute, out var signed)) return false;
        static bool Github(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.Host == "github.com" && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
        if (!Github(actual) || !Github(signed)) return false;
        var suffix = "/releases/download/" + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(artifact);
        if (!actual.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal) || !signed.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)) return false;
        static string? Owner(Uri uri, string suffix)
        {
            var scope = uri.AbsolutePath[..^suffix.Length].Split('/');
            if (scope.Length != 3 || scope[0].Length != 0 || scope[1].Length is < 1 or > 39
                || !scope[1].All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
                || !(scope[2].Equals("neptune", StringComparison.OrdinalIgnoreCase) || scope[2].Equals("hyperion", StringComparison.OrdinalIgnoreCase))) return null;
            return scope[1];
        }
        var actualOwner = Owner(actual, suffix); var signedOwner = Owner(signed, suffix);
        // GitHub rewrites old release asset URLs when the repository is renamed.
        // Old signed manifests remain immutable: allow only this same-owner,
        // exact-tag/exact-filename alias. Signature and payload SHA stay mandatory.
        return actualOwner is not null && signedOwner is not null && actualOwner.Equals(signedOwner, StringComparison.OrdinalIgnoreCase);
    }
}
