using Microsoft.EntityFrameworkCore;
namespace Supermarket.Infrastructure.Persistence.Scaffolded;

public partial class AppDbContext
{
    partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StaffingRequirement>(entity =>
        {
            entity.ToTable("StaffingRequirement");
            entity.HasIndex(e => new { e.WorkDate, e.ShiftId, e.ZoneId, e.SpecialtyId }, "UX_StaffingRequirement_Slot")
                .IsUnique()
                .HasFilter("([status]='APPROVED')");

            entity.HasIndex(e => new { e.RecommendationId, e.WorkDate, e.ShiftId }, "UX_StaffingRequirement_Source")
                .IsUnique()
                .HasFilter("([status]='APPROVED')");

            entity.Property(e => e.StaffingRequirementId)
                .ValueGeneratedNever()
                .HasColumnName("staffing_requirement_id");
            entity.Property(e => e.ApprovedAt)
                .HasPrecision(3)
                .HasColumnName("approved_at");
            entity.Property(e => e.ApprovedBy).HasColumnName("approved_by");
            entity.Property(e => e.RecommendationId).HasColumnName("recommendation_id");
            entity.Property(e => e.RequiredStaff).HasColumnName("required_staff");
            entity.Property(e => e.ShiftId).HasColumnName("shift_id");
            entity.Property(e => e.SpecialtyId).HasColumnName("specialty_id");
            entity.Property(e => e.Status)
                .HasMaxLength(12)
                .IsUnicode(false)
                .HasColumnName("status");
            entity.Property(e => e.WorkDate).HasColumnName("work_date");
            entity.Property(e => e.ZoneId).HasColumnName("zone_id");
        });

        modelBuilder.Entity<IncidentTypeTaskType>(entity =>
        {
            entity.ToTable("IncidentTypeTaskType");
            entity.HasKey(m => new { m.IncidentTypeId, m.TaskTypeId });
            entity.Property(m => m.IncidentTypeId).HasColumnName("incident_type_id");
            entity.Property(m => m.TaskTypeId).HasColumnName("task_type_id");
            entity.HasOne<IncidentType>().WithMany().HasForeignKey(m => m.IncidentTypeId).OnDelete(DeleteBehavior.NoAction);
            entity.HasOne<TaskType>().WithMany().HasForeignKey(m => m.TaskTypeId).OnDelete(DeleteBehavior.NoAction);
        });
        modelBuilder.Entity<OperationalEventTypeTaskType>(entity =>
        {
            entity.ToTable("OperationalEventTypeTaskType");
            entity.HasKey(m => new { m.EventTypeId, m.TaskTypeId });
            entity.Property(m => m.EventTypeId).HasColumnName("event_type_id");
            entity.Property(m => m.TaskTypeId).HasColumnName("task_type_id");
            entity.HasOne<OperationalEventType>().WithMany().HasForeignKey(m => m.EventTypeId).OnDelete(DeleteBehavior.NoAction);
            entity.HasOne<TaskType>().WithMany().HasForeignKey(m => m.TaskTypeId).OnDelete(DeleteBehavior.NoAction);
        });

        // V35: the task type is a real reference, no longer a code inside JSON.
        modelBuilder.Entity<SlapolicyAction>(entity =>
        {
            entity.Property(a => a.TaskTypeId).HasColumnName("task_type_id");
            entity.HasIndex(a => a.TaskTypeId, "IX_SLAPolicyAction_TaskTypeId").HasFilter("([task_type_id] IS NOT NULL)");
            entity.HasOne<TaskType>().WithMany().HasForeignKey(a => a.TaskTypeId)
                .OnDelete(DeleteBehavior.NoAction).HasConstraintName("FK_SLAPolicyAction_TaskType");
        });
        modelBuilder.Entity<StaffReportTaskType>(entity =>
        {
            entity.ToTable("StaffReportTaskType");
            entity.HasKey(m => new { m.ReportId, m.TaskTypeId });
            entity.Property(m => m.ReportId).HasColumnName("report_id");
            entity.Property(m => m.TaskTypeId).HasColumnName("task_type_id");
            entity.HasOne<StaffReport>().WithMany().HasForeignKey(m => m.ReportId).OnDelete(DeleteBehavior.NoAction);
            entity.HasOne<TaskType>().WithMany().HasForeignKey(m => m.TaskTypeId).OnDelete(DeleteBehavior.NoAction);
        });

