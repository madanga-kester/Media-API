using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Media.Application;

namespace Media.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddMediaInfrastructure(this IServiceCollection s, IConfiguration c, bool includeWorkers = true)
    {
        ProductionConfiguration.Validate(c, c["ASPNETCORE_ENVIRONMENT"] ?? "Production");
        if ((c["Storage:Provider"] ?? "local").Equals("s3", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrWhiteSpace(c["Storage:AccessKey"]) || string.IsNullOrWhiteSpace(c["Storage:SecretKey"])))
            throw new InvalidOperationException("Storage:AccessKey and Storage:SecretKey are required when Storage:Provider is s3.");
        s.Configure<StorageOptions>(c.GetSection("Storage"));
        s.Configure<CdnPurgeOptions>(c.GetSection("Cdn:Purge"));
        CdnPurge.Configure(c);
        s.Configure<StorageIdentityOptions>(o => o.ServiceName = includeWorkers ? "worker" : "api");
        s.AddOptions<ModerationOptions>().Bind(c.GetSection("Moderation")).ValidateOnStart();
        s.AddSingleton<IValidateOptions<ModerationOptions>, ModerationOptionsValidator>();
        s.Configure<ModerationUploadOptions>(c.GetSection("Moderation"));
        if ((c["Moderation:Provider"] ?? "Disabled").Equals("Http", StringComparison.OrdinalIgnoreCase)) s.AddHttpClient<IContentSafetyScanner, HttpContentSafetyScanner>(client => client.Timeout = TimeSpan.FromSeconds(Math.Clamp(c.GetValue<double?>("Moderation:RequestTimeoutSeconds") ?? 20, 1, 120)));
        else s.AddSingleton<IContentSafetyScanner, DisabledContentSafetyScanner>();
        s.Configure<UploadAuthOptions>(c.GetSection("Media:Auth"));
        s.AddHttpContextAccessor();
        s.AddScoped<PostgresUploadTokenReplayStore>();
        var authKey = c["Media:Auth:UploadTokenSigningKey"];
        var environment = c["ASPNETCORE_ENVIRONMENT"] ?? "Production";
        if (!includeWorkers && !string.Equals(environment, "Development", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrWhiteSpace(authKey) || authKey.Length < 32)) throw new InvalidOperationException("Media:Auth:UploadTokenSigningKey must be configured with at least 32 characters outside Development.");
        s.AddOptions<ProcessingOptions>().Bind(c.GetSection("Processing")).ValidateOnStart();
        s.AddOptions<WatermarkOptions>().Bind(c.GetSection("Watermark")).ValidateOnStart();
        s.AddSingleton<IValidateOptions<ProcessingOptions>, ProcessingOptionsValidator>();
        s.AddSingleton<FfmpegConcurrencyGate>();
        s.AddSingleton<VideoFrameSampler>();
        s.AddScoped<SafetyScanService>();
        s.Configure<VideoPolicyOptions>(c.GetSection("Processing:Video"));
        s.Configure<DuplicateDetectionOptions>(c.GetSection("DuplicateDetection"));
        s.AddScoped<IMediaUploadValidator, FfmpegUploadValidator>();
        s.AddMemoryCache();
        s.AddSingleton<DatabaseRateLimiterStore>();
        s.AddSingleton<VariantDefinitionCache>();
        s.Configure<ClamAvOptions>(c.GetSection("ClamAV"));
        s.Configure<LifecycleOptions>(c.GetSection("Lifecycle"));
        s.Configure<EraseOptions>(c.GetSection("Erase"));
        s.Configure<ExportOptions>(c.GetSection("Export"));
        s.Configure<MediaExpiryOptions>(c.GetSection("Media:Expiry"));
        s.Configure<PendingUploadsOptions>(c.GetSection("Media:PendingUploads"));
        s.Configure<UsageOptions>(c.GetSection("Quota"));
        s.Configure<PlaybackAnalyticsOptions>(c.GetSection("PlaybackAnalytics"));
        s.Configure<EditOptions>(c.GetSection("Edits"));
        s.Configure<DocumentsOptions>(c.GetSection("Media:Documents"));
        s.Configure<AudioProcessingOptions>(c.GetSection("Processing:Audio"));
        s.Configure<DeliveryOptions>(c.GetSection("Delivery"));
        s.Configure<AttachmentOptions>(c.GetSection("Media:Attachments"));
        s.Configure<QuotaPolicyOptions>(c.GetSection("StoreQuota"));
        var connectionString = new Npgsql.NpgsqlConnectionStringBuilder(c.GetConnectionString("MediaDb") ?? "")
        {
            MaxPoolSize = c.GetValue<int?>("Database:MaximumPoolSize") ?? 40,
            Timeout = c.GetValue<int?>("Database:ConnectionTimeoutSeconds") ?? 15
        }.ConnectionString;
        s.AddDbContextPool<MediaDb>(o => o.UseNpgsql(connectionString), c.GetValue<int?>("Database:DbContextPoolSize") ?? 64);
        s.AddSingleton<UploadPolicy>(_ => { var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "image/jpeg", "image/png", "image/webp", "image/gif", "image/avif", "video/mp4", "video/quicktime", "video/webm", "audio/mpeg", "audio/mp4", "audio/aac", "audio/ogg", "audio/opus", "audio/wav", "audio/webm", "application/pdf" }; if (c.GetValue<bool>("Media:Documents:AllowOffice")) { types.Add("application/vnd.openxmlformats-officedocument.wordprocessingml.document"); types.Add("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"); types.Add("application/vnd.openxmlformats-officedocument.presentationml.presentation"); } return new UploadPolicy(c.GetValue<long?>("Upload:MaxBytes") ?? 524288000, TimeSpan.FromHours(c.GetValue<double?>("Upload:SessionHours") ?? 24), types); });
        s.AddScoped<MediaService>();
        s.AddScoped<IKnownHashList, DatabaseKnownHashList>();
        s.AddSingleton<IMediaProcessor, MediaProcessor>();
        if (!string.IsNullOrWhiteSpace(authKey)) s.AddScoped<IRequestIdentity, UploadTokenIdentity>();
        else s.AddScoped<IRequestIdentity, NullRequestIdentity>();
        if (c.GetValue<bool>("ClamAV:Enabled")) s.AddSingleton<IMalwareScanner, ClamAvScanner>(); else s.AddSingleton<IMalwareScanner, RejectingMalwareScanner>();
        if (!string.IsNullOrWhiteSpace(authKey)) s.AddScoped<IMediaAuthorization, UploadTokenAuthorization>();
        else s.AddSingleton<IMediaAuthorization, DenyAuthorization>();
        if ((c["Storage:Provider"] ?? "local").Equals("s3", StringComparison.OrdinalIgnoreCase)) s.AddAlertingObjectStorage<S3ObjectStorage>(); else s.AddAlertingObjectStorage<LocalObjectStorage>();
        s.AddSingleton<IPresignedUploadStorage>(sp => (IPresignedUploadStorage)sp.GetRequiredService<IObjectStorage>());
        s.AddSingleton<IMultipartUploadStorage>(sp => (IMultipartUploadStorage)sp.GetRequiredService<IObjectStorage>());
        s.AddHostedService<StorageIdentityReporter>();
        if (includeWorkers)
        {
            s.AddSingleton<HttpClient>();
            s.AddHostedService<ProcessingWorker>();
            s.AddHostedService<EditWorker>();
            s.AddHostedService<AccountDataWorker>();
            s.AddHostedService<ExpiryWorker>();
            s.AddHostedService<StuckProcessingRecoveryWorker>();
            s.AddHostedService<ExpiredUploadCleanup>();
            s.AddHostedService<UploadTokenReplayCleanup>();
            s.AddHostedService<SoftDeletePurgeWorker>();
            s.AddHostedService<OrphanCleanupWorker>();
            s.AddHostedService<OutboxDispatcher>();
            s.AddHostedService<CdnPurgeWorker>();
        }
        return s;
    }
}
