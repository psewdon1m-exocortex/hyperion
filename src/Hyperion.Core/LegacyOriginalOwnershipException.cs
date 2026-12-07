namespace Hyperion.Core;

public sealed class LegacyOriginalOwnershipException(string message) : InvalidOperationException(message);
