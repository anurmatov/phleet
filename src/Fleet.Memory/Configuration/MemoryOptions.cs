namespace Fleet.Memory.Configuration;

public sealed class AclOptions
{
    public const string Section = "Acl";

    /// <summary>
    /// When true, read tools enforce project-scoped ACL. When false (default), all reads pass through.
    /// </summary>
    public bool EnableProjectScopedAcl { get; set; } = false;

    /// <summary>
    /// Projects all agents can read regardless of their allow-list. Default: empty.
    /// </summary>
    public string[] AclPublicProjects { get; set; } = [];

    /// <summary>
    /// The operator agent name that must hold a wildcard "*" row. A startup ERROR is logged if missing.
    /// </summary>
    public string AclOperatorAgent { get; set; } = "";

    /// <summary>
    /// When true, memories with no project set are readable by any agent (not just wildcard agents).
    /// Default false — non-wildcard agents are denied no-project memories until cleanup is complete.
    /// Set to true during ACL rollout when the no-project memory backlog is non-zero.
    /// </summary>
    public bool AclAllowNoProject { get; set; } = false;
}

public sealed class OrchestratorOptions
{
    public const string Section = "Orchestrator";

    /// <summary>Base URL for the fleet-orchestrator (e.g. http://fleet-orchestrator:3600).</summary>
    public string BaseUrl { get; set; } = "http://fleet-orchestrator:3600";
}

public sealed class StorageOptions
{
    public const string Section = "Storage";

    public required string Path { get; set; }
    public int PollingIntervalSeconds { get; set; } = 30;
}

public sealed class QdrantOptions
{
    public const string Section = "Qdrant";

    /// <summary>
    /// The address the operator gave (<c>Qdrant:Url</c>). Empty: none was given, and a keyless start
    /// uses <see cref="DefaultUrl"/>. A key needs this, never the default.
    /// </summary>
    public string Url { get; set; } = "";

    /// <summary>
    /// The shipped address (<c>Qdrant:DefaultUrl</c>: <c>appsettings.json</c>, and the example
    /// compose file for its own <c>qdrant</c>), used only when <see cref="Url"/> is empty and no key
    /// is set.
    /// </summary>
    public string DefaultUrl { get; set; } = "";

    /// <summary>
    /// Optional API key for a Qdrant that requires one (<c>Qdrant:ApiKey</c>). Empty (the default):
    /// no key is sent, as before. A key needs an explicit <c>https</c> <see cref="Url"/>, or an
    /// <c>http</c> one on a trusted private network (the key is then not encrypted), given by the
    /// operator: <see cref="DefaultUrl"/> is never used with a key. See <c>QdrantConnection</c>,
    /// the one place the client is constructed.
    /// </summary>
    public string ApiKey { get; set; } = "";

    public string Collection { get; set; } = "fleet_memories";
}

/// <summary>
/// When storing a memory says that a similar one exists. The memory service's own setting, whatever
/// index it runs on; its key is <c>Qdrant:SimilarityThreshold</c>, as it always was.
/// </summary>
public sealed class DuplicateHintOptions
{
    public const string Section = QdrantOptions.Section;

    /// <summary>
    /// Cosine similarity threshold (0-1) for flagging potential duplicates on store.
    /// Memories above this score trigger a hint in the response. Set to 0 to disable.
    /// </summary>
    public float SimilarityThreshold { get; set; } = 0.85f;
}

public sealed class EmbeddingOptions
{
    public const string Section = "Embedding";

    /// <summary>Embedding provider: "onnx" (default, zero-dependency) or "ollama".</summary>
    public string Provider { get; set; } = "onnx";

    /// <summary>Output vector dimensions. Must match the chosen provider's model.</summary>
    public int Dimensions { get; set; } = 384;

    public OnnxSubOptions Onnx { get; set; } = new();
    public OllamaSubOptions Ollama { get; set; } = new();
}

public sealed class OnnxSubOptions
{
    public string ModelPath { get; set; } = "./models/all-MiniLM-L6-v2.onnx";
    public string VocabPath { get; set; } = "./models/all-MiniLM-L6-v2-vocab.txt";
}

public sealed class OllamaSubOptions
{
    public string Url { get; set; } = "http://localhost:11434";
    public string Model { get; set; } = "nomic-embed-text";
}
