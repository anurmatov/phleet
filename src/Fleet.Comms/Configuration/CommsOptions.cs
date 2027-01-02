namespace Fleet.Comms.Configuration;

/// <summary>
/// Operator configuration for the north boundary.
///
/// <para>Deliberately small, and deliberately carrying no secret, port, certificate, hostname or
/// deployment identity: this is a public repository, and those belong to the deployment (issue #292
/// scope 7). Listener addresses come from the host environment at run time, not from a file here.</para>
/// </summary>
public sealed class CommsOptions
{
    public const string SectionName = "Comms";

    /// <summary>
    /// Where the orchestrator answers "who is this caller?" (#530 D7). This service keeps no
    /// credential store of its own; every north request is checked there.
    /// </summary>
    /// <remarks>
    /// Container-network only. The question carries a token under the key the two services share
    /// (<c>Comms__Journal__TokenKeys</c>, <c>FLEET_COMMS_JOURNAL_KEY</c>), which is required whenever
    /// conversations are on.
    /// </remarks>
    public string OrchestratorUrl { get; set; } = "http://fleet-orchestrator:3600";

    /// <summary>
    /// Where the operations listener binds. <b>Loopback only, and separate from the north
    /// listener.</b>
    ///
    /// <para>`/health` and `/ready` live here and nowhere else. Adding them to the north listener
    /// would make it a five-route surface and break the published contract; filtering them by
    /// `Host` on a single listener would be worse, because `Host` is client-supplied and a north
    /// caller could reach the readiness oracle through the public port by sending the right one.
    /// So this is a genuinely separate <c>WebApplication</c> on its own address.</para>
    ///
    /// <para>The default is loopback deliberately: `/ready` reports whether the conversation store is
    /// answering, which on a public address is an availability oracle. It is reachable by the
    /// container's own healthcheck and by nothing else — not the host, not another container on
    /// the same network, not the internet. It must never be proxied.</para>
    /// </summary>
    public string OpsUrl { get; set; } = "http://127.0.0.1:8081";

    /// <summary>
    /// Whether to trust `X-Forwarded-*` from the immediate peer. <b>Off by default.</b>
    ///
    /// <para>The rate limiter partitions on the caller's address. Behind a reverse proxy that is
    /// the proxy for every caller, collapsing the limiter to one shared bucket — degraded, but
    /// bounded, and never wrong in the dangerous direction.</para>
    ///
    /// <para>Turning this on fixes that <b>only if a proxy is actually in front</b> and replaces
    /// `X-Forwarded-For` rather than appending to it. On a port reachable without a proxy it does
    /// the opposite: it hands every caller the limiter's partition key, so anyone can mint a fresh
    /// budget by changing a header. That asymmetry is why the default is off and why the
    /// deployment document explains the condition in the same paragraph as the switch.</para>
    ///
    /// <para>One hop is consumed, never more. Each additional hop is one more position a caller
    /// can forge from.</para>
    /// </summary>
    public bool TrustForwardedHeaders { get; set; }

    // ── Durable conversations (opt-in) ───────────────────────────────────────────────

    /// <summary>
    /// Runtime connection string for the conversation database. <b>No default.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// Its presence is what ENABLES the conversation feature. An install that leaves it empty is
    /// serves no north route at all: no conversation route is mapped, readiness checks nothing, and
    /// <b>no database connection is attempted</b>.
    /// </para>
    /// <para>
    /// This account holds SELECT/INSERT/UPDATE/DELETE and <b>no DDL grants</b>. That is what makes
    /// "migrations are never a startup side effect" assertable rather than assumed — a process that
    /// tried would be refused by the database.
    /// </para>
    /// </remarks>
    public string ConversationConnectionString { get; set; } = "";

    /// <summary>
    /// Separate DDL connection string, used ONLY by <c>conversations migrate</c>. <b>No default.</b>
    /// </summary>
    /// <remarks>
    /// The running service does not have this one. A runtime account that could alter the schema
    /// turns a bug into a migration, and removes the guard that would have caught it.
    /// </remarks>
    public string ConversationMigrationConnectionString { get; set; } = "";

    /// <summary>True when the conversation feature is configured at all.</summary>
    public bool ConversationsEnabled => !string.IsNullOrWhiteSpace(ConversationConnectionString);

