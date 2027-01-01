using InfiniteGPU.Backend.Features.Acquisition;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using InfiniteGPU.Backend.Data.Entities;
using TaskEntity = InfiniteGPU.Backend.Data.Entities.Task;

namespace InfiniteGPU.Backend.Data;

public class AppDbContext : IdentityDbContext<ApplicationUser>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<AcquisitionSession> AcquisitionSessions { get; set; }
    public DbSet<AcquisitionTouchpoint> AcquisitionTouchpoints { get; set; }
    public DbSet<AcquisitionEvent> AcquisitionEvents { get; set; }
    internal DbSet<RegistrationChallenge> RegistrationChallenges => Set<RegistrationChallenge>();
    public DbSet<NewsletterRegistration> NewsletterRegistrations { get; set; }
    public DbSet<ReviewRequest> ReviewRequests { get; set; }
    public DbSet<StudioConversation> StudioConversations { get; set; }
    public DbSet<StudioTurn> StudioTurns { get; set; }
    public DbSet<RequestTemplate> RequestTemplates { get; set; }
    public DbSet<TemplateVersion> TemplateVersions { get; set; }
    public DbSet<TemplateUpload> TemplateUploads { get; set; }
    public DbSet<TaskItem> TaskItems { get; set; }
    public DbSet<TaskEntity> Tasks { get; set; }
    public DbSet<RegionSession> RegionSessions { get; set; }
    public DbSet<Subtask> Subtasks { get; set; }
    public DbSet<Payment> Payments { get; set; }
    public DbSet<Earning> Earnings { get; set; }
    public DbSet<Withdrawal> Withdrawals { get; set; }
    public DbSet<Settlement> Settlements { get; set; }
    public DbSet<Device> Devices { get; set; }
    public DbSet<ApiKey> ApiKeys { get; set; }
    public DbSet<SubtaskTimelineEvent> SubtaskTimelineEvents { get; set; }
    public DbSet<DeviceModelCache> DeviceModelCaches { get; set; }
    public DbSet<ExecutionPlan> ExecutionPlans { get; set; }
    public DbSet<ExecutionStage> ExecutionStages { get; set; }
    public DbSet<ExecutionLease> ExecutionLeases { get; set; }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<AcquisitionSession>(entity =>
        {
            entity.ToTable("AcquisitionSession");
            entity.HasIndex(x => x.BrowserHash).IsUnique();
            entity.HasIndex(x => x.CodeHash).IsUnique();
            entity.HasIndex(x => x.ExpiresUtc);
            entity.HasOne<ApplicationUser>().WithOne().HasForeignKey<AcquisitionSession>(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Touchpoints).WithOne().HasForeignKey(x => x.SessionId);
            entity.HasMany(x => x.Events).WithOne().HasForeignKey(x => x.SessionId);
        });
        builder.Entity<AcquisitionEvent>().ToTable("AcquisitionEvent")
            .HasIndex(x => new { x.SessionId, x.Name }).IsUnique();
        builder.Entity<AcquisitionTouchpoint>().ToTable("AcquisitionTouchpoint")
            .HasIndex(x => new { x.SessionId, x.ArrivedUtc });

        builder.Entity<RegistrationChallenge>(entity =>
        {
            entity.ToTable("RegistrationChallenges");
            entity.HasKey(r => r.AddressHash);
            entity.Property(r => r.AddressHash).HasColumnType("binary(32)");
            entity.Property(r => r.ProtectedCode).HasMaxLength(512);
            entity.HasIndex(r => r.ExpiresUtc);
        });
        builder.Entity<NewsletterRegistration>(entity =>
        {
            entity.HasKey(r => r.UserId);
            entity.HasOne(r => r.User).WithOne(u => u.NewsletterRegistration)
                .HasForeignKey<NewsletterRegistration>(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(r => new { r.NextAttemptUtc, r.UserId })
                .HasFilter("[NextAttemptUtc] IS NOT NULL")
                .IncludeProperties(r => new { r.Attempts, r.ConsentUtc, r.InitialContactId });
            entity.HasIndex(r => r.InitialContactId).IsUnique().HasFilter("[InitialContactId] IS NOT NULL");
        });

        builder.Entity<RequestTemplate>(entity =>
        {
            entity.HasIndex(t => new { t.UserId, t.UpdatedAtUtc, t.Id });
            entity.HasIndex(t => new { t.ApiKeyId, t.State });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApiKey>().WithMany().HasForeignKey(t => t.ApiKeyId).OnDelete(DeleteBehavior.Restrict);
            entity.HasMany(t => t.Versions).WithOne().HasForeignKey(v => v.TemplateId);
        });
        builder.Entity<StudioConversation>(entity =>
        {
            entity.HasOne(c => c.Studio).WithMany().HasForeignKey(c => c.TemplateId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(c => new { c.TemplateId, c.Archived, c.UpdatedAtUtc });
        });
        builder.Entity<StudioTurn>(entity =>
        {
            entity.HasKey(t => new { t.ConversationId, t.RequestId });
            entity.HasIndex(t => new { t.ConversationId, t.Position }).IsUnique();
            entity.HasIndex(t => t.TaskId).IsUnique();
            entity.HasOne(t => t.LatestTask).WithMany().HasForeignKey(t => t.LatestTaskId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(t => t.Task).WithMany().HasForeignKey(t => t.TaskId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<TemplateVersion>().HasKey(t => new { t.TemplateId, t.Version });
        builder.Entity<TemplateUpload>().HasIndex(t => new { t.TaskId, t.ExpiresUtc });
        builder.Entity<TaskItem>(entity =>
        {
            entity.HasKey(i => new { i.TaskId, i.Position });
            entity.HasIndex(i => new { i.LegacyTemplateId, i.RequestId }).IsUnique()
                .HasFilter("[LegacyTemplateId] IS NOT NULL AND [RequestId] IS NOT NULL");
            entity.HasIndex(i => i.PublicId).IsUnique().HasFilter("[PublicId] IS NOT NULL");
            entity.HasIndex(i => i.ResultSubtaskId).HasFilter("[ResultSubtaskId] IS NOT NULL");
        });
        builder.Entity<ReviewRequest>(entity =>
        {
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(r => new { r.UserId, r.Kind, r.TaskId }).IsUnique().HasFilter("[ResolvedAtUtc] IS NULL");
            entity.HasIndex(r => new { r.RequestedAtUtc, r.Id }).HasFilter("[ResolvedAtUtc] IS NULL");
            entity.HasIndex(r => new { r.NextAttemptUtc, r.Id })
                .HasFilter("[ResolvedAtUtc] IS NULL AND [ApprovedAtUtc] IS NOT NULL AND [Kind] = 1");
            entity.ToTable(t => t.HasCheckConstraint("CK_ReviewRequests_Target",
                "([Kind] = 1 AND [TaskId] IS NULL) OR ([Kind] = 2 AND [TaskId] IS NOT NULL)"));
        });

        builder.Entity<RegionSession>(entity =>
        {
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.UserId);
            entity.Property(s => s.ScopeSha256).HasMaxLength(64).IsUnicode(false);
            entity.Property(s => s.ReservedUsd).HasPrecision(28, 12);
            entity.HasIndex(s => new { s.UserId, s.ExpiresAtUtc }).IncludeProperties(s => new { s.ReservedUsd, s.ClosedAtUtc });
            entity.HasIndex(s => new { s.ExpiresAtUtc, s.Id });
            entity.HasIndex(s => s.LastTaskId).IsUnique().HasFilter("[LastTaskId] IS NOT NULL");
        });

        builder.Entity<TaskEntity>(entity =>
        {
            entity.Property(t => t.Mixed).HasDefaultValue(false);
            entity.Property(t => t.Personal).HasDefaultValue(false);
            entity.ToTable(t => t.HasCheckConstraint("CK_Tasks_Personal",
                "([Mixed] = 0 OR ([Personal] = 0 AND [PricingJson] IS NOT NULL)) AND " +
                "([Personal] = 0 OR ([PricingJson] IS NOT NULL AND [EstimatedCost] = 0 AND " +
                "([ChargedUsd] IS NULL OR [ChargedUsd] = 0) AND ([BillingKeyId] IS NULL OR [TemplateId] IS NOT NULL) AND [FillBindingsViaApi] = 0))"));
            entity.HasMany(t => t.Items).WithOne().HasForeignKey(i => i.TaskId);
            entity.HasIndex(t => t.ReplayKey).IsUnique().HasFilter("[ReplayKey] IS NOT NULL");
            entity.HasIndex(t => new { t.ToolRootId, t.CreatedAt, t.Id })
                .HasFilter("[ToolRootId] IS NOT NULL").IncludeProperties(t => new { t.UserId, t.ChargedUsd, t.Status });
            entity.HasIndex(t => new { t.TemplateId, t.UserId, t.CreatedAt, t.Id })
                .HasFilter("[TemplateId] IS NOT NULL")
                .IncludeProperties(t => new { t.Status, t.BillingKeyId });
            entity.HasIndex(t => new { t.UserId, t.Status }).IncludeProperties(t => t.EstimatedCost);
            entity.HasIndex(t => new { t.BillingKeyId, t.CreatedAt })
                .IncludeProperties(t => new { t.Status, t.EstimatedCost, t.ChargedUsd, t.TemplateId })
                .HasFilter("[BillingKeyId] IS NOT NULL");
            entity.HasIndex(e => new { e.UserId, e.CreatedAt, e.Id });
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.OnnxModelBlobUri);
            entity.HasIndex(e => e.LastProgressAtUtc);
            entity.HasIndex(e => e.LastHeartbeatAtUtc);
            entity.Property(e => e.CompletionPercent)
                .HasColumnType("decimal(5,2)")
                .HasDefaultValue(0m);
            entity.Property(e => e.ResourceSafetyFactor)
                .HasColumnType("decimal(4,3)")
                .HasDefaultValue(0.80m);
            entity.Property(e => e.RowVersion)
                .IsRowVersion();
            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasMany(e => e.Subtasks)
                .WithOne(s => s.Task)
                .HasForeignKey(s => s.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(e => e.Withdrawals)
                .WithOne(w => w.Task)
                .HasForeignKey(w => w.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.OwnsMany(e => e.InferenceBindings, navigationBuilder =>
            {
                navigationBuilder.ToTable("TaskInferenceBindings");
                navigationBuilder.WithOwner().HasForeignKey("TaskId");
                navigationBuilder.Property<Guid>("Id");
                navigationBuilder.HasKey("Id");
                navigationBuilder.Property(b => b.TensorName).HasMaxLength(256);
                navigationBuilder.Property(b => b.Payload).HasColumnType("nvarchar(max)");
                navigationBuilder.Property(b => b.FileUrl).HasMaxLength(2048);
                navigationBuilder.Property(b => b.PayloadType);
            });

            entity.OwnsMany(e => e.OutputBindings, navigationBuilder =>
            {
                navigationBuilder.ToTable("TaskOutputBindings");
                navigationBuilder.WithOwner().HasForeignKey("TaskId");
                navigationBuilder.Property<Guid>("Id");
                navigationBuilder.HasKey("Id");
                navigationBuilder.Property(b => b.TensorName).HasMaxLength(256);
                navigationBuilder.Property(b => b.PayloadType); 
                navigationBuilder.Property(b => b.FileUrl).HasMaxLength(2048);
                navigationBuilder.Property(b => b.FileFormat);
            });
        });

        builder.Entity<ApiKey>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Prefix }).IsUnique();
            entity.HasIndex(e => new { e.UserId, e.CreatedAtUtc, e.Id }).IsDescending(false, true, false);
            entity.HasIndex(e => e.RotatedFromId).HasFilter("[RotatedFromId] IS NOT NULL AND [IsActive] = 1");
            entity.HasIndex(e => e.Key).IsUnique();
            entity.Property(e => e.UserId).HasMaxLength(450);
            entity.Property(e => e.Prefix).HasMaxLength(16);
            entity.Property(e => e.Description).HasMaxLength(256);
            entity.Property(e => e.Key).HasMaxLength(128);
            entity.Property(e => e.CreatedAtUtc).HasColumnType("datetime2");
            entity.Property(e => e.LastUsedAtUtc).HasColumnType("datetime2");
            entity.HasOne(e => e.User)
                .WithMany(u => u.ApiKeys)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Device>(entity =>
        {
            entity.Property(d => d.PersonalOnly).HasDefaultValue(false);
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.DeviceIdentifier, e.ProviderUserId }).IsUnique();
            entity.HasIndex(e => e.ProviderUserId);
            entity.Property(e => e.DeviceIdentifier)
                .HasMaxLength(128);
            entity.Property(e => e.DisplayName)
                .HasMaxLength(256);
            entity.Property(e => e.LastConnectionId)
                .HasMaxLength(128);
            entity.Property(e => e.CreatedAtUtc)
                .HasDefaultValueSql("SYSUTCDATETIME()");
            entity.Property(e => e.LastConnectedAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.LastDisconnectedAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.LastSeenAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.CapabilitiesMeasuredAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.MaxConcurrentTasks)
                .HasDefaultValue(1);
            entity.Property(e => e.HardwareCapabilitiesJson)
                .HasColumnType("nvarchar(max)");
            entity.Property(e => e.ExecutionProvider)
                .HasMaxLength(128);
            entity.HasOne(e => e.Provider)
                .WithMany()
                .HasForeignKey(e => e.ProviderUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DeviceModelCache>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.DeviceId, e.ModelUrl })
                .IsUnique();
            entity.Property(e => e.ModelUrl)
                .HasMaxLength(2048);
            entity.Property(e => e.CachedAtUtc)
                .HasColumnType("datetime2")
                .HasDefaultValueSql("SYSUTCDATETIME()");
            entity.Property(e => e.LastAccessedAtUtc)
                .HasColumnType("datetime2");
            entity.HasOne(e => e.Device)
                .WithMany(d => d.CachedModels)
                .HasForeignKey(e => e.DeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Subtask>(entity =>
        {
            // A superseded assignment remains queryable for the timeline, outside the active plan.
            entity.HasQueryFilter(s => s.ReplacedById == null);
            entity.HasIndex(s => s.PendingActivationId).HasFilter("[PendingActivationId] IS NOT NULL");
            entity.HasIndex(e => new { e.TaskId, e.CreatedAt, e.Id })
                .IncludeProperties(e => new { e.DurationSeconds, e.Status });
            entity.HasIndex(e => new { e.Status, e.CompletedAt }).IncludeProperties(e => e.CostUsd);
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TaskId);
            entity.HasIndex(e => e.AssignedProviderId);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.RequiresReassignment);
            entity.HasIndex(e => e.NextHeartbeatDueAtUtc);
            entity.HasIndex(e => e.DeviceId);
            entity.HasIndex(e => e.BatchGroupId);
            entity.HasIndex(e => new { e.BatchGroupId, e.ShardIndex, e.Status })
                .HasFilter("[BatchGroupId] IS NOT NULL");
            entity.HasIndex(e => new { e.Status, e.RequiresReassignment, e.CreatedAt, e.Id })
                .IsDescending(false, true, false, false);
            entity.HasIndex(e => new { e.ExecutionStageId, e.BatchGroupId, e.ShardIndex })
                .IsUnique().HasFilter("[ExecutionStageId] IS NOT NULL AND [BatchGroupId] IS NOT NULL AND [ReplacedById] IS NULL");
            entity.HasIndex(e => new { e.TaskId, e.ClientRequestId })
                .IsUnique()
                .HasFilter("[ClientRequestId] IS NOT NULL AND [ReplacedById] IS NULL");
            entity.Property(e => e.OnnxModelBlobUri)
                .HasMaxLength(2048);
            entity.Property(e => e.FailureReason)
                .HasMaxLength(2048);
            entity.Property(e => e.ClientRequestId)
                .HasMaxLength(128);
            entity.Property(e => e.ResourceSafetyFactor)
                .HasColumnType("decimal(4,3)")
                .HasDefaultValue(0.80m);
            entity.Property(e => e.RowVersion)
                .IsRowVersion();
            entity.HasOne(e => e.Task)
                .WithMany(t => t.Subtasks)
                .HasForeignKey(e => e.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.AssignedProvider)
                .WithMany()
                .HasForeignKey(e => e.AssignedProviderId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Device)
                .WithMany(d => d.Subtasks)
                .HasForeignKey(e => e.DeviceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.ExecutionStage)
                .WithMany(e => e.Attempts)
                .HasForeignKey(e => e.ExecutionStageId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ExecutionPlan>(entity =>
        {
            entity.HasIndex(e => e.TaskId);
            entity.HasOne(e => e.Task).WithMany(e => e.ExecutionPlans)
                .HasForeignKey(e => e.TaskId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ExecutionStage>(entity =>
        {
            entity.HasIndex(e => new { e.ExecutionPlanId, e.Index }).IsUnique();
            entity.HasOne(e => e.ExecutionPlan).WithMany(e => e.Stages)
                .HasForeignKey(e => e.ExecutionPlanId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ExecutionLease>(entity =>
        {
            entity.HasIndex(e => e.SubtaskId).IsUnique().HasFilter("[ReleasedAtUtc] IS NULL");
            entity.HasIndex(e => new { e.SubtaskId, e.AcquiredAtUtc, e.ReleasedAtUtc, e.Id })
                .IsDescending(false, true, true, true).HasFilter("[ReleasedAtUtc] IS NOT NULL")
                .IncludeProperties(e => new { e.DeviceId, e.ProviderUserId });
            entity.HasIndex(e => e.ExpiresAtUtc).HasFilter("[ReleasedAtUtc] IS NULL");
            entity.HasIndex(e => new { e.DeviceId, e.ExpiresAtUtc });
            entity.HasOne(e => e.Subtask).WithMany(e => e.ExecutionLeases)
                .HasForeignKey(e => e.SubtaskId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Device).WithMany()
                .HasForeignKey(e => e.DeviceId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Payment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UserId)
                .HasMaxLength(450);
            entity.Property(e => e.Amount)
                .HasColumnType("decimal(18,6)");
            entity.Property(e => e.RefundedAmount).HasColumnType("decimal(18,6)").HasDefaultValue(0m);
            entity.Property(e => e.CreatedAtUtc)
                .HasColumnType("datetime2")
                .HasDefaultValueSql("SYSUTCDATETIME()");
            entity.Property(e => e.UpdatedAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.SettledAtUtc)
                .HasColumnType("datetime2");
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.CreatedAtUtc);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.StripeId).IsUnique()
                .HasFilter("[StripeId] IS NOT NULL AND [StripeId] <> N''");
            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<SubtaskTimelineEvent>(entity =>
        {
            entity.HasIndex(e => new { e.SubtaskId, e.CreatedAtUtc, e.Id });
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.SubtaskId);
            entity.HasIndex(e => e.EventType);
            entity.Property(e => e.EventType)
                .HasMaxLength(128);
            entity.Property(e => e.Message)
                .HasMaxLength(2048);
            entity.Property(e => e.MetadataJson)
                .HasColumnType("nvarchar(max)");
            entity.Property(e => e.CreatedAtUtc)
                .HasDefaultValueSql("SYSUTCDATETIME()");
            entity.HasOne(e => e.Subtask)
                .WithMany(s => s.TimelineEvents)
                .HasForeignKey(e => e.SubtaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Earning>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount)
                .HasColumnType("decimal(28,12)");
            entity.Property(e => e.CreatedAtUtc)
                .HasColumnType("datetime2")
                .HasDefaultValueSql("SYSUTCDATETIME()");
            entity.Property(e => e.UpdatedAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.PaidAtUtc)
                .HasColumnType("datetime2");
            entity.HasIndex(e => e.CreatedAtUtc);
            entity.HasIndex(e => e.ProviderUserId);
            entity.HasIndex(e => e.TaskId);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.SubtaskId);
            entity.HasOne(e => e.Provider)
                .WithMany()
                .HasForeignKey(e => e.ProviderUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Task)
                .WithMany()
                .HasForeignKey(e => e.TaskId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Subtask)
                .WithMany(s => s.Earnings)
                .HasForeignKey(e => e.SubtaskId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Withdrawal>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount)
                .HasColumnType("decimal(28,12)");
            entity.Property(e => e.CreatedAtUtc)
                .HasColumnType("datetime2")
                .HasDefaultValueSql("SYSUTCDATETIME()");
            entity.Property(e => e.UpdatedAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.SettledAtUtc)
                .HasColumnType("datetime2");
            entity.HasIndex(e => e.CreatedAtUtc);
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.RequestorUserId);
            entity.HasIndex(e => new { e.RequestorUserId, e.Status, e.SettledAtUtc }).IncludeProperties(e => e.Amount);
            entity.HasIndex(e => e.TaskId);
            entity.HasIndex(e => e.SubtaskId);
            entity.HasOne(e => e.Requestor)
                .WithMany()
                .HasForeignKey(e => e.RequestorUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Task)
                .WithMany(t => t.Withdrawals)
                .HasForeignKey(e => e.TaskId)
                .OnDelete(DeleteBehavior.NoAction);
            entity.HasOne(e => e.Subtask)
                .WithMany(s => s.Withdrawals)
                .HasForeignKey(e => e.SubtaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ApplicationUser>(entity =>
        {
            entity.HasIndex(e => e.IsActive);
            entity.Property(e => e.Balance)
                .HasColumnType("decimal(28,12)")
                .HasDefaultValue(0m);
            
            // Configure UserAddress as an owned entity (stored in same table with prefixed columns)
            entity.OwnsOne(e => e.Address, addressBuilder =>
            {
                addressBuilder.Property(a => a.Line1).HasColumnName("Address_Line1");
                addressBuilder.Property(a => a.Line2).HasColumnName("Address_Line2");
                addressBuilder.Property(a => a.City).HasColumnName("Address_City");
                addressBuilder.Property(a => a.State).HasColumnName("Address_State");
                addressBuilder.Property(a => a.PostalCode).HasColumnName("Address_PostalCode");
                addressBuilder.Property(a => a.Country).HasColumnName("Address_Country");
            });
        });

        builder.Entity<Settlement>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount)
                .HasColumnType("decimal(18,6)");
            entity.Property(e => e.BankAccountDetails)
                .HasMaxLength(1024);
            entity.Property(e => e.StripeTransferId)
                .HasMaxLength(256);
            entity.Property(e => e.FundingTransferId).HasMaxLength(128);
            entity.Property(e => e.ConnectedAccountId).HasMaxLength(128);
            entity.Property(e => e.ReservedAtUtc).HasColumnType("datetime2");
            entity.Property(e => e.ReleasedAtUtc).HasColumnType("datetime2");
            entity.HasIndex(e => e.StripeTransferId).IsUnique()
                .HasFilter("[StripeTransferId] IS NOT NULL AND [StripeTransferId] <> N''");
            entity.HasIndex(e => e.FundingTransferId).IsUnique()
                .HasFilter("[FundingTransferId] IS NOT NULL");
            entity.HasIndex(e => new { e.UserId, e.Status, e.CreatedAtUtc });
            entity.Property(e => e.FailureReason)
                .HasMaxLength(2048);
            entity.Property(e => e.CreatedAtUtc)
                .HasColumnType("datetime2")
                .HasDefaultValueSql("SYSUTCDATETIME()");
            entity.Property(e => e.UpdatedAtUtc)
                .HasColumnType("datetime2");
            entity.Property(e => e.CompletedAtUtc)
                .HasColumnType("datetime2");
            entity.HasIndex(e => e.CreatedAtUtc);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.Status);
            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
