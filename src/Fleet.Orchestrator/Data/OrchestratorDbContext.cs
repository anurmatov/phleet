using Fleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Fleet.Orchestrator.Data;

public class OrchestratorDbContext : DbContext
{
    public OrchestratorDbContext(DbContextOptions<OrchestratorDbContext> options) : base(options) { }

    /// <summary>For <see cref="SqliteOrchestratorDbContext"/>, whose options are of its own type.</summary>
    protected OrchestratorDbContext(DbContextOptions options) : base(options) { }

    public DbSet<Skill> Skills => Set<Skill>();
    public DbSet<SkillVersion> SkillVersions => Set<SkillVersion>();
    public DbSet<AgentSkill> AgentSkills => Set<AgentSkill>();

    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentTool> AgentTools => Set<AgentTool>();
    public DbSet<AgentProject> AgentProjects => Set<AgentProject>();
    public DbSet<AgentMcpEndpoint> AgentMcpEndpoints => Set<AgentMcpEndpoint>();
    public DbSet<Instruction> Instructions => Set<Instruction>();
    public DbSet<InstructionVersion> InstructionVersions => Set<InstructionVersion>();
    public DbSet<AgentInstruction> AgentInstructions => Set<AgentInstruction>();
    public DbSet<AgentEnvRef> AgentEnvRefs => Set<AgentEnvRef>();
    public DbSet<SecretBinding> SecretBindings => Set<SecretBinding>();
    public DbSet<ConsultationTokenEntity> ConsultationTokens => Set<ConsultationTokenEntity>();
    public DbSet<PushDevice> PushDevices => Set<PushDevice>();

    // Sign-in (Auth/): users, their devices, one-time enrollment codes and issued tokens.
    public DbSet<AuthUser> AuthUsers => Set<AuthUser>();
    public DbSet<AuthUserAgent> AuthUserAgents => Set<AuthUserAgent>();
    public DbSet<AuthDevice> AuthDevices => Set<AuthDevice>();
    public DbSet<AuthEnrollment> AuthEnrollments => Set<AuthEnrollment>();
    public DbSet<AuthToken> AuthTokens => Set<AuthToken>();
    public DbSet<AgentTelegramUser> AgentTelegramUsers => Set<AgentTelegramUser>();
    public DbSet<AgentTelegramGroup> AgentTelegramGroups => Set<AgentTelegramGroup>();
    public DbSet<AgentNetwork> AgentNetworks => Set<AgentNetwork>();

    // Project Contexts
    public DbSet<ProjectContext> ProjectContexts => Set<ProjectContext>();
    public DbSet<ProjectContextVersion> ProjectContextVersions => Set<ProjectContextVersion>();

    // Repositories
    public DbSet<ProjectRepository> ProjectRepositories => Set<ProjectRepository>();
    public DbSet<Repository> Repositories => Set<Repository>();

    // Universal Workflow Engine
    public DbSet<WorkflowDefinition> WorkflowDefinitions => Set<WorkflowDefinition>();
    public DbSet<WorkflowDefinitionVersion> WorkflowDefinitionVersions => Set<WorkflowDefinitionVersion>();

    // Credential Files
    public DbSet<CredentialFile> CredentialFiles => Set<CredentialFile>();
    public DbSet<AgentCredentialMount> AgentCredentialMounts => Set<AgentCredentialMount>();

    // Credentials Audit
    public DbSet<CredentialsAudit> CredentialsAudit => Set<CredentialsAudit>();

    // Agent Project Access (memory ACL)
    public DbSet<AgentProjectAccess> AgentProjectAccess => Set<AgentProjectAccess>();

    // Named output styles (per-agent tone/register, rendered per provider)
    public DbSet<OutputStyle> OutputStyles => Set<OutputStyle>();

    public DbSet<WidgetCardEntity> WidgetCards => Set<WidgetCardEntity>();