    /// <summary>
    /// The agent-facing store listener. Container-internal; <b>never published as a host port and
    /// never proxied.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// A DIFFERENT rule from the ops listener's, and the difference matters. Ops is loopback-bound
    /// because only the container's own healthcheck calls it. The south caller is a <i>different
    /// container</i>, so a loopback bind would make this surface unreachable by construction —
    /// it binds all interfaces on the container network and is kept private by not being published.
    /// </para>
    /// </remarks>
    public string SouthUrl { get; set; } = "http://0.0.0.0:8082";

    /// <summary>Broker connection for the two outbox publishers.</summary>
    public string BrokerConnectionString { get; set; } = "";

    // ── Attachments (opt-in, #308) ───────────────────────────────────────────────────

    /// <summary>
    /// Directory holding attachment bytes. <b>Its presence is what enables attachments.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unset means the feature is off: a non-empty <c>attachments</c> array on a submission is
    /// refused exactly as it was before #308, the three attachment routes are not mapped at all, and
    /// every other conversation route behaves byte-identically. That is a separate switch from
    /// <see cref="ConversationConnectionString"/> on purpose — a deployment can run conversations
    /// without provisioning a volume, and it should not have to pretend otherwise.
    /// </para>
    /// <para>
    /// ⚠️ <b>The bytes here are NOT in the nightly database dump.</b> Their durability is this
    /// volume's, and backing it up is a deployment decision. A restore of the database alone yields a
    /// transcript whose images serve <c>410 attachment_gone</c> — correct, rendered deliberately by
    /// the client, and not silent.
    /// </para>
    /// <para>
    /// No default: a relative fallback
    /// resolves against whatever the working directory happens to be, and a deployment that never set
    /// the key would come up healthy and lose every image on the next container recreation.
    /// </para>
    /// </remarks>
    public string AttachmentRootPath { get; set; } = "";

    /// <summary>
    /// True when attachments are configured. Requires the conversation feature — there is nothing to
    /// attach an image to without a transcript.
    /// </summary>
    public bool AttachmentsEnabled =>
        ConversationsEnabled && !string.IsNullOrWhiteSpace(AttachmentRootPath);

    /// <summary>
    /// The speech-to-text service (<c>fleet-whisper</c>, #827). Empty, the default, maps no
    /// transcribe route: <c>POST /v1/speech/transcribe</c> is a router 404.
    /// </summary>
    public string WhisperServiceUrl { get; set; } = "";

    /// <summary>
    /// The text-to-speech service (<c>fleet-kokoro-tts</c>, #827). Empty, the default, maps no
    /// synthesize route: <c>POST /v1/speech/synthesize</c> is a router 404.
    /// </summary>
    public string KokoroServiceUrl { get; set; } = "";

    public const string DefaultKokoroModel = "kokoro";

    /// <summary>The model sent to the OpenAI-compatible text-to-speech service.</summary>
    public string KokoroModel { get; set; } = DefaultKokoroModel;

    /// <summary>The Kokoro voice replies are read in.</summary>
    public string KokoroVoice { get; set; } = "af_heart";

    public bool SpeechToTextEnabled => ConversationsEnabled && !string.IsNullOrWhiteSpace(WhisperServiceUrl);

    public bool TextToSpeechEnabled => ConversationsEnabled && !string.IsNullOrWhiteSpace(KokoroServiceUrl);

    /// <summary>
    /// Fails fast on a configuration that cannot work, naming the missing key and never its value.
    /// </summary>
    /// <remarks>
    /// Conversations need the shared key: it signs the question this service asks the orchestrator
    /// about every caller, and it verifies the token each agent presents on the south listener
    /// (<c>cj1.south.&lt;agent&gt;</c>). There is no other credential on either surface.
    /// </remarks>
    public void ValidateConversations()
    {
        if (!ConversationsEnabled) return;

        if (string.IsNullOrWhiteSpace(Journal.TokenKeys))
            throw new InvalidOperationException(
                "chat_key_missing: Comms__Journal__TokenKeys (FLEET_COMMS_JOURNAL_KEY) is required when "
                + "the conversation feature is enabled. It is the key this service shares with the "
                + "orchestrator for sign-in checks and agent tokens.");

        try
        {
            Journal.Keys();
        }
        catch (FormatException e)
        {
            throw new InvalidOperationException(
                $"chat_key_invalid: Comms__Journal__TokenKeys: {e.Message}. Each key is base64url "
                + $"and decodes to at least {JournalTokens.MinimumKeyBytes} bytes.");
        }

        if (!Uri.TryCreate(OrchestratorUrl, UriKind.Absolute, out var orchestrator)
            || orchestrator.Scheme is not ("http" or "https"))
            throw new InvalidOperationException(
                "Comms__OrchestratorUrl must be an absolute http or https URI when the conversation "
                + "feature is enabled. Sign-in is checked there.");
    }

