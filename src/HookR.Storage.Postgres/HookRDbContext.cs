using HookR.Core.Delivery;
using HookR.Storage.Postgres.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace HookR.Storage.Postgres;

/// <summary>
/// HookR's PostgreSQL model: the tables from ADR 0003 and docs/schema.md. Stores create it through
/// <see cref="IDbContextFactory{TContext}"/>, one per unit of work.
/// </summary>
public sealed class HookRDbContext(DbContextOptions<HookRDbContext> options) : DbContext(options)
{
    /// <summary>The unique index that makes a repeated delivery a no-op.</summary>
    internal const string DedupIndexName = "ux_inbox_events_dedup";

    /// <summary>The unique index on the second dedup key; only rows that have one are in it.</summary>
    internal const string SecondaryDedupIndexName = "ux_inbox_events_dedup_secondary";

    private static readonly string StateCheck =
        "state IN (" + string.Join(", ", Enum.GetNames<DeliveryState>().Select(name => $"'{name}'")) + ")";

    private static readonly string CircuitStateCheck =
        "circuit_state IN (" + string.Join(", ", Enum.GetNames<CircuitState>().Select(name => $"'{name}'")) + ")";

    internal DbSet<InboxEventRow> InboxEvents => Set<InboxEventRow>();

    internal DbSet<OutboxDeliveryRow> OutboxDeliveries => Set<OutboxDeliveryRow>();

    internal DbSet<CardDataRejectionRow> CardDataRejections => Set<CardDataRejectionRow>();

    internal DbSet<SubjectKeyRow> SubjectKeys => Set<SubjectKeyRow>();

    internal DbSet<DestinationHealthRow> DestinationHealth => Set<DestinationHealthRow>();

    internal DbSet<SubscriptionRow> Subscriptions => Set<SubscriptionRow>();

    /// <inheritdoc />
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // Every index is declared below. Otherwise EF Core adds one for the outbox's foreign key to subscriptions, which
        // every accepted event would pay for and nothing would read: a subscription's row is never deleted.
        configurationBuilder.Conventions.Remove(typeof(ForeignKeyIndexConvention));
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<InboxEventRow>(inbox =>
        {
            inbox.ToTable("inbox_events");
            inbox.HasKey(e => e.Id).HasName("pk_inbox_events");
            inbox.Property(e => e.Id).HasColumnName("id");
            inbox.Property(e => e.TenantId).HasColumnName("tenant_id").HasMaxLength(64);
            inbox.Property(e => e.Source).HasColumnName("source").HasMaxLength(100);
            inbox.Property(e => e.DedupKey).HasColumnName("dedup_key").HasMaxLength(200);
            inbox.Property(e => e.SecondaryDedupKey).HasColumnName("secondary_dedup_key").HasMaxLength(200);
            inbox.Property(e => e.BodySha256).HasColumnName("body_sha256");
            inbox.Property(e => e.ReceivedAt).HasColumnName("received_at");
            inbox.Property(e => e.EnvelopeVersion).HasColumnName("envelope_version");
            inbox.Property(e => e.CeType).HasColumnName("ce_type").HasMaxLength(200);
            inbox.Property(e => e.CeSubject).HasColumnName("ce_subject").HasMaxLength(500);
            inbox.Property(e => e.CeTime).HasColumnName("ce_time");
            inbox.Property(e => e.CeDataContentType).HasColumnName("ce_datacontenttype").HasMaxLength(100);
            inbox.Property(e => e.CeExtensions).HasColumnName("ce_extensions").HasColumnType("jsonb");
            inbox.Property(e => e.Payload).HasColumnName("payload");

            inbox.HasIndex(e => new { e.TenantId, e.Source, e.DedupKey }).IsUnique().HasDatabaseName(DedupIndexName);
            inbox.HasIndex(e => new { e.TenantId, e.Source, e.SecondaryDedupKey })
                .IsUnique()
                .HasFilter("secondary_dedup_key IS NOT NULL")
                .HasDatabaseName(SecondaryDedupIndexName);
            inbox.HasIndex(e => new { e.TenantId, e.ReceivedAt }).HasDatabaseName("ix_inbox_events_received");
            inbox.HasIndex(e => new { e.TenantId, e.Source, e.CeType, e.ReceivedAt }).HasDatabaseName("ix_inbox_events_type");
        });