    // The owner's activity feed (#876).
    public DbSet<ActivityItem> ActivityItems => Set<ActivityItem>();
    public DbSet<ActivityStep> ActivitySteps => Set<ActivityStep>();
    public DbSet<Avatar> Avatars => Set<Avatar>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Skill>(e =>
        {
            e.ToTable("skills");
            e.Property(x => x.Name).HasMaxLength(64);
            e.HasIndex(x => x.Name).IsUnique();
        });
        modelBuilder.Entity<SkillVersion>(e =>
        {
            e.ToTable("skill_versions");
            e.HasKey(x => new { x.SkillId, x.VersionNumber });
            e.Property(x => x.Description).HasMaxLength(160);
            e.Property(x => x.Content).HasColumnType("mediumtext");
            e.HasOne(x => x.Skill).WithMany(x => x.Versions).HasForeignKey(x => x.SkillId);
        });
        modelBuilder.Entity<AgentSkill>(e =>
        {
            e.ToTable("agent_skills");
            e.HasKey(x => new { x.AgentId, x.SkillId });
            e.HasOne(x => x.Agent).WithMany().HasForeignKey(x => x.AgentId);
            e.HasOne(x => x.Skill).WithMany().HasForeignKey(x => x.SkillId);
        });

        modelBuilder.Entity<Agent>(e =>
        {
            e.ToTable("agents");
            e.Property(a => a.GitHubGrantHash).HasMaxLength(64);
            e.Property(a => a.AllowWorkflowWrite).HasColumnName("allow_workflow_write").HasDefaultValue(false);
            e.Property(a => a.AllowCrossChatSearch).HasColumnName("allow_cross_chat_search").HasDefaultValue(false);
            e.Property(a => a.AllowCrossChatDelete).HasColumnName("allow_cross_chat_delete").HasDefaultValue(false);
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Role).HasMaxLength(100).IsRequired();
            e.Property(x => x.Model).HasMaxLength(100).IsRequired();
            e.Property(x => x.Provider).HasMaxLength(20).HasDefaultValue("claude");
            e.Property(x => x.ContainerName).HasMaxLength(200).IsRequired();
            e.Property(x => x.PermissionMode).HasMaxLength(50).HasDefaultValue("acceptEdits");
            e.Property(x => x.MaxTurns).HasDefaultValue(50);
            e.Property(x => x.WarmupTimeoutSeconds).HasDefaultValue(WarmupTimeout.DefaultSeconds);
            e.Property(x => x.WorkDir).HasMaxLength(500).HasDefaultValue("/workspace");
            e.Property(x => x.GroupListenMode).HasMaxLength(50).HasDefaultValue("mention");
            e.Property(x => x.ShortName).HasMaxLength(100).HasDefaultValue("");
            e.Property(x => x.Image).HasMaxLength(200);
            e.Property(x => x.CredentialProfile).HasMaxLength(32);
            e.Property(x => x.Effort).HasMaxLength(20);
            e.Property(x => x.CodexSandboxMode).HasMaxLength(30);
            // Not a relationship on purpose — see Agent.OutputStyle.
            e.Property(x => x.OutputStyle).HasMaxLength(100);
            // #382: property renamed, column kept, so there is no migration and rollback reads it.
            e.Property(x => x.LocalBaseUrl).HasColumnName("AnthropicBaseUrl").HasMaxLength(500);
            e.Property(x => x.AutoMemoryEnabled).HasDefaultValue(true);
            e.Property(x => x.JournalEnabled).HasColumnName("journal_enabled").HasDefaultValue(false);
            e.Property(x => x.JournalCrossChatEnabled).HasColumnName("journal_cross_chat_enabled").HasDefaultValue(false);
            e.Property(x => x.ManageAllSchedules).HasColumnName("manage_all_schedules").HasDefaultValue(false);
            // Default ON (#530). An agent saved with chat off stays off: AddAgentChatEnabledMigrationTests
            // saves one through EF against MySQL and reads back false.
            e.Property(x => x.ChatEnabled).HasColumnName("chat_enabled").HasDefaultValue(true);
            e.Property(x => x.HarnessExtra).HasColumnName("harness_extra").HasColumnType("text");
            e.Property(x => x.CanReceiveChatRequests).HasDefaultValue(false);
            e.Property(x => x.RequestReceivedMessage).HasMaxLength(500);
            e.HasIndex(x => x.Name).IsUnique();
            e.HasIndex(x => x.IsEnabled);
        });

        modelBuilder.Entity<AgentTelegramUser>(e =>
        {
            e.ToTable("agent_telegram_users");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.AgentId, x.UserId }).IsUnique();
            e.HasOne(x => x.Agent)
             .WithMany(a => a.TelegramUsers)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentTelegramGroup>(e =>
        {
            e.ToTable("agent_telegram_groups");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.AgentId, x.GroupId }).IsUnique();
            e.HasOne(x => x.Agent)
             .WithMany(a => a.TelegramGroups)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentNetwork>(e =>
        {
            e.ToTable("agent_networks");
            e.HasKey(x => x.Id);
            e.Property(x => x.NetworkName).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.AgentId, x.NetworkName }).IsUnique();
            e.HasOne(x => x.Agent)
             .WithMany(a => a.Networks)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentTool>(e =>
        {
            e.ToTable("agent_tools");
            e.HasKey(x => x.Id);
            e.Property(x => x.ToolName).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.AgentId, x.ToolName }).IsUnique();
            e.HasOne(x => x.Agent)
             .WithMany(a => a.Tools)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentProject>(e =>
        {
            e.ToTable("agent_projects");
            e.HasKey(x => x.Id);
            e.Property(x => x.ProjectName).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.AgentId, x.ProjectName }).IsUnique();
            e.HasOne(x => x.Agent)
             .WithMany(a => a.Projects)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentMcpEndpoint>(e =>
        {
            e.ToTable("agent_mcp_endpoints");
            e.HasKey(x => x.Id);
            e.Property(x => x.McpName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Url).HasMaxLength(500).IsRequired();
            e.Property(x => x.TransportType).HasMaxLength(50).IsRequired();
            e.Property(x => x.HeaderEnvRefsJson).HasColumnType("text");
            e.HasIndex(x => new { x.AgentId, x.McpName }).IsUnique();
            e.HasOne(x => x.Agent)
             .WithMany(a => a.McpEndpoints)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Instruction>(e =>
        {
            e.ToTable("instructions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<InstructionVersion>(e =>
        {
            e.ToTable("instruction_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Content).HasColumnType("longtext").IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.InstructionId, x.VersionNumber }).IsUnique();
            e.HasIndex(x => x.CreatedAt);
            e.HasOne(x => x.Instruction)
             .WithMany(i => i.Versions)
             .HasForeignKey(x => x.InstructionId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentInstruction>(e =>
        {
            e.ToTable("agent_instructions");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.AgentId, x.InstructionId }).IsUnique();
            e.HasIndex(x => new { x.AgentId, x.LoadOrder });
            e.HasOne(x => x.Agent)
             .WithMany(a => a.Instructions)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Instruction)
             .WithMany(i => i.AgentInstructions)
             .HasForeignKey(x => x.InstructionId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentEnvRef>(e =>
        {
            e.ToTable("agent_env_refs");
            e.HasKey(x => x.Id);
            e.Property(x => x.EnvKeyName).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.AgentId, x.EnvKeyName }).IsUnique();
            e.Property(x => x.PlaceholderSha256).HasMaxLength(64);
            e.HasOne(x => x.Agent)
             .WithMany(a => a.EnvRefs)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PushDevice>(e =>
        {
            e.ToTable("push_devices");
            e.HasKey(x => x.Id);
            e.Property(x => x.DeviceId).HasMaxLength(64).IsRequired();
            e.Property(x => x.AuthDeviceId).HasMaxLength(32);
            e.HasIndex(x => x.AuthDeviceId);
            e.Property(x => x.Token).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.DeviceId).IsUnique();
        });

        modelBuilder.Entity<AuthUser>(e =>
        {
            e.ToTable("auth_users");
            e.HasKey(x => x.UserId);
            e.Property(x => x.UserId).HasMaxLength(64);
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Role).HasMaxLength(16).IsRequired().HasDefaultValue(Auth.UserRole.Owner);
            e.Property(x => x.Notes).HasMaxLength(Auth.AuthService.MaxNotesLength);
            e.HasIndex(x => x.TelegramUserId).IsUnique();
        });

        modelBuilder.Entity<AuthUserAgent>(e =>
        {
            e.ToTable("auth_user_agents");
            e.HasKey(x => new { x.UserId, x.AgentName });
            e.Property(x => x.UserId).HasMaxLength(64);
            e.Property(x => x.AgentName).HasMaxLength(100);
            e.HasOne(x => x.User)
             .WithMany()
             .HasForeignKey(x => x.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuthDevice>(e =>
        {
            e.ToTable("auth_devices");
            e.HasKey(x => x.DeviceId);
            e.Property(x => x.DeviceId).HasMaxLength(32);
            e.Property(x => x.UserId).HasMaxLength(64).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(16).IsRequired();
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.SecretHash).HasMaxLength(200).IsRequired();
            e.Property(x => x.EnrollmentId).HasMaxLength(32);
            e.HasIndex(x => x.UserId);
            // A user with devices cannot be deleted out from under them.
            e.HasOne(x => x.User)
             .WithMany()
             .HasForeignKey(x => x.UserId)
             .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AuthEnrollment>(e =>
        {
            e.ToTable("auth_enrollments");
            e.HasKey(x => x.EnrollmentId);
            e.Property(x => x.EnrollmentId).HasMaxLength(32);
            e.Property(x => x.CodeHash).HasMaxLength(200).IsRequired();
            e.Property(x => x.UserId).HasMaxLength(64).IsRequired();
            e.Property(x => x.DeviceName).HasMaxLength(64).IsRequired();
            e.Property(x => x.DeviceId).HasMaxLength(32);
        });

        modelBuilder.Entity<AuthToken>(e =>
        {
            e.ToTable("auth_tokens");
            e.HasKey(x => x.TokenId);
            e.Property(x => x.TokenId).HasMaxLength(32);
            e.Property(x => x.TokenHash).HasMaxLength(200).IsRequired();
            e.Property(x => x.DeviceId).HasMaxLength(32).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(16).IsRequired();
            e.HasIndex(x => x.DeviceId);
            e.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<SecretBinding>(e =>
        {
            e.ToTable("secret_bindings");
            e.HasKey(x => x.Id);
            e.Property(x => x.EnvKeyName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(16).IsRequired().HasDefaultValue(Fleet.Shared.SecretBindingRules.KindStatic);
            e.Property(x => x.Hosts).HasMaxLength(2048).IsRequired();
            e.Property(x => x.HeaderName).HasMaxLength(128).IsRequired().HasDefaultValue(Fleet.Shared.SecretBindingRules.DefaultHeader);
            e.Property(x => x.ExposeAs).HasMaxLength(1024);
            e.Property(x => x.AppIdEnvKey).HasMaxLength(200);
            e.Property(x => x.AgentAttachable).HasDefaultValue(false);
            e.Property(x => x.SshKnownHosts).HasColumnType("text");
            e.Ignore(x => x.HostList);
            e.Ignore(x => x.ExposeAsList);
            e.Ignore(x => x.KnownHostList);
            e.HasIndex(x => x.EnvKeyName).IsUnique();
        });

        // Project Context tables
        modelBuilder.Entity<ProjectContext>(e =>
        {
            e.ToTable("project_contexts");
            e.Property(p => p.Description).HasMaxLength(500);
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<ProjectContextVersion>(e =>
        {
            e.ToTable("project_context_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Content).HasColumnType("longtext").IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(100);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.HasIndex(x => new { x.ProjectContextId, x.VersionNumber }).IsUnique();
            e.HasIndex(x => x.CreatedAt);
            e.HasOne(x => x.ProjectContext)
             .WithMany(p => p.Versions)
             .HasForeignKey(x => x.ProjectContextId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProjectRepository>(e =>
        {
            e.ToTable("project_repositories");
            e.HasKey(r => new { r.ProjectId, r.RepositoryId });
            e.HasOne(r => r.Project).WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.Repository).WithMany().HasForeignKey(r => r.RepositoryId).OnDelete(DeleteBehavior.Cascade);
        });

        // Repositories table
        modelBuilder.Entity<Repository>(e =>
        {
            e.ToTable("repositories");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.FullName).HasMaxLength(200).IsRequired();
            e.Property(x => x.IsActive).HasDefaultValue(true);
            e.HasIndex(x => x.Name).IsUnique();
            e.HasIndex(x => x.FullName).IsUnique();
        });

        // Universal Workflow Engine tables
        modelBuilder.Entity<WorkflowDefinition>(e =>
        {
            e.ToTable("workflow_definitions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Namespace).HasMaxLength(50).IsRequired();
            e.Property(x => x.TaskQueue).HasMaxLength(50).IsRequired();
            e.Property(x => x.Description).HasColumnType("text");
            e.Property(x => x.Definition).HasColumnType("json").IsRequired();
            e.Property(x => x.Version).HasDefaultValue(1);
            e.Property(x => x.IsActive).HasDefaultValue(true);
            e.Property(x => x.CreatedBy).HasMaxLength(50);
            e.HasIndex(x => x.Name).IsUnique();
            e.HasIndex(x => x.IsActive);
        });

        modelBuilder.Entity<WorkflowDefinitionVersion>(e =>
        {
            e.ToTable("workflow_definition_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Definition).HasColumnType("json").IsRequired();
            e.Property(x => x.Reason).HasColumnType("text");
            e.Property(x => x.CreatedBy).HasMaxLength(50);
            e.HasIndex(x => new { x.WorkflowDefinitionId, x.Version }).IsUnique();
            e.HasOne(x => x.WorkflowDefinition)
             .WithMany(d => d.Versions)
             .HasForeignKey(x => x.WorkflowDefinitionId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CredentialFile>(e =>
        {
            e.ToTable("credential_files");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Type).HasMaxLength(50).HasDefaultValue("generic");
            e.Property(x => x.FileName).HasMaxLength(500).IsRequired();
            e.Property(x => x.FilePath).HasMaxLength(1000).IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<AgentCredentialMount>(e =>
        {
            e.ToTable("agent_credential_mounts");
            e.HasKey(x => x.Id);
            e.Property(x => x.MountPath).HasMaxLength(500).IsRequired();
            e.Property(x => x.Mode).HasMaxLength(20).HasDefaultValue("ro");
            e.HasIndex(x => new { x.AgentId, x.CredentialFileId, x.MountPath }).IsUnique();
            e.HasOne(x => x.Agent)
             .WithMany(a => a.CredentialMounts)
             .HasForeignKey(x => x.AgentId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.CredentialFile)
             .WithMany(f => f.Mounts)
             .HasForeignKey(x => x.CredentialFileId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CredentialsAudit>(e =>
        {
            e.ToTable("credentials_audit");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.KeyName).HasMaxLength(255).IsRequired();
            e.Property(x => x.Actor).HasMaxLength(255).HasDefaultValue("CEO");
            e.HasIndex(x => x.ChangedAt);
        });

        modelBuilder.Entity<AgentProjectAccess>(e =>
        {
            e.ToTable("agent_project_access");
            e.HasKey(x => new { x.AgentName, x.Project });
            e.Property(x => x.AgentName).HasMaxLength(100).IsRequired();
            e.Property(x => x.Project).HasMaxLength(100).IsRequired();
            e.Property(x => x.Source).HasMaxLength(20).IsRequired()
                .HasDefaultValue(AgentProjectAccessSource.Manual);
            e.HasIndex(x => x.AgentName);
        });

        modelBuilder.Entity<WidgetCardEntity>(e =>
        {
            e.ToTable("widget_cards");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.Title).HasMaxLength(60);
            e.Property(x => x.Subtitle).HasMaxLength(80);
            e.Property(x => x.Accent).HasMaxLength(7);
            e.Property(x => x.Icon).HasMaxLength(40);
            e.Property(x => x.Layout).HasMaxLength(8);
            e.Property(x => x.CreatedByAgent).HasMaxLength(100);
            e.Property(x => x.PayloadJson).HasColumnType("text");
            e.Property(x => x.PinnedOnDashboard).HasDefaultValue(false);
            e.Property(x => x.DashboardOrder).HasDefaultValue(0);
            e.Property(x => x.RefreshPrompt).HasMaxLength(500);
            e.Property(x => x.RefreshAgent).HasMaxLength(64);
        });

        modelBuilder.Entity<OutputStyle>(e =>
        {
            e.ToTable("output_styles");
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Body).HasColumnType("longtext").IsRequired();
            e.Property(x => x.Description).HasMaxLength(500);
        });

        modelBuilder.Entity<ActivityItem>(e =>
        {
            e.ToTable("activity_items");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.ItemKey).HasColumnName("item_key").HasMaxLength(255);
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(8);
            e.Property(x => x.Origin).HasColumnName("origin").HasMaxLength(16);
            e.Property(x => x.Agent).HasColumnName("agent").HasMaxLength(100);
            e.Property(x => x.Sender).HasColumnName("sender").HasMaxLength(100);
            e.Property(x => x.Title).HasColumnName("title").HasMaxLength(300);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(16);
            e.Property(x => x.LastStep).HasColumnName("last_step").HasMaxLength(200);
            e.Property(x => x.StepCount).HasColumnName("step_count");
            e.Property(x => x.Rev).HasColumnName("rev");
            // Together at most 250 characters, so a run's item_key always fits.
            e.Property(x => x.Namespace).HasColumnName("namespace").HasMaxLength(200);
            e.Property(x => x.RunId).HasColumnName("run_id").HasMaxLength(50);
            e.Property(x => x.WorkflowId).HasColumnName("workflow_id").HasMaxLength(1000);
            e.Property(x => x.StartedAt).HasColumnName("started_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.Property(x => x.EndedAt).HasColumnName("ended_at");
            e.HasIndex(x => x.ItemKey).IsUnique();
            e.HasIndex(x => new { x.Status, x.Id });
            e.HasIndex(x => new { x.Origin, x.Id });
            e.HasIndex(x => new { x.Agent, x.Id });
            e.HasIndex(x => new { x.Namespace, x.RunId, x.Id });
            e.HasIndex(x => x.EndedAt);
        });

        modelBuilder.Entity<ActivityStep>(e =>
        {
            e.ToTable("activity_steps");
            e.HasKey(x => new { x.ItemId, x.Seq });
            e.Property(x => x.ItemId).HasColumnName("item_id");
            e.Property(x => x.Seq).HasColumnName("seq").ValueGeneratedNever();
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16);
            e.Property(x => x.Text).HasColumnName("text").HasColumnType("text");
            e.Property(x => x.Truncated).HasColumnName("truncated");
            e.Property(x => x.At).HasColumnName("at");
            e.HasIndex(x => new { x.At, x.ItemId, x.Seq }).HasDatabaseName("IX_activity_steps_at_item_seq");
            e.HasOne(x => x.Item).WithMany(x => x.Steps).HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Avatar>(e =>
        {
            e.ToTable("avatars");
            e.HasKey(x => new { x.OwnerKind, x.OwnerId });
            e.Property(x => x.OwnerKind).HasColumnName("owner_kind").HasMaxLength(16);
            e.Property(x => x.OwnerId).HasColumnName("owner_id").HasMaxLength(128);
            e.Property(x => x.ContentType).HasColumnName("content_type").HasMaxLength(32);
            e.Property(x => x.Sha256).HasColumnName("sha256").HasColumnType("char(64)");
            e.Property(x => x.Data).HasColumnName("data").HasColumnType("mediumblob");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
    }
}

public class OrchestratorDbContextFactory : IDesignTimeDbContextFactory<OrchestratorDbContext>
{
    public OrchestratorDbContext CreateDbContext(string[] args)
    {
        var cs = "Server=localhost;Port=3306;Database=fleet_orchestrator;User=fleet;Password=fleetpass;";
        var opts = new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseMySql(cs, new MySqlServerVersion(new Version(8, 0, 0)))
            .Options;
        return new OrchestratorDbContext(opts);
    }
}