    // ── Conversation journal (opt-in, #375) ──────────────────────────────────────────

    /// <summary>The journal listener and store. Off by default; see docs/comms-journal.md.</summary>
    public JournalOptions Journal { get; set; } = new();

    /// <summary>
    /// Fails fast on a journal configuration that cannot work. A no-op while the journal is off.
    /// </summary>
    public void ValidateJournal() => Journal.Validate(ConversationsEnabled);

    // ── Journal media (opt-in, #388) ───────────────────────────────────────────────

    /// <summary>
    /// Journal media: <c>Comms__Media__*</c>. Off unless <c>Endpoint</c> is set or <c>Backend</c> is
    /// <c>local</c>, and requires the journal — there is nothing to attach an object to without a journal message.
    /// </summary>
    public MediaOptions Media { get; set; } = new();

    /// <summary>
    /// Fails fast on a media configuration that cannot work. A no-op while media is off.
    /// </summary>
    public void ValidateMedia()
    {
        Media.Validate(requireFields: true);

        if (Media.Enabled && !Journal.Enabled)
            throw new InvalidOperationException(
                $"media_requires_journal: Comms__Media__{(Media.IsLocal ? "Backend" : "Endpoint")} is set but the journal is off. "
                + "Objects are attached to journal messages; enable the journal first.");
    }
}

/// <summary>
/// The journal's object store: <c>Comms__Media__*</c> (#388).
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="Endpoint"/> is the enabling key.</b> Blank means media does not exist: no upload
/// route is mapped, the sweeper never lists the bucket, and every attachment an agent offers is
/// refused <c>409 media_disabled</c> — which is exactly the answer the S2 drainer already knows how
/// to handle.
/// </para>
/// <para>
/// When it IS set, the four fields below are required rather than defaulted. A bucket name, an
/// access key and a secret have no sane default, and a shipped one is a credential every
/// deployment that did not notice it has.
/// </para>
/// <para>
/// <b><see cref="Backend"/> set to <c>local</c></b> enables media without an endpoint: the objects
/// are files below <see cref="RootPath"/>, and the S3 fields are not read.
/// </para>
/// <para>
/// ⚠️ The secret is a credential: never logged, never echoed, never a metric label. Every failure
/// this class reports names a field, never a value.
/// </para>
/// </remarks>
public sealed class MediaOptions
{
    /// <summary>Largest object the store accepts, in bytes. Equal to the Telegram Bot API's file cap.</summary>
    public const long MaxObjectBytes = Fleet.Conversations.Contracts.JournalAttachmentRequest.MaxBytes;

    /// <summary>An object no upload has completed or committed is deleted after this long.</summary>
    public static readonly TimeSpan AbandonAfter = TimeSpan.FromHours(24);

    /// <summary>How long a <c>deleting</c> row's bytes are kept, so a restore can still catch them.</summary>
    public static readonly TimeSpan DeleteGrace = TimeSpan.FromHours(72);

    /// <summary>How often a degraded store re-probes.</summary>
    public static readonly TimeSpan ProbeRetry = TimeSpan.FromSeconds(30);

    /// <summary>Per-request S3 budget. A hung bucket must not hold an upload slot open.</summary>
    public static readonly TimeSpan RequestTimeoutValue = TimeSpan.FromSeconds(30);

    /// <summary><c>s3</c>, the default, or <c>local</c>.</summary>
    public string Backend { get; set; } = "s3";

    /// <summary>The directory the <c>local</c> backend keeps the objects in. Absolute, and it must exist.</summary>
    public string RootPath { get; set; } = "";