        // V30 adds incident targets to the existing MonitoringRule without a detector selector.
        modelBuilder.Entity<MonitoringRule>(entity =>
        {
            entity.Property(e => e.IncidentTypeId).HasColumnName("incident_type_id");
            entity.HasIndex(e => new { e.ConfigId, e.IncidentTypeId }, "UX_MonitoringRule_Config_IncidentType")
                .IsUnique().HasFilter("([outcome_type]=N'INCIDENT' AND [incident_type_id] IS NOT NULL)");
            entity.HasOne<IncidentType>().WithMany().HasForeignKey(e => e.IncidentTypeId)
                .OnDelete(DeleteBehavior.NoAction).HasConstraintName("FK_MonitoringRule_IncidentType");
        });

        // V31: Admin-maintained objects sent to the AI as obstruction prompts.
        modelBuilder.Entity<ObstructionObject>(entity =>
        {
            entity.ToTable("ObstructionObject");
            entity.HasKey(e => e.ObstructionObjectId);
            entity.HasIndex(e => e.Prompt, "UQ_ObstructionObject_Prompt").IsUnique();
            entity.Property(e => e.ObstructionObjectId).ValueGeneratedNever().HasColumnName("obstruction_object_id");
            entity.Property(e => e.Name).HasMaxLength(100).HasColumnName("name");
            entity.Property(e => e.Prompt).HasMaxLength(40).HasColumnName("prompt");
            entity.Property(e => e.Status).HasMaxLength(20).HasColumnName("status");
            entity.Property(e => e.CreatedAt).HasPrecision(3).HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasPrecision(3).HasColumnName("updated_at");
        });

        // dbo.IncidentDetection: shared AI incident source and evidence (V30 hazard extension).
        // Configured here before the loop below so its UpdatedAt also becomes a concurrency token.
        modelBuilder.Entity<IncidentDetection>(entity =>
        {
            entity.HasKey(e => e.IncidentId);
            entity.ToTable("IncidentDetection");
            entity.HasIndex(e => new { e.AiSessionId, e.EpisodeId }, "UX_IncidentDetection_Episode").IsUnique();
            entity.HasIndex(e => new { e.CameraId, e.ZoneId }, "IX_IncidentDetection_Camera_Zone_Open").HasFilter("([ended_at] IS NULL)");
            entity.Property(e => e.IncidentId).ValueGeneratedNever().HasColumnName("incident_id");
            entity.Property(e => e.CameraId).HasColumnName("camera_id");
            entity.Property(e => e.ZoneId).HasColumnName("zone_id");
            entity.Property(e => e.AiSessionId).HasColumnName("ai_session_id");
            entity.Property(e => e.EpisodeId).HasColumnName("episode_id");
            entity.Property(e => e.TrackId).HasColumnName("track_id");
            entity.Property(e => e.DetectionMethod).HasMaxLength(30).HasColumnName("detection_method");
            entity.Property(e => e.Confidence).HasColumnType("decimal(5, 4)").HasColumnName("confidence");
            entity.Property(e => e.DetectedAt).HasPrecision(3).HasColumnName("detected_at");
            entity.Property(e => e.LastObservedAt).HasPrecision(3).HasColumnName("last_observed_at");
            entity.Property(e => e.EndedAt).HasPrecision(3).HasColumnName("ended_at");
            entity.Property(e => e.EvidenceUrl).HasMaxLength(1000).HasColumnName("evidence_url");
            entity.Property(e => e.MetadataJson).HasColumnName("metadata_json");
            entity.Property(e => e.CreatedAt).HasPrecision(3).HasDefaultValueSql("(sysutcdatetime())", "DF_IncidentDetection_CreatedAt").HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasPrecision(3).HasDefaultValueSql("(sysutcdatetime())", "DF_IncidentDetection_UpdatedAt").HasColumnName("updated_at");
            entity.HasOne(d => d.Incident).WithOne().HasForeignKey<IncidentDetection>(d => d.IncidentId)
                .OnDelete(DeleteBehavior.ClientSetNull).HasConstraintName("FK_IncidentDetection_Incident");
            entity.HasOne(d => d.Camera).WithMany().HasForeignKey(d => d.CameraId)
                .OnDelete(DeleteBehavior.ClientSetNull).HasConstraintName("FK_IncidentDetection_Camera");
            entity.HasOne(d => d.Zone).WithMany().HasForeignKey(d => d.ZoneId)
                .OnDelete(DeleteBehavior.ClientSetNull).HasConstraintName("FK_IncidentDetection_Zone");
        });

