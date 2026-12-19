using System.Text.RegularExpressions;

namespace Fleet.Shared;

/// <summary>
/// Named provider credential profiles (#817): a second subscription login per provider, stored as
/// <c>${FLEET_BASE_DIR}/provider-profiles/&lt;provider&gt;/&lt;profile&gt;.json</c> beside the default
/// <c>.&lt;provider&gt;-credentials.json</c>. An agent with no profile uses the default credential.
/// </summary>
public static partial class CredentialProfiles
{
    /// <summary>The directory under <c>FLEET_BASE_DIR</c> that holds every named profile.</summary>
    public const string DirectoryName = "provider-profiles";

    /// <summary>Where the temporal bridge mounts <see cref="DirectoryName"/>.</summary>
    public const string BridgeDirectory = "/root/.provider-profiles";

    /// <summary>
    /// The image label an agent image carries when it understands profiles. A profiled agent is never
    /// provisioned on an image without it: an older image binds <c>fleet.relay</c> and would apply
    /// default-credential broadcasts over the profile's credential.
    /// </summary>
    public const string ImageLabel = "io.phleet.credential-profiles";

    /// <summary>
    /// The name a refresh request uses for the default credential. Reserved, so it is never a profile.
    /// </summary>
    public const string Default = "default";

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { Default, "global", "none", "host" };

    /// <summary>A lowercase slug that is not reserved.</summary>
    public static bool IsValid(string? profile) =>
        profile is not null && Slug().IsMatch(profile) && !Reserved.Contains(profile);

    /// <summary><c>&lt;profile&gt;.json</c>.</summary>
    public static string FileName(string profile) => profile + ".json";

    /// <summary><c>&lt;root&gt;/&lt;provider&gt;/&lt;profile&gt;.json</c>, for a valid profile and a known provider.</summary>
    public static string PathUnder(string root, string provider, string profile)
    {
        if (!IsValid(profile)) throw new ArgumentException("Invalid credential profile.", nameof(profile));
        if (!AgentProviders.All.Contains(provider, StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(provider));
        return Path.Combine(root, provider, FileName(profile));
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")]
    private static partial Regex Slug();
}