    /// <summary>The object-store endpoint (e.g. <c>http://comms-minio:9000</c>). The enabling key.</summary>
    public string Endpoint { get; set; } = "";

    public string Bucket { get; set; } = "comms-journal";

    public string AccessKey { get; set; } = "";

    public string SecretKey { get; set; } = "";

    public string Region { get; set; } = "us-east-1";

    /// <summary>True when media is configured at all.</summary>
    public bool Enabled => IsLocal || !string.IsNullOrWhiteSpace(Endpoint);

    /// <summary>True when the objects are files in a local directory instead of a bucket.</summary>
    public bool IsLocal => Fleet.Conversations.Journal.JournalMediaOptions.IsLocal(Backend);

    /// <summary>The per-request budget, as a value the store can hand to the SDK.</summary>
    public TimeSpan RequestTimeout => RequestTimeoutValue;

    /// <summary>These settings, as the object store takes them.</summary>
    public Fleet.Conversations.Journal.JournalMediaOptions ToObjectStoreOptions() => new()
    {
        Backend = Backend,
        RootPath = RootPath,
        Endpoint = Endpoint,
        Bucket = Bucket,
        AccessKey = AccessKey,
        SecretKey = SecretKey,
        Region = Region,
        RequestTimeout = RequestTimeout,
    };

    /// <summary>
    /// Names every field that is missing or unusable. Never contains a value of any field.
    /// </summary>
    /// <param name="requireFields">
    /// True from startup and from the object store's own constructor, which is the same guard seen
    /// from the other side. False from a code path that only reads the constants.
    /// </param>
    /// <exception cref="InvalidOperationException">A fixed <c>media_…</c> code and the field name.</exception>
    public void Validate(bool requireFields = true)
    {
        // Before the question whether media is on: a mistyped `local` without an endpoint would
        // otherwise read as media being off.
        if (!IsLocal && !Fleet.Conversations.Journal.JournalMediaOptions.IsS3(Backend))
            throw new InvalidOperationException(
                "media_backend_invalid: Comms__Media__Backend must be s3 or local.");

        if (!Enabled) return;

        if (IsLocal)
        {
            if (!Fleet.Conversations.Journal.JournalMediaOptions.IsUsableRoot(RootPath))
                throw new InvalidOperationException(
                    "media_root_invalid: Comms__Media__RootPath must be the absolute path of an "
                    + "existing directory.");
            return;
        }

        if (!CommsUrl.IsHttp(Endpoint))
            throw new InvalidOperationException(
                "media_endpoint_invalid: Comms__Media__Endpoint must be an absolute http:// or "
                + "https:// URL.");

        if (!requireFields) return;

        if (string.IsNullOrWhiteSpace(Bucket))
            throw new InvalidOperationException(
                "media_bucket_invalid: Comms__Media__Bucket is required when media is enabled.");

        if (string.IsNullOrWhiteSpace(AccessKey))
            throw new InvalidOperationException(
                "media_access_key_invalid: Comms__Media__AccessKey is required when media is enabled.");

        if (string.IsNullOrWhiteSpace(SecretKey))
            throw new InvalidOperationException(
                "media_secret_key_invalid: Comms__Media__SecretKey is required when media is enabled.");

        if (string.IsNullOrWhiteSpace(Region))
            throw new InvalidOperationException(
                "media_region_invalid: Comms__Media__Region is required when media is enabled.");
    }
}

/// <summary>
/// The conversation journal: <c>Comms__Journal__*</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Off by default, and off means absent.</b> With <see cref="Enabled"/> false no journal listener
/// is built, bound or started, no journal route exists anywhere, and the retention sweep never
/// touches a journal table.
/// </para>
/// <para>
/// Every validation failure is an <see cref="InvalidOperationException"/> whose message starts with
/// a fixed code (<c>journal_…</c>) and never contains key material.
/// </para>
/// </remarks>
public sealed class JournalOptions
{
    /// <summary>Most distinct ids <see cref="ExcludedChatIds"/> may hold.</summary>
    public const int MaxExcludedChatIds = 256;

    public static readonly TimeSpan MinimumMessageRetention = TimeSpan.FromDays(1);

    public string OrchestratorUrl { get; set; } = "";
    public bool Enabled { get; set; }

