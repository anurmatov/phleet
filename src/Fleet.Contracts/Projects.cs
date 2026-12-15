namespace Fleet.Contracts;

public sealed record ProjectSummary(string Name, string? Description, bool IsActive, int CurrentVersion,
    string[] Agents, string[] Repositories);
public sealed record ProjectRepo(string Name, string FullName, bool IsActive,
    long? GitHubAppId, long? GitHubInstallationId, long? GitHubRepositoryId);
public sealed record ProjectList(ProjectSummary[] Projects, ProjectRepo[] Repositories, string[] Agents);
public sealed record ProjectChange(string Action, string Name, string? Value = null);

public sealed record GitHubRepo(long Id, string FullName, string DefaultBranch, bool Private, bool Archived);
public sealed record GitHubInstallation(long Id, string Account, string AccountType, bool Suspended, GitHubRepo[] Repositories);
public sealed record GitHubConnection(long AppId, string Name, string Slug, bool Primary,
    GitHubInstallation[] Installations, string? Error = null);
public sealed record GitHubImport(long AppId, long InstallationId, long RepositoryId, string? Project = null, string? Alias = null);
public sealed record GitHubManifestStart(string Origin, string? Organization);
public sealed record GitHubManifestReturn(string Code, string State);
public sealed record GitHubManualInput(string AppId, string PrivateKeyPem, long? ReplaceAppId = null);
public sealed record IntegrationAction(string Id, string RequestedBy, string Action, string? Project, string? Repository,
    long? AppId, string Status, DateTimeOffset ExpiresAt, string Url);
public sealed record IntegrationDecision(bool Cancel, long? AppId);