        foreach (var type in modelBuilder.Model.GetEntityTypes())
        {
            if (type.FindProperty("UpdatedAt") is not null)
                modelBuilder.Entity(type.ClrType).Property<DateTime>("UpdatedAt").IsConcurrencyToken();
        }
        // Persist the requested enabled state explicitly; the current SQL default is false.
        modelBuilder.Entity<CameraConnection>().Property(c => c.IsEnabled).ValueGeneratedNever();
        // SQL DEFAULT 1 must not turn an explicitly disabled Draft rule back on.
        modelBuilder.Entity<MonitoringRule>().Property(r => r.Enabled).ValueGeneratedNever();
        // Zero is a valid explicit timing value, not a request for SQL's 30/300 defaults.
        modelBuilder.Entity<MonitoringRule>().Property(r => r.SustainSec).ValueGeneratedNever();
        modelBuilder.Entity<MonitoringRule>().Property(r => r.CooldownSec).ValueGeneratedNever();
        modelBuilder.Entity<MonitoringRule>().Property(r => r.ClearDurationSec).ValueGeneratedNever();
        modelBuilder.Entity<MonitoringConfiguration>().Property(c => c.ConfidenceThreshold).ValueGeneratedNever();

        // Reverse engineering sees the filtered unique "one ACCEPTED offer per task" index and
        // incorrectly models TaskOffer.TaskId as a one-to-one FK. The database permits many offers
        // per task and only filters uniqueness to status=ACCEPTED, so correct the runtime model here
        // without editing generated scaffold files.
        var offerType = modelBuilder.Entity<TaskOffer>().Metadata;
        var taskForeignKey = offerType.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Task));
        offerType.RemoveForeignKey(taskForeignKey);
        modelBuilder.Entity<Task>().Ignore(t => t.TaskOffer);
        modelBuilder.Entity<TaskOffer>()
            .HasOne(o => o.Task)
            .WithMany()
            .HasForeignKey(o => o.TaskId)
            .OnDelete(DeleteBehavior.ClientSetNull)
            .HasConstraintName("FK_TaskOffer_Task");

        // One camera/counter pair is unique, but multiple cameras may observe one counter.
        var mappingType = modelBuilder.Entity<CameraCheckoutMapping>().Metadata;
        var counterForeignKey = mappingType.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(CheckoutCounter));
        mappingType.RemoveForeignKey(counterForeignKey);
        modelBuilder.Entity<CheckoutCounter>().Ignore(c => c.CameraCheckoutMapping);
        modelBuilder.Entity<CameraCheckoutMapping>()
            .HasOne(m => m.CheckoutCounter)
            .WithMany()
            .HasForeignKey(m => m.CheckoutCounterId)
            .OnDelete(DeleteBehavior.ClientSetNull)
            .HasConstraintName("FK_CameraCheckoutMapping_Counter");

        // The standalone-policy filtered unique index allows historical/disabled
        // versions. Preserve its many-to-one FK after every database-first scaffold.
        var policyType = modelBuilder.Entity<Slapolicy>().Metadata;
        var taskTypeForeignKey = policyType.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(TaskType));
        policyType.RemoveForeignKey(taskTypeForeignKey);
        modelBuilder.Entity<TaskType>().Ignore(t => t.Slapolicy);
        modelBuilder.Entity<Slapolicy>()
            .HasOne(p => p.TaskType)
            .WithMany()
            .HasForeignKey(p => p.TaskTypeId)
            .HasConstraintName("FK_SLAPolicy_TaskType");
    }
}