    /// <summary>
    /// The internal journal listener. Container-network only: never published as a host port and
    /// never proxied. A separate application from north, south and ops.
    /// </summary>
    public string Url { get; set; } = "http://0.0.0.0:8083";

    /// <summary>
    /// Comma-separated base64url HMAC keys, each at least 32 bytes after decoding. Every key
    /// verifies; the first one mints. <b>A secret</b>: never logged and never echoed.
    /// </summary>
    public string TokenKeys { get; set; } = "";

    /// <summary>
    /// Chat ids that are never journaled, comma-separated. Blank elements and <c>0</c> are ignored,
    /// so the older compose default <c>${FLEET_GROUP_CHAT_ID},</c> stays valid with an empty tail and
    /// with the installer's "no group" value <c>0</c>.
    /// </summary>
    public string ExcludedChatIds { get; set; } = "";

    public TimeSpan MessageRetention { get; set; } = TimeSpan.FromDays(365);

    /// <summary>
    /// Read-token subjects granted scope <c>all</c> by the read tools (#394), comma-separated.
    /// Blank by default: every reader then sees only the messages its own runtime observed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A deployment setting and nothing else. Its <c>.env</c> key sits under the
    /// <c>FLEET_COMMS_JOURNAL_</c> prefix the orchestrator's config API refuses, so no agent can
    /// widen its own scope, and scope is never encoded in a token: removing a subject here and
    /// recreating Comms revokes the grant without rotating a key.
    /// </para>
    /// </remarks>
    public string ReadAllSubjects { get; set; } = "";

    /// <summary>The parsed keys. Call after <see cref="Validate"/>.</summary>
    public IReadOnlyList<byte[]> Keys() => JournalTokens.ParseKeys(TokenKeys);

    /// <summary>The parsed exclusion list. Call after <see cref="Validate"/>.</summary>
    public IReadOnlySet<long> ExcludedChats() => ParseExcludedChatIds(ExcludedChatIds);

    /// <summary>The parsed <c>all</c>-scope grants. Call after <see cref="Validate"/>.</summary>
    public IReadOnlySet<string> AllScopeSubjects() => ParseReadAllSubjects(ReadAllSubjects);

    public void Validate(bool conversationsEnabled)
    {
        if (!Enabled) return;

        if (!conversationsEnabled)
            throw new InvalidOperationException(
                "journal_requires_conversations: Comms__Journal__Enabled is true, but the conversation "
                + "feature is not configured (Comms__ConversationConnectionString). The journal lives "
                + "in the conversation database.");

        try
        {
            Keys();
        }
        catch (FormatException e)
        {
            // e.Message names the entry's position, never its value.
            throw new InvalidOperationException(
                $"journal_key_invalid: Comms__Journal__TokenKeys: {e.Message}. Each key is base64url "
                + "and decodes to at least 32 bytes.");
        }

        try
        {
            ParseExcludedChatIds(ExcludedChatIds);
        }
        catch (FormatException e)
        {
            throw new InvalidOperationException(
                $"journal_excluded_ids_invalid: Comms__Journal__ExcludedChatIds: {e.Message}.");
        }

        try
        {
            ParseReadAllSubjects(ReadAllSubjects);
        }
        catch (FormatException e)
        {
            throw new InvalidOperationException(
                $"journal_read_grants_invalid: Comms__Journal__ReadAllSubjects: {e.Message}. Each "
                + "entry is a read-token subject: 1-128 characters of [A-Za-z0-9_-].");
        }

        if (!IsHttpUrl(Url))
            throw new InvalidOperationException(
                "journal_url_invalid: Comms__Journal__Url is not an absolute http:// or https:// URL.");

        if (MessageRetention < MinimumMessageRetention)
            throw new InvalidOperationException(
                "journal_retention_invalid: Comms__Journal__MessageRetention must be at least 1.00:00:00.");
    }

