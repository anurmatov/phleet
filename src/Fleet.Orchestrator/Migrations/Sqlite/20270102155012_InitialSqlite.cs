using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleet.Orchestrator.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class InitialSqlite : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "activity_items",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    item_key = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false, collation: "NOCASE"),
                    kind = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, collation: "NOCASE"),
                    origin = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, collation: "NOCASE"),
                    agent = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true, collation: "NOCASE"),
                    sender = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true, collation: "NOCASE"),
                    title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true, collation: "NOCASE"),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, collation: "NOCASE"),
                    last_step = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true, collation: "NOCASE"),
                    step_count = table.Column<int>(type: "INTEGER", nullable: false),
                    rev = table.Column<int>(type: "INTEGER", nullable: false),
                    @namespace = table.Column<string>(name: "namespace", type: "TEXT", maxLength: 200, nullable: true, collation: "NOCASE"),
                    workflow_id = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true, collation: "NOCASE"),
                    run_id = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true, collation: "NOCASE"),
                    started_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    updated_at = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ended_at = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_activity_items", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "agent_project_access",
                columns: table => new
                {
                    AgentName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Project = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Source = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false, defaultValue: "manual", collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_project_access", x => new { x.AgentName, x.Project });
                });

            migrationBuilder.CreateTable(
                name: "agents",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    Role = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Model = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false, defaultValue: "claude", collation: "NOCASE"),
                    MemoryLimitMb = table.Column<int>(type: "INTEGER", nullable: false),
                    ContainerName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    GitHubGrantHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true, collation: "NOCASE"),
                    allow_workflow_write = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    allow_cross_chat_search = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    allow_cross_chat_delete = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    PermissionMode = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, defaultValue: "acceptEdits", collation: "NOCASE"),
                    MaxTurns = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 50),
                    WorkDir = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, defaultValue: "/workspace", collation: "NOCASE"),
                    ProactiveIntervalMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    GroupListenMode = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, defaultValue: "mention", collation: "NOCASE"),
                    GroupDebounceSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    WarmupTimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 60),
                    ShortName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, defaultValue: "", collation: "NOCASE"),
                    ShowStats = table.Column<bool>(type: "INTEGER", nullable: false),
                    PrefixMessages = table.Column<bool>(type: "INTEGER", nullable: false),
                    FormattingMode = table.Column<byte>(type: "INTEGER", nullable: false),
                    SuppressToolMessages = table.Column<bool>(type: "INTEGER", nullable: false),
                    TelegramSendOnly = table.Column<bool>(type: "INTEGER", nullable: false),
                    Image = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true, collation: "NOCASE"),
                    CredentialProfile = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true, collation: "NOCASE"),
                    Effort = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true, collation: "NOCASE"),
                    JsonSchema = table.Column<string>(type: "TEXT", nullable: true, collation: "NOCASE"),
                    AgentsJson = table.Column<string>(type: "TEXT", nullable: true, collation: "NOCASE"),
                    HostPort = table.Column<int>(type: "INTEGER", nullable: true),
                    AutoMemoryEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    journal_enabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    journal_cross_chat_enabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    manage_all_schedules = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    chat_enabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CodexSandboxMode = table.Column<string>(type: "TEXT", maxLength: 30, nullable: true, collation: "NOCASE"),
                    OutputStyle = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true, collation: "NOCASE"),
                    AnthropicBaseUrl = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true, collation: "NOCASE"),
                    ContextWindow = table.Column<int>(type: "INTEGER", nullable: true),
                    harness_extra = table.Column<string>(type: "text", nullable: true, collation: "NOCASE"),
                    MountDockerSock = table.Column<bool>(type: "INTEGER", nullable: false),
                    WelcomeSentAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CanReceiveChatRequests = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    RequestReceivedMessage = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "auth_enrollments",
                columns: table => new
                {
                    EnrollmentId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, collation: "NOCASE"),
                    CodeHash = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    DeviceName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ConsumedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    DeviceId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true, collation: "NOCASE"),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_auth_enrollments", x => x.EnrollmentId);
                });

            migrationBuilder.CreateTable(
                name: "auth_tokens",
                columns: table => new
                {
                    TokenId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, collation: "NOCASE"),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    DeviceId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, collation: "NOCASE"),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, collation: "NOCASE"),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_auth_tokens", x => x.TokenId);
                });

            migrationBuilder.CreateTable(
                name: "auth_users",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false, collation: "NOCASE"),
                    Role = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "owner", collation: "NOCASE"),
                    TelegramUserId = table.Column<long>(type: "INTEGER", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true, collation: "NOCASE"),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_auth_users", x => x.UserId);
                });

            migrationBuilder.CreateTable(
                name: "avatars",
                columns: table => new
                {
                    owner_kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, collation: "NOCASE"),
                    owner_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false, collation: "NOCASE"),
                    content_type = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, collation: "NOCASE"),
                    sha256 = table.Column<string>(type: "char(64)", nullable: false, collation: "NOCASE"),
                    data = table.Column<byte[]>(type: "mediumblob", nullable: false),
                    updated_at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_avatars", x => new { x.owner_kind, x.owner_id });
                });

            migrationBuilder.CreateTable(
                name: "ConsultationTokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    Label = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false, collation: "NOCASE"),
                    AgentIdsJson = table.Column<string>(type: "TEXT", nullable: false, collation: "NOCASE"),
                    MirrorTelegram = table.Column<bool>(type: "INTEGER", nullable: false),
                    TelegramChatId = table.Column<long>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastUsedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsultationTokens", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "credential_files",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    Type = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, defaultValue: "generic", collation: "NOCASE"),
                    FileName = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, collation: "NOCASE"),
                    FilePath = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false, collation: "NOCASE"),
                    SizeBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_credential_files", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "credentials_audit",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    KeyName = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false, collation: "NOCASE"),
                    ChangedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Actor = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false, defaultValue: "CEO", collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_credentials_audit", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "instructions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    CurrentVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_instructions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "output_styles",
                columns: table => new
                {
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Body = table.Column<string>(type: "longtext", nullable: false, collation: "NOCASE"),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_output_styles", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "project_contexts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true, collation: "NOCASE"),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    CurrentVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_contexts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "push_devices",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DeviceId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    AuthDeviceId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true, collation: "NOCASE"),
                    Token = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_push_devices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "repositories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GitHubAppId = table.Column<long>(type: "INTEGER", nullable: true),
                    GitHubInstallationId = table.Column<long>(type: "INTEGER", nullable: true),
                    GitHubRepositoryId = table.Column<long>(type: "INTEGER", nullable: true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    FullName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repositories", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "secret_bindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    EnvKeyName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "static", collation: "NOCASE"),
                    Hosts = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false, collation: "NOCASE"),
                    SshKnownHosts = table.Column<string>(type: "text", nullable: true, collation: "NOCASE"),
                    HeaderName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false, defaultValue: "Authorization", collation: "NOCASE"),
                    ExposeAs = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true, collation: "NOCASE"),
                    AppIdEnvKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true, collation: "NOCASE"),
                    AgentAttachable = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_secret_bindings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "skills",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    CurrentVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_skills", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "widget_cards",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    CreatedByAgent = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Title = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false, collation: "NOCASE"),
                    Subtitle = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true, collation: "NOCASE"),
                    Accent = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false, collation: "NOCASE"),
                    Icon = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true, collation: "NOCASE"),
                    Layout = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, collation: "NOCASE"),
                    PayloadJson = table.Column<string>(type: "text", nullable: false, collation: "NOCASE"),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PinnedOnDashboard = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    DashboardOrder = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    RefreshPrompt = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true, collation: "NOCASE"),
                    RefreshAgent = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_widget_cards", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "workflow_definitions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Namespace = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                    TaskQueue = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                    Description = table.Column<string>(type: "text", nullable: true, collation: "NOCASE"),
                    Definition = table.Column<string>(type: "json", nullable: false, collation: "NOCASE"),
                    Version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_definitions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "activity_steps",
                columns: table => new
                {
                    item_id = table.Column<long>(type: "INTEGER", nullable: false),
                    seq = table.Column<int>(type: "INTEGER", nullable: false),
                    kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, collation: "NOCASE"),
                    text = table.Column<string>(type: "text", nullable: false, collation: "NOCASE"),
                    truncated = table.Column<bool>(type: "INTEGER", nullable: false),
                    at = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_activity_steps", x => new { x.item_id, x.seq });
                    table.ForeignKey(
                        name: "FK_activity_steps_activity_items_item_id",
                        column: x => x.item_id,
                        principalTable: "activity_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_env_refs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    EnvKeyName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    PlaceholderSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_env_refs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_env_refs_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_mcp_endpoints",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    McpName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    Url = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, collation: "NOCASE"),
                    TransportType = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                    HeaderEnvRefsJson = table.Column<string>(type: "text", nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_mcp_endpoints", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_mcp_endpoints_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_networks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    NetworkName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_networks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_networks_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_projects",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    ProjectName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_projects", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_projects_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_telegram_groups",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    GroupId = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_telegram_groups", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_telegram_groups_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_telegram_users",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    UserId = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_telegram_users", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_telegram_users_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_tools",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    ToolName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_tools", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_tools_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "auth_devices",
                columns: table => new
                {
                    DeviceId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, collation: "NOCASE"),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, collation: "NOCASE"),
                    Name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    SecretHash = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, collation: "NOCASE"),
                    EnrollmentId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true, collation: "NOCASE"),
                    RegisteredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    FirstTokenMintedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastSeenAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_auth_devices", x => x.DeviceId);
                    table.ForeignKey(
                        name: "FK_auth_devices_auth_users_UserId",
                        column: x => x.UserId,
                        principalTable: "auth_users",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "auth_user_agents",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false, collation: "NOCASE"),
                    AgentName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_auth_user_agents", x => new { x.UserId, x.AgentName });
                    table.ForeignKey(
                        name: "FK_auth_user_agents_auth_users_UserId",
                        column: x => x.UserId,
                        principalTable: "auth_users",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_credential_mounts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    CredentialFileId = table.Column<int>(type: "INTEGER", nullable: false),
                    MountPath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, collation: "NOCASE"),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false, defaultValue: "ro", collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_credential_mounts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_credential_mounts_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_agent_credential_mounts_credential_files_CredentialFileId",
                        column: x => x.CredentialFileId,
                        principalTable: "credential_files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_instructions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    InstructionId = table.Column<int>(type: "INTEGER", nullable: false),
                    LoadOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_instructions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_agent_instructions_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_agent_instructions_instructions_InstructionId",
                        column: x => x.InstructionId,
                        principalTable: "instructions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "instruction_versions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    InstructionId = table.Column<int>(type: "INTEGER", nullable: false),
                    VersionNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Content = table.Column<string>(type: "longtext", nullable: false, collation: "NOCASE"),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true, collation: "NOCASE"),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_instruction_versions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_instruction_versions_instructions_InstructionId",
                        column: x => x.InstructionId,
                        principalTable: "instructions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "project_context_versions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProjectContextId = table.Column<int>(type: "INTEGER", nullable: false),
                    VersionNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Content = table.Column<string>(type: "longtext", nullable: false, collation: "NOCASE"),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true, collation: "NOCASE"),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_context_versions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_project_context_versions_project_contexts_ProjectContextId",
                        column: x => x.ProjectContextId,
                        principalTable: "project_contexts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "project_repositories",
                columns: table => new
                {
                    ProjectId = table.Column<int>(type: "INTEGER", nullable: false),
                    RepositoryId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_repositories", x => new { x.ProjectId, x.RepositoryId });
                    table.ForeignKey(
                        name: "FK_project_repositories_project_contexts_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "project_contexts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_project_repositories_repositories_RepositoryId",
                        column: x => x.RepositoryId,
                        principalTable: "repositories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "agent_skills",
                columns: table => new
                {
                    AgentId = table.Column<int>(type: "INTEGER", nullable: false),
                    SkillId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_skills", x => new { x.AgentId, x.SkillId });
                    table.ForeignKey(
                        name: "FK_agent_skills_agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_agent_skills_skills_SkillId",
                        column: x => x.SkillId,
                        principalTable: "skills",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "skill_versions",
                columns: table => new
                {
                    SkillId = table.Column<int>(type: "INTEGER", nullable: false),
                    VersionNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false, collation: "NOCASE"),
                    Content = table.Column<string>(type: "mediumtext", nullable: false, collation: "NOCASE"),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_skill_versions", x => new { x.SkillId, x.VersionNumber });
                    table.ForeignKey(
                        name: "FK_skill_versions_skills_SkillId",
                        column: x => x.SkillId,
                        principalTable: "skills",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "workflow_definition_versions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    WorkflowDefinitionId = table.Column<int>(type: "INTEGER", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    Definition = table.Column<string>(type: "json", nullable: false, collation: "NOCASE"),
                    Reason = table.Column<string>(type: "text", nullable: true, collation: "NOCASE"),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_definition_versions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_workflow_definition_versions_workflow_definitions_WorkflowDefinitionId",
                        column: x => x.WorkflowDefinitionId,
                        principalTable: "workflow_definitions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_activity_items_agent_id",
                table: "activity_items",
                columns: new[] { "agent", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_activity_items_ended_at",
                table: "activity_items",
                column: "ended_at");

            migrationBuilder.CreateIndex(
                name: "IX_activity_items_item_key",
                table: "activity_items",
                column: "item_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_activity_items_namespace_run_id_id",
                table: "activity_items",
                columns: new[] { "namespace", "run_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_activity_items_origin_id",
                table: "activity_items",
                columns: new[] { "origin", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_activity_items_status_id",
                table: "activity_items",
                columns: new[] { "status", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_activity_steps_at_item_seq",
                table: "activity_steps",
                columns: new[] { "at", "item_id", "seq" });

            migrationBuilder.CreateIndex(
                name: "IX_agent_credential_mounts_AgentId_CredentialFileId_MountPath",
                table: "agent_credential_mounts",
                columns: new[] { "AgentId", "CredentialFileId", "MountPath" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_credential_mounts_CredentialFileId",
                table: "agent_credential_mounts",
                column: "CredentialFileId");

            migrationBuilder.CreateIndex(
                name: "IX_agent_env_refs_AgentId_EnvKeyName",
                table: "agent_env_refs",
                columns: new[] { "AgentId", "EnvKeyName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_instructions_AgentId_InstructionId",
                table: "agent_instructions",
                columns: new[] { "AgentId", "InstructionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_instructions_AgentId_LoadOrder",
                table: "agent_instructions",
                columns: new[] { "AgentId", "LoadOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_agent_instructions_InstructionId",
                table: "agent_instructions",
                column: "InstructionId");

            migrationBuilder.CreateIndex(
                name: "IX_agent_mcp_endpoints_AgentId_McpName",
                table: "agent_mcp_endpoints",
                columns: new[] { "AgentId", "McpName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_networks_AgentId_NetworkName",
                table: "agent_networks",
                columns: new[] { "AgentId", "NetworkName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_project_access_AgentName",
                table: "agent_project_access",
                column: "AgentName");

            migrationBuilder.CreateIndex(
                name: "IX_agent_projects_AgentId_ProjectName",
                table: "agent_projects",
                columns: new[] { "AgentId", "ProjectName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_skills_SkillId",
                table: "agent_skills",
                column: "SkillId");

            migrationBuilder.CreateIndex(
                name: "IX_agent_telegram_groups_AgentId_GroupId",
                table: "agent_telegram_groups",
                columns: new[] { "AgentId", "GroupId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_telegram_users_AgentId_UserId",
                table: "agent_telegram_users",
                columns: new[] { "AgentId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_tools_AgentId_ToolName",
                table: "agent_tools",
                columns: new[] { "AgentId", "ToolName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agents_IsEnabled",
                table: "agents",
                column: "IsEnabled");

            migrationBuilder.CreateIndex(
                name: "IX_agents_Name",
                table: "agents",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_auth_devices_UserId",
                table: "auth_devices",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_auth_tokens_DeviceId",
                table: "auth_tokens",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_auth_tokens_ExpiresAt",
                table: "auth_tokens",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_auth_users_TelegramUserId",
                table: "auth_users",
                column: "TelegramUserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_credential_files_Name",
                table: "credential_files",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_credentials_audit_ChangedAt",
                table: "credentials_audit",
                column: "ChangedAt");

            migrationBuilder.CreateIndex(
                name: "IX_instruction_versions_CreatedAt",
                table: "instruction_versions",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_instruction_versions_InstructionId_VersionNumber",
                table: "instruction_versions",
                columns: new[] { "InstructionId", "VersionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_instructions_Name",
                table: "instructions",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_context_versions_CreatedAt",
                table: "project_context_versions",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_project_context_versions_ProjectContextId_VersionNumber",
                table: "project_context_versions",
                columns: new[] { "ProjectContextId", "VersionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_contexts_Name",
                table: "project_contexts",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_repositories_RepositoryId",
                table: "project_repositories",
                column: "RepositoryId");

            migrationBuilder.CreateIndex(
                name: "IX_push_devices_AuthDeviceId",
                table: "push_devices",
                column: "AuthDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_push_devices_DeviceId",
                table: "push_devices",
                column: "DeviceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repositories_FullName",
                table: "repositories",
                column: "FullName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repositories_Name",
                table: "repositories",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_secret_bindings_EnvKeyName",
                table: "secret_bindings",
                column: "EnvKeyName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_skills_Name",
                table: "skills",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_workflow_definition_versions_WorkflowDefinitionId_Version",
                table: "workflow_definition_versions",
                columns: new[] { "WorkflowDefinitionId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_workflow_definitions_IsActive",
                table: "workflow_definitions",
                column: "IsActive");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_definitions_Name",
                table: "workflow_definitions",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "activity_steps");

            migrationBuilder.DropTable(
                name: "agent_credential_mounts");

            migrationBuilder.DropTable(
                name: "agent_env_refs");

            migrationBuilder.DropTable(
                name: "agent_instructions");

            migrationBuilder.DropTable(
                name: "agent_mcp_endpoints");

            migrationBuilder.DropTable(
                name: "agent_networks");

            migrationBuilder.DropTable(
                name: "agent_project_access");

            migrationBuilder.DropTable(
                name: "agent_projects");

            migrationBuilder.DropTable(
                name: "agent_skills");

            migrationBuilder.DropTable(
                name: "agent_telegram_groups");

            migrationBuilder.DropTable(
                name: "agent_telegram_users");

            migrationBuilder.DropTable(
                name: "agent_tools");

            migrationBuilder.DropTable(
                name: "auth_devices");

            migrationBuilder.DropTable(
                name: "auth_enrollments");

            migrationBuilder.DropTable(
                name: "auth_tokens");

            migrationBuilder.DropTable(
                name: "auth_user_agents");

            migrationBuilder.DropTable(
                name: "avatars");

            migrationBuilder.DropTable(
                name: "ConsultationTokens");

            migrationBuilder.DropTable(
                name: "credentials_audit");

            migrationBuilder.DropTable(
                name: "instruction_versions");

            migrationBuilder.DropTable(
                name: "output_styles");

            migrationBuilder.DropTable(
                name: "project_context_versions");

            migrationBuilder.DropTable(
                name: "project_repositories");

            migrationBuilder.DropTable(
                name: "push_devices");

            migrationBuilder.DropTable(
                name: "secret_bindings");

            migrationBuilder.DropTable(
                name: "skill_versions");

            migrationBuilder.DropTable(
                name: "widget_cards");

            migrationBuilder.DropTable(
                name: "workflow_definition_versions");

            migrationBuilder.DropTable(
                name: "activity_items");

            migrationBuilder.DropTable(
                name: "credential_files");

            migrationBuilder.DropTable(
                name: "agents");

            migrationBuilder.DropTable(
                name: "auth_users");

            migrationBuilder.DropTable(
                name: "instructions");

            migrationBuilder.DropTable(
                name: "project_contexts");

            migrationBuilder.DropTable(
                name: "repositories");

            migrationBuilder.DropTable(
                name: "skills");

            migrationBuilder.DropTable(
                name: "workflow_definitions");
        }
    }
}