        modelBuilder.Entity<OutboxDeliveryRow>(outbox =>
        {
            outbox.ToTable("outbox_deliveries", table => table.HasCheckConstraint("ck_outbox_deliveries_state", StateCheck));
            outbox.HasKey(d => d.Id).HasName("pk_outbox_deliveries");
            outbox.Property(d => d.Id).HasColumnName("id");
            outbox.Property(d => d.TenantId).HasColumnName("tenant_id").HasMaxLength(64);
            outbox.Property(d => d.InboxEventId).HasColumnName("inbox_event_id");
            outbox.Property(d => d.SubscriptionId).HasColumnName("subscription_id");
            outbox.Property(d => d.State).HasColumnName("state").HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            outbox.Property(d => d.AttemptCount).HasColumnName("attempt_count");
            outbox.Property(d => d.NextAttemptAt).HasColumnName("next_attempt_at").HasDefaultValueSql("now()");
            outbox.Property(d => d.LeaseExpiresAt).HasColumnName("lease_expires_at");
            outbox.Property(d => d.ClaimToken).HasColumnName("claim_token");
            outbox.Property(d => d.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(200);
            outbox.Property(d => d.ReplayId).HasColumnName("replay_id");
            outbox.Property(d => d.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            outbox.Property(d => d.RequeuedAt).HasColumnName("requeued_at");
            outbox.Property(d => d.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            outbox.Property(d => d.LastErrorCode).HasColumnName("last_error_code").HasMaxLength(64).IsUnicode(false);

            outbox.HasOne<InboxEventRow>().WithMany().HasForeignKey(d => d.InboxEventId)
                .HasConstraintName("fk_outbox_deliveries_inbox_events").OnDelete(DeleteBehavior.Restrict);
            outbox.HasOne<SubscriptionRow>().WithMany().HasForeignKey(d => d.SubscriptionId)
                .HasConstraintName("fk_outbox_deliveries_subscriptions").OnDelete(DeleteBehavior.Restrict);

            // Backs the foreign key, so deleting an inbox row (erasure, retention) never scans the outbox.
            outbox.HasIndex(d => d.InboxEventId).HasDatabaseName("ix_outbox_deliveries_inbox_event_fk");
            outbox.HasIndex(d => new { d.TenantId, d.NextAttemptAt })
                .HasFilter("state IN ('Pending', 'Retrying')").HasDatabaseName("ix_outbox_deliveries_due");
            outbox.HasIndex(d => new { d.TenantId, d.LeaseExpiresAt })
                .HasFilter("state = 'Leased'").HasDatabaseName("ix_outbox_deliveries_leased");
            outbox.HasIndex(d => new { d.TenantId, d.InboxEventId }).HasDatabaseName("ix_outbox_deliveries_event");
            outbox.HasIndex(d => new { d.TenantId, d.SubscriptionId, d.State }).HasDatabaseName("ix_outbox_deliveries_subscription_state");
            outbox.HasIndex(d => new { d.TenantId, d.CreatedAt }).HasDatabaseName("ix_outbox_deliveries_created");
        });

        modelBuilder.Entity<CardDataRejectionRow>(rejection =>
        {
            rejection.ToTable("card_data_rejections");
            rejection.HasKey(r => r.Id).HasName("pk_card_data_rejections");
            rejection.Property(r => r.Id).HasColumnName("id");
            rejection.Property(r => r.TenantId).HasColumnName("tenant_id").HasMaxLength(64);
            rejection.Property(r => r.Source).HasColumnName("source").HasMaxLength(100);
            rejection.Property(r => r.EventId).HasColumnName("event_id").HasMaxLength(200);
            rejection.Property(r => r.DedupKey).HasColumnName("dedup_key").HasMaxLength(200);
            rejection.Property(r => r.MatchedFieldPath).HasColumnName("matched_field_path").HasMaxLength(500);
            rejection.Property(r => r.ReasonCode).HasColumnName("reason_code").HasMaxLength(32).IsUnicode(false);
            rejection.Property(r => r.RejectedAt).HasColumnName("rejected_at");

            rejection.HasIndex(r => new { r.TenantId, r.RejectedAt }).HasDatabaseName("ix_card_data_rejections_at");
        });

        modelBuilder.Entity<SubjectKeyRow>(subject =>
        {
            subject.ToTable("subject_keys");
            subject.HasKey(k => k.Id).HasName("pk_subject_keys");
            subject.Property(k => k.Id).HasColumnName("id");
            subject.Property(k => k.TenantId).HasColumnName("tenant_id").HasMaxLength(64);
            subject.Property(k => k.InboxEventId).HasColumnName("inbox_event_id");
            subject.Property(k => k.KeyHmac).HasColumnName("key_hmac");
            subject.Property(k => k.KeyVersion).HasColumnName("key_version");
            subject.Property(k => k.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");

            subject.HasOne<InboxEventRow>().WithMany().HasForeignKey(k => k.InboxEventId)
                .HasConstraintName("fk_subject_keys_inbox_events").OnDelete(DeleteBehavior.Restrict);

            // Erasure finds an event's rows by HMAC; the second index backs the foreign key.
            subject.HasIndex(k => new { k.TenantId, k.KeyHmac }).HasDatabaseName("ix_subject_keys_hmac");
            subject.HasIndex(k => k.InboxEventId).HasDatabaseName("ix_subject_keys_inbox_event_fk");
        });

        modelBuilder.Entity<DestinationHealthRow>(health =>
        {
            health.ToTable("destination_health", table => table.HasCheckConstraint("ck_destination_health_state", CircuitStateCheck));
            health.HasKey(h => new { h.TenantId, h.DestinationKey }).HasName("pk_destination_health");
            health.Property(h => h.TenantId).HasColumnName("tenant_id").HasMaxLength(64);
            health.Property(h => h.DestinationKey).HasColumnName("destination_key").HasMaxLength(500);
            health.Property(h => h.CircuitState).HasColumnName("circuit_state").HasConversion<string>().HasMaxLength(16).IsUnicode(false);
            health.Property(h => h.OpenUntil).HasColumnName("open_until");
            health.Property(h => h.Generation).HasColumnName("generation");
            health.Property(h => h.ProbeLeaseExpiresAt).HasColumnName("probe_lease_expires_at");
            health.Property(h => h.WindowStartedAt).HasColumnName("window_started_at");
            health.Property(h => h.WindowSuccesses).HasColumnName("window_successes");
            health.Property(h => h.WindowFailures).HasColumnName("window_failures");
            health.Property(h => h.MaxConcurrency).HasColumnName("max_concurrency");
        });

        modelBuilder.Entity<SubscriptionRow>(subscription =>
        {
            subscription.ToTable("subscriptions");
            subscription.HasKey(s => s.Id).HasName("pk_subscriptions");
            subscription.Property(s => s.Id).HasColumnName("id");
            subscription.Property(s => s.TenantId).HasColumnName("tenant_id").HasMaxLength(64);
            subscription.Property(s => s.Source).HasColumnName("source").HasMaxLength(100);
            subscription.Property(s => s.EventTypePatterns).HasColumnName("event_type_patterns").HasColumnType("jsonb");
            subscription.Property(s => s.AttributeFilter).HasColumnName("attribute_filter").HasColumnType("jsonb");
            subscription.Property(s => s.Destination).HasColumnName("destination").HasColumnType("jsonb");
            subscription.Property(s => s.DestinationKey).HasColumnName("destination_key").HasMaxLength(500);
            subscription.Property(s => s.MaxAttempts).HasColumnName("max_attempts");
            subscription.Property(s => s.MaxAge).HasColumnName("max_age");
            subscription.Property(s => s.Paused).HasColumnName("paused");
            subscription.Property(s => s.SigningSecretRefs).HasColumnName("signing_secret_refs").HasColumnType("jsonb");
            subscription.Property(s => s.DeletedAt).HasColumnName("deleted_at");
            subscription.Property(s => s.CreatedAt).HasColumnName("created_at");
            subscription.Property(s => s.UpdatedAt).HasColumnName("updated_at");

            // The one read on the request path: a source's subscriptions, for every accepted event.
            subscription.HasIndex(s => new { s.TenantId, s.Source })
                .HasFilter("deleted_at IS NULL").HasDatabaseName("ix_subscriptions_source");
        });
    }
}