    /// <summary>
    /// Splits on <c>,</c> and trims each element. Empty elements and <c>0</c> are ignored, and
    /// duplicates collapse. A non-empty element that is not an invariant-culture
    /// <see cref="long"/> (leading sign allowed) is invalid, as is a list of more than
    /// <see cref="MaxExcludedChatIds"/> distinct ids.
    /// </summary>
    /// <remarks>
    /// <c>0</c> names no chat (the classifier refuses it) and is the legacy “no group” value
    /// for <c>FLEET_GROUP_CHAT_ID</c>. Older installs can still have it in their saved configuration.
    /// </remarks>
    /// <exception cref="FormatException">The message names the element's position.</exception>
    public static IReadOnlySet<long> ParseExcludedChatIds(string? value)
    {
        var ids = new HashSet<long>();
        var elements = (value ?? string.Empty).Split(',');

        for (var i = 0; i < elements.Length; i++)
        {
            var element = elements[i].Trim();
            if (element.Length == 0) continue;

            if (!long.TryParse(element, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var id))
                throw new FormatException($"element {i + 1} is not an integer chat id");

            if (id == 0) continue;

            ids.Add(id);
        }

        if (ids.Count > MaxExcludedChatIds)
            throw new FormatException($"more than {MaxExcludedChatIds} distinct chat ids");

        return ids;
    }

    /// <summary>
    /// Splits on <c>,</c> and trims each element. Empty elements are ignored and duplicates
    /// collapse; any other element must be a valid token subject, compared exactly as the token
    /// verifier yields it (ordinal, case-sensitive).
    /// </summary>
    /// <exception cref="FormatException">The message names the element's position, never its value.</exception>
    public static IReadOnlySet<string> ParseReadAllSubjects(string? value)
    {
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        var elements = (value ?? string.Empty).Split(',');

        for (var i = 0; i < elements.Length; i++)
        {
            var element = elements[i].Trim();
            if (element.Length == 0) continue;

            if (!JournalTokens.IsValidSubject(element))
                throw new FormatException($"element {i + 1} is not a token subject");

            subjects.Add(element);
        }

        return subjects;
    }

    private static bool IsHttpUrl(string? value) => CommsUrl.IsHttp(value);
}

/// <summary>
/// The URL shape two option classes need to accept, in one definition.
/// </summary>
/// <remarks>
/// Kestrel's wildcard hosts are not URI hosts, so <c>http://*:8083</c> and <c>http://+:8083</c> are
/// rewritten to <c>0.0.0.0</c> before the check. Two copies of that rewrite is how one of them
/// drifts and a bind address starts being refused.
/// </remarks>
internal static class CommsUrl
{
    public static bool IsHttp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        var candidate = value.Replace("://*:", "://0.0.0.0:", StringComparison.Ordinal)
            .Replace("://+:", "://0.0.0.0:", StringComparison.Ordinal);

        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}

/// <summary>
/// The server limits <c>GET /v1/session</c> advertises, fixed by docs/first-party-api.md.
///
/// <para>Each is a single value with a unit in the contract, so each is a constant here rather than
/// configuration — a client that asked the server and got a different answer than the document
/// states would have no way to tell which one to believe.</para>
/// </summary>
public static class ConversationRateLimits
{
    /// <summary>The named policy the conversation routes and the stream upgrade opt into.</summary>
    public const string PolicyName = "conversation";

    /// <summary>
    /// Requests admitted per partition per window.
    /// </summary>
    /// <remarks>
    /// Larger than the auth budget because these routes are the ordinary working surface — a client
    /// catching up after a reconnect issues a page request per 200 events — and because they do not
    /// spend an Argon2id evaluation per call the way the auth routes do.
    /// </remarks>
    public const int PermitsPerWindow = 300;

    public const int WindowSeconds = 60;

    public const int QueueLimit = 0;
}

public static class CommsLimits
{
    /// <summary>§5.1 catch-up default page size.</summary>
    public const int CatchUpLimitDefault = 200;

    /// <summary>§5.1 catch-up maximum page size. Above it is `unsupported_kind`, never a clamp.</summary>
    public const int CatchUpLimitMax = 1000;

    /// <summary>In-conversation search (#833): matches per page by default, and at most.</summary>
    public const int SearchLimitDefault = 20;
    public const int SearchLimitMax = 100;

    /// <summary>The longest search query accepted, in characters after trimming.</summary>
    public const int SearchQueryMaxLength = 200;

    /// <summary>§4 identifier length bound, shared by all four client-chosen identifiers.</summary>
    public const int IdentifierMaxLength = 128;

    /// <summary>§9 per-connection outbound buffer, matching the in-process progress capacity.</summary>
    public const int OutboundBufferEvents = 256;
}
