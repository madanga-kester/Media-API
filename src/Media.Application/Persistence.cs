using Microsoft.EntityFrameworkCore;
using Media.Domain;

namespace Media.Application;

public sealed class MediaDb(DbContextOptions<MediaDb> options) : DbContext(options)
{
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();
    public DbSet<MediaVariant> MediaVariants => Set<MediaVariant>();
    public DbSet<MediaMetadata> MediaMetadata => Set<MediaMetadata>();
    public DbSet<MediaProcessingJob> MediaProcessingJobs => Set<MediaProcessingJob>();
    public DbSet<MediaProcessingError> MediaProcessingErrors => Set<MediaProcessingError>();
    public DbSet<MediaAttachment> MediaAttachments => Set<MediaAttachment>();
    public DbSet<StoreQuota> StoreQuotas => Set<StoreQuota>();
    public DbSet<MediaAuditLog> MediaAuditLogs => Set<MediaAuditLog>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<OrphanReport> OrphanReports => Set<OrphanReport>();
    public DbSet<UploadTokenUse> UploadTokenUses => Set<UploadTokenUse>();
    public DbSet<MediaProcessingStep> MediaProcessingSteps => Set<MediaProcessingStep>();
    public DbSet<RateLimitCounter> RateLimitCounters => Set<RateLimitCounter>();
    public DbSet<StorageIdentityRecord> StorageIdentities => Set<StorageIdentityRecord>();
    public DbSet<MediaModerationEvent> MediaModerationEvents => Set<MediaModerationEvent>();
    public DbSet<BlockedHash> BlockedHashes => Set<BlockedHash>();
    public DbSet<MediaModerationScore> MediaModerationScores => Set<MediaModerationScore>();
    public DbSet<MediaCounterNotice> MediaCounterNotices => Set<MediaCounterNotice>();
    public DbSet<EraseJob> EraseJobs => Set<EraseJob>();
    public DbSet<ExportJob> ExportJobs => Set<ExportJob>();
    public DbSet<MediaPlaybackStat> MediaPlaybackStats => Set<MediaPlaybackStat>();
    public DbSet<EditJob> EditJobs => Set<EditJob>();
    public DbSet<MediaCollection> MediaCollections => Set<MediaCollection>();
    public DbSet<MediaCollectionItem> MediaCollectionItems => Set<MediaCollectionItem>();
    public DbSet<MediaShowcase> MediaShowcases => Set<MediaShowcase>();
    public DbSet<MediaShowcaseItem> MediaShowcaseItems => Set<MediaShowcaseItem>();
    public DbSet<QuotaWarningState> QuotaWarningStates => Set<QuotaWarningState>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<UploadSession>(e => { e.HasKey(x => x.Id); e.Property(x => x.OriginalFileName).HasMaxLength(255).IsRequired(); e.Property(x => x.TempKey).HasMaxLength(512).IsRequired(); e.Property(x => x.MultipartUploadId).HasMaxLength(512); e.HasIndex(x => new { x.Status, x.ExpiresAt }); e.HasIndex(x => new { x.TenantId, x.OwnerId }); });
        model.Entity<MediaAsset>(e => { e.Property(x => x.ChosenCoverTimeSeconds).HasPrecision(18, 6);  e.HasKey(x => x.Id); e.Property(x => x.OriginalFileName).HasMaxLength(255).IsRequired(); e.Property(x => x.DetectedMimeType).HasMaxLength(127).IsRequired(); e.Property(x => x.Extension).HasMaxLength(16).IsRequired(); e.Property(x => x.StorageProvider).HasMaxLength(32).IsRequired(); e.Property(x => x.OriginalStorageKey).HasMaxLength(1024).IsRequired(); e.Property(x => x.TagsJson).HasColumnType("jsonb"); e.Property(x => x.PosterKeysJson).HasColumnType("jsonb"); e.Property(x => x.AspectRatio).HasMaxLength(32); e.Property(x => x.BlockedCountriesJson).HasColumnType("jsonb"); e.Property(x => x.Label).HasMaxLength(64); e.Property(x => x.PerceptualHash).HasMaxLength(16); e.HasIndex(x => new { x.TenantId, x.PerceptualHash }); e.HasIndex(x => new { x.TenantId, x.MinViewerAge }); e.Property(x => x.AudioLoudnessDb); e.Property(x => x.Placeholder).HasMaxLength(256); e.Property(x => x.DominantColor).HasMaxLength(32); e.Property(x => x.HlsMasterStorageKey).HasMaxLength(1024); e.Property(x => x.DefaultPosterStorageKey).HasMaxLength(1024); e.Property(x => x.ModerationReason).HasMaxLength(64); e.Property(x => x.ModerationScanVerdict).HasMaxLength(32); e.HasIndex(x => new { x.TenantId, x.IsDeleted, x.CreatedAt }).IsDescending(false, false, true); e.HasIndex(x => new { x.TenantId, x.OwnerId, x.CreatedAt }).IsDescending(false, false, true); e.HasIndex(x => new { x.TenantId, x.ContentHash }); e.HasIndex(x => new { x.TenantId, x.ModerationState, x.CreatedAt }).IsDescending(false, false, true); e.HasIndex(x => x.ExpiresAt).HasFilter("\"ExpiresAt\" IS NOT NULL"); e.HasMany(x => x.Variants).WithOne(x => x.MediaAsset).HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); e.HasMany(x => x.ProcessingSteps).WithOne().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); e.HasMany(x => x.Attachments).WithOne(x => x.MediaAsset).HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); e.HasOne(x => x.Metadata).WithOne(x => x.MediaAsset).HasForeignKey<MediaMetadata>(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<MediaVariant>(e => { e.HasKey(x => x.Id); e.Property(x => x.Name).HasMaxLength(64).IsRequired(); e.Property(x => x.ContentType).HasMaxLength(127).IsRequired(); e.Property(x => x.StorageKey).HasMaxLength(1024).IsRequired(); e.HasIndex(x => new { x.MediaAssetId, x.Name }).IsUnique(); });
        model.Entity<MediaMetadata>(e => { e.HasKey(x => x.MediaAssetId); e.Property(x => x.ExifJson).HasColumnType("jsonb"); e.HasIndex(x => x.Codec); });
        model.Entity<MediaProcessingJob>(e => { e.HasKey(x => x.Id); e.HasIndex(x => new { x.Status, x.LockedUntil }); e.HasIndex(x => x.MediaAssetId).IsUnique(); e.HasOne(x => x.MediaAsset).WithOne().HasForeignKey<MediaProcessingJob>(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<MediaProcessingError>(e => { e.HasKey(x => x.Id); e.Property(x => x.Message).HasMaxLength(2048).IsRequired(); e.HasIndex(x => new { x.MediaProcessingJobId, x.CreatedAt }); e.HasOne<MediaProcessingJob>().WithMany().HasForeignKey(x => x.MediaProcessingJobId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<MediaAttachment>(e => { e.HasKey(x => x.Id); e.Property(x => x.EntityType).HasMaxLength(128).IsRequired(); e.Property(x => x.EntityId).HasMaxLength(256).IsRequired(); e.Property(x => x.Role).HasMaxLength(64).IsRequired(); e.HasIndex(x => new { x.EntityType, x.EntityId, x.Role, x.SortOrder }); e.HasIndex(x => new { x.MediaAssetId, x.EntityType, x.EntityId, x.Role }).IsUnique(); });
        model.Entity<StoreQuota>(e => { e.HasKey(x => x.TenantId); e.HasIndex(x => x.TenantId).IsUnique(); });
        model.Entity<MediaAuditLog>(e => { e.HasKey(x => x.Id); e.Property(x => x.Action).HasMaxLength(64).IsRequired(); e.HasIndex(x => new { x.TenantId, x.CreatedAt }); });
        model.Entity<OutboxEvent>(e => { e.HasKey(x => x.Id); e.Property(x => x.EventType).HasMaxLength(128).IsRequired(); e.HasIndex(x => new { x.Delivered, x.DeadLetter, x.NextAttemptAt, x.DeliveryClaimed }); e.HasIndex(x => new { x.EventType, x.TenantId, x.PayloadJson }).IsUnique(); });
        model.Entity<OrphanReport>(e => { e.HasKey(x => x.Id); e.Property(x => x.StorageKey).HasMaxLength(1024).IsRequired(); e.Property(x => x.Provider).HasMaxLength(32).IsRequired(); e.HasIndex(x => new { x.StorageKey, x.FoundAt }); });
        model.Entity<UploadTokenUse>(e => { e.HasKey(x => x.Jti); e.Property(x => x.Jti).HasMaxLength(128); e.HasIndex(x => x.ExpiresAt); });
        model.Entity<MediaProcessingStep>(e => { e.HasKey(x => x.Id); e.Property(x => x.Step).HasMaxLength(64).IsRequired(); e.Property(x => x.OutputsJson).HasColumnType("jsonb"); e.HasIndex(x => new { x.MediaAssetId, x.Step }).IsUnique(); e.HasIndex(x => new { x.Status, x.LockedUntil }); });
        model.Entity<RateLimitCounter>(e => { e.HasKey(x => x.Key); e.Property(x => x.Key).HasMaxLength(256); e.HasIndex(x => x.WindowStart); });
        model.Entity<StorageIdentityRecord>(e => { e.HasKey(x => x.InstanceId); e.Property(x => x.InstanceId).HasMaxLength(160); e.Property(x => x.ServiceName).HasMaxLength(128).IsRequired(); e.Property(x => x.Provider).HasMaxLength(32).IsRequired(); e.Property(x => x.Bucket).HasMaxLength(255).IsRequired(); e.Property(x => x.EndpointHostHash).HasMaxLength(64).IsRequired(); e.HasIndex(x => x.LastSeenAt); });
        model.Entity<MediaModerationEvent>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.ReasonCode).HasMaxLength(64); e.Property(x => x.Actor).HasMaxLength(128).IsRequired(); e.Property(x => x.Source).HasMaxLength(32).IsRequired(); e.HasIndex(x => new { x.MediaAssetId, x.CreatedAt }); e.HasOne<MediaAsset>().WithMany().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<BlockedHash>(e => { e.HasKey(x => x.Sha256); e.Property(x => x.Sha256).HasMaxLength(64); e.Property(x => x.ReasonCode).HasMaxLength(64).IsRequired(); e.Property(x => x.AddedBy).HasMaxLength(128).IsRequired(); });
        model.Entity<MediaCounterNotice>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.ClaimantReference).HasMaxLength(256).IsRequired(); e.Property(x => x.Notes).HasMaxLength(4000); e.Property(x => x.SubmittedBy).HasMaxLength(128).IsRequired(); e.HasIndex(x => new { x.MediaAssetId, x.CreatedAt }); e.HasOne<MediaAsset>().WithMany().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<MediaModerationScore>(e => { e.HasKey(x => x.Id); e.Property(x => x.Source).HasMaxLength(64).IsRequired(); e.Property(x => x.Category).HasMaxLength(64).IsRequired(); e.HasIndex(x => new { x.MediaAssetId, x.Source, x.Category }).IsUnique(); e.HasOne<MediaAsset>().WithMany().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<EraseJob>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.Target).HasMaxLength(16).IsRequired(); e.Property(x => x.UploadedBy).HasMaxLength(128); e.Property(x => x.Reason).HasMaxLength(512).IsRequired(); e.HasIndex(x => new { x.TenantId, x.Target, x.UploadedBy, x.Status }); e.HasIndex(x => new { x.Status, x.GraceUntil }); e.Property(x => x.FailedKeysJson).HasColumnType("jsonb"); e.HasIndex(x => new { x.LeaseUntil, x.Status }); });
        model.Entity<ExportJob>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.UploadedBy).HasMaxLength(128); e.Property(x => x.EntityType).HasMaxLength(128); e.Property(x => x.EntityId).HasMaxLength(256); e.Property(x => x.StorageKey).HasMaxLength(1024); e.Property(x => x.FiltersJson).HasColumnType("jsonb"); e.HasIndex(x => new { x.TenantId, x.Status }); e.HasIndex(x => new { x.Status, x.ExpiresAt }); e.HasIndex(x => new { x.LeaseUntil, x.Status }); });
        model.Entity<QuotaWarningState>(e => { e.HasKey(x => x.TenantId); e.Property(x => x.TenantId).HasMaxLength(128); });
        model.Entity<MediaCollection>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.Name).HasMaxLength(255).IsRequired(); e.Property(x => x.Description).HasMaxLength(2000); e.HasIndex(x => new { x.TenantId, x.ParentId, x.SortOrder }); e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict); });
        model.Entity<MediaCollectionItem>(e => { e.HasKey(x => new { x.CollectionId, x.MediaId }); e.HasIndex(x => new { x.CollectionId, x.SortOrder }); e.HasOne(x => x.Collection).WithMany(x => x.Items).HasForeignKey(x => x.CollectionId).OnDelete(DeleteBehavior.Cascade); e.HasOne(x => x.Media).WithMany().HasForeignKey(x => x.MediaId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<MediaShowcase>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.Title).HasMaxLength(255).IsRequired(); e.Property(x => x.Description).HasMaxLength(2000); e.HasIndex(x => new { x.BusinessId, x.TenantId }); });
        model.Entity<MediaShowcaseItem>(e => { e.HasKey(x => x.Id); e.HasIndex(x => new { x.ShowcaseId, x.SortOrder }); e.HasIndex(x => new { x.ShowcaseId, x.MediaId }).IsUnique(); e.Property(x => x.Caption).HasMaxLength(1000); e.HasOne(x => x.Showcase).WithMany(x => x.Items).HasForeignKey(x => x.ShowcaseId).OnDelete(DeleteBehavior.Cascade); e.HasOne(x => x.Media).WithMany().HasForeignKey(x => x.MediaId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<EditJob>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.EditJson).HasColumnType("jsonb"); e.Property(x => x.ErrorCode).HasMaxLength(64); e.Property(x => x.ReservedBytes); e.HasIndex(x => new { x.TenantId, x.Status, x.CreatedAt }); e.HasIndex(x => new { x.Status, x.LockedUntil }); e.HasOne(x => x.SourceMedia).WithMany().HasForeignKey(x => x.SourceMediaId).OnDelete(DeleteBehavior.Restrict); e.HasOne(x => x.ResultMedia).WithMany().HasForeignKey(x => x.ResultMediaId).OnDelete(DeleteBehavior.SetNull); });
        model.Entity<MediaPlaybackStat>(e => { e.HasKey(x => new { x.MediaAssetId, x.Hour }); e.HasIndex(x => x.Hour); e.HasOne<MediaAsset>().WithMany().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Cascade); });
        model.Entity<IdempotencyRecord>(e => { e.HasKey(x => x.Id); e.Property(x => x.TenantId).HasMaxLength(128).IsRequired(); e.Property(x => x.Method).HasMaxLength(16).IsRequired(); e.Property(x => x.Path).HasMaxLength(512).IsRequired(); e.Property(x => x.Query).HasMaxLength(2048).IsRequired(); e.Property(x => x.Key).HasMaxLength(128).IsRequired(); e.Property(x => x.RequestHash).HasMaxLength(64).IsRequired(); e.Property(x => x.State).HasMaxLength(16).IsRequired(); e.Property(x => x.ContentType).HasMaxLength(256); e.HasIndex(x => new { x.TenantId, x.Method, x.Path, x.Query, x.Key }).IsUnique(); e.HasIndex(x => x.ExpiresAt); });
    }
}
