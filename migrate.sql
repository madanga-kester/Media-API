CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE TABLE "MediaAssets" (
        "Id" uuid NOT NULL,
        "OriginalFileName" character varying(255) NOT NULL,
        "DetectedMimeType" character varying(127) NOT NULL,
        "Extension" character varying(16) NOT NULL,
        "FileSize" bigint NOT NULL,
        "MediaType" integer NOT NULL,
        "Width" integer,
        "Height" integer,
        "DurationSeconds" double precision,
        "VideoCodec" text,
        "ImageFormat" text,
        "StorageProvider" character varying(32) NOT NULL,
        "OriginalStorageKey" character varying(1024) NOT NULL,
        "ProcessingStatus" integer NOT NULL,
        "OwnerId" text,
        "TenantId" text,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaAssets" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE TABLE "UploadSessions" (
        "Id" uuid NOT NULL,
        "OriginalFileName" character varying(255) NOT NULL,
        "OwnerId" text,
        "TenantId" text,
        "ExpectedLength" bigint NOT NULL,
        "Offset" bigint NOT NULL,
        "DeclaredContentType" text,
        "TempKey" character varying(512) NOT NULL,
        "Status" integer NOT NULL,
        "ExpiresAt" timestamp with time zone NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        "RowVersion" bytea NOT NULL,
        CONSTRAINT "PK_UploadSessions" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE TABLE "MediaMetadata" (
        "MediaAssetId" uuid NOT NULL,
        "ExifJson" jsonb,
        "Codec" text,
        "DurationSeconds" double precision,
        "ExtractedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaMetadata" PRIMARY KEY ("MediaAssetId"),
        CONSTRAINT "FK_MediaMetadata_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE TABLE "MediaProcessingJobs" (
        "Id" uuid NOT NULL,
        "MediaAssetId" uuid NOT NULL,
        "Status" integer NOT NULL,
        "Attempts" integer NOT NULL,
        "LockedUntil" timestamp with time zone,
        "LastError" text,
        "CreatedAt" timestamp with time zone NOT NULL,
        "StartedAt" timestamp with time zone,
        "CompletedAt" timestamp with time zone,
        CONSTRAINT "PK_MediaProcessingJobs" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaProcessingJobs_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE TABLE "MediaVariants" (
        "Id" uuid NOT NULL,
        "MediaAssetId" uuid NOT NULL,
        "Name" character varying(64) NOT NULL,
        "ContentType" character varying(127) NOT NULL,
        "Size" bigint NOT NULL,
        "Width" integer,
        "Height" integer,
        "StorageKey" character varying(1024) NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaVariants" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaVariants_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE TABLE "MediaProcessingErrors" (
        "Id" uuid NOT NULL,
        "MediaProcessingJobId" uuid NOT NULL,
        "Message" character varying(2048) NOT NULL,
        "StackTrace" text,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaProcessingErrors" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaProcessingErrors_MediaProcessingJobs_MediaProcessingJo~" FOREIGN KEY ("MediaProcessingJobId") REFERENCES "MediaProcessingJobs" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_OwnerId" ON "MediaAssets" ("TenantId", "OwnerId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE INDEX "IX_MediaMetadata_Codec" ON "MediaMetadata" ("Codec");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE INDEX "IX_MediaProcessingErrors_MediaProcessingJobId_CreatedAt" ON "MediaProcessingErrors" ("MediaProcessingJobId", "CreatedAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE UNIQUE INDEX "IX_MediaProcessingJobs_MediaAssetId" ON "MediaProcessingJobs" ("MediaAssetId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE INDEX "IX_MediaProcessingJobs_Status_LockedUntil" ON "MediaProcessingJobs" ("Status", "LockedUntil");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE UNIQUE INDEX "IX_MediaVariants_MediaAssetId_Name" ON "MediaVariants" ("MediaAssetId", "Name");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE INDEX "IX_UploadSessions_Status_ExpiresAt" ON "UploadSessions" ("Status", "ExpiresAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    CREATE INDEX "IX_UploadSessions_TenantId_OwnerId" ON "UploadSessions" ("TenantId", "OwnerId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261124191539_InitialCreate') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261124191539_InitialCreate', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    DROP INDEX "IX_MediaAssets_TenantId_OwnerId";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "AltText" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "ContentHash" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "DeletedAt" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "IsDeleted" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "IsPublic" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "SortOrder" integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "TagsJson" jsonb NOT NULL DEFAULT '{}';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    ALTER TABLE "MediaAssets" ADD "Title" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE TABLE "MediaAttachments" (
        "Id" uuid NOT NULL,
        "MediaAssetId" uuid NOT NULL,
        "EntityType" character varying(128) NOT NULL,
        "EntityId" character varying(256) NOT NULL,
        "Role" character varying(64) NOT NULL,
        "SortOrder" integer NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaAttachments" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaAttachments_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE TABLE "MediaAuditLogs" (
        "Id" uuid NOT NULL,
        "OwnerId" text,
        "TenantId" text,
        "Action" character varying(64) NOT NULL,
        "MediaAssetId" uuid,
        "DetailsJson" text,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaAuditLogs" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE TABLE "OutboxEvents" (
        "Id" uuid NOT NULL,
        "EventType" character varying(128) NOT NULL,
        "PayloadJson" text NOT NULL,
        "TenantId" text,
        "Attempts" integer NOT NULL,
        "NextAttemptAt" timestamp with time zone,
        "Delivered" boolean NOT NULL,
        "DeadLetter" boolean NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_OutboxEvents" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE TABLE "StoreQuotas" (
        "TenantId" text NOT NULL,
        "MaxBytes" bigint NOT NULL,
        "MaxFiles" bigint NOT NULL,
        "UsedBytes" bigint NOT NULL,
        "UsedFiles" bigint NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_StoreQuotas" PRIMARY KEY ("TenantId")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_ContentHash" ON "MediaAssets" ("TenantId", "ContentHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_OwnerId_IsDeleted_CreatedAt" ON "MediaAssets" ("TenantId", "OwnerId", "IsDeleted", "CreatedAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE INDEX "IX_MediaAttachments_EntityType_EntityId_Role_SortOrder" ON "MediaAttachments" ("EntityType", "EntityId", "Role", "SortOrder");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE UNIQUE INDEX "IX_MediaAttachments_MediaAssetId_EntityType_EntityId_Role" ON "MediaAttachments" ("MediaAssetId", "EntityType", "EntityId", "Role");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE INDEX "IX_MediaAuditLogs_TenantId_CreatedAt" ON "MediaAuditLogs" ("TenantId", "CreatedAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE INDEX "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt" ON "OutboxEvents" ("Delivered", "DeadLetter", "NextAttemptAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    CREATE UNIQUE INDEX "IX_StoreQuotas_TenantId" ON "StoreQuotas" ("TenantId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205135859_DefectFixesAndMediaManagement') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261205135859_DefectFixesAndMediaManagement', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206085059_OrphanReportsAndProcessingUpdates') THEN
    CREATE TABLE "OrphanReports" (
        "Id" uuid NOT NULL,
        "StorageKey" character varying(1024) NOT NULL,
        "Provider" character varying(32) NOT NULL,
        "FoundAt" timestamp with time zone NOT NULL,
        "EligibleAfter" timestamp with time zone NOT NULL,
        "DryRun" boolean NOT NULL,
        "Deleted" boolean NOT NULL,
        CONSTRAINT "PK_OrphanReports" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206085059_OrphanReportsAndProcessingUpdates') THEN
    CREATE INDEX "IX_OrphanReports_StorageKey_FoundAt" ON "OrphanReports" ("StorageKey", "FoundAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206085059_OrphanReportsAndProcessingUpdates') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261206085059_OrphanReportsAndProcessingUpdates', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    ALTER TABLE "MediaAssets" ADD "AspectRatio" character varying(32);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    ALTER TABLE "MediaAssets" ADD "DefaultPosterStorageKey" character varying(1024);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    ALTER TABLE "MediaAssets" ADD "DominantColor" character varying(32);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    ALTER TABLE "MediaAssets" ADD "HasAudio" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    ALTER TABLE "MediaAssets" ADD "HlsMasterStorageKey" character varying(1024);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    ALTER TABLE "MediaAssets" ADD "Placeholder" character varying(256);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    ALTER TABLE "MediaAssets" ADD "PosterKeysJson" jsonb;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    CREATE TABLE "MediaProcessingSteps" (
        "Id" uuid NOT NULL,
        "MediaAssetId" uuid NOT NULL,
        "Step" character varying(64) NOT NULL,
        "Status" integer NOT NULL,
        "Attempts" integer NOT NULL,
        "LastError" text,
        "LockedUntil" timestamp with time zone,
        "StartedAt" timestamp with time zone,
        "CompletedAt" timestamp with time zone,
        CONSTRAINT "PK_MediaProcessingSteps" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    CREATE TABLE "UploadTokenUses" (
        "Jti" character varying(128) NOT NULL,
        "Count" integer NOT NULL,
        "ExpiresAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_UploadTokenUses" PRIMARY KEY ("Jti")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    CREATE UNIQUE INDEX "IX_MediaProcessingSteps_MediaAssetId_Step" ON "MediaProcessingSteps" ("MediaAssetId", "Step");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    CREATE INDEX "IX_MediaProcessingSteps_Status_LockedUntil" ON "MediaProcessingSteps" ("Status", "LockedUntil");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    CREATE INDEX "IX_UploadTokenUses_ExpiresAt" ON "UploadTokenUses" ("ExpiresAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100306_FinishMediaRound') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261206100306_FinishMediaRound', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100731_AddAudioLoudness') THEN
    ALTER TABLE "MediaAssets" ADD "AudioLoudnessDb" double precision;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206100731_AddAudioLoudness') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261206100731_AddAudioLoudness', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206101123_AddProcessingStepRelationship') THEN
    ALTER TABLE "MediaProcessingSteps" ADD CONSTRAINT "FK_MediaProcessingSteps_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206101123_AddProcessingStepRelationship') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261206101123_AddProcessingStepRelationship', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206182719_Round2RateLimitCounters') THEN
    CREATE TABLE "RateLimitCounters" (
        "Key" character varying(256) NOT NULL,
        "WindowStart" timestamp with time zone NOT NULL,
        "Count" integer NOT NULL,
        CONSTRAINT "PK_RateLimitCounters" PRIMARY KEY ("Key")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206182719_Round2RateLimitCounters') THEN
    CREATE INDEX "IX_RateLimitCounters_WindowStart" ON "RateLimitCounters" ("WindowStart");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261206182719_Round2RateLimitCounters') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261206182719_Round2RateLimitCounters', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207114209_Round2eListingIndexes') THEN
    DROP INDEX "IX_MediaAssets_TenantId_OwnerId_IsDeleted_CreatedAt";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207114209_Round2eListingIndexes') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_IsDeleted_CreatedAt" ON "MediaAssets" ("TenantId", "IsDeleted", "CreatedAt" DESC);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207114209_Round2eListingIndexes') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_OwnerId_CreatedAt" ON "MediaAssets" ("TenantId", "OwnerId", "CreatedAt" DESC);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207114209_Round2eListingIndexes') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261207114209_Round2eListingIndexes', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207120452_Round2fOutboxUniqueness') THEN
    CREATE UNIQUE INDEX "IX_OutboxEvents_EventType_TenantId_PayloadJson" ON "OutboxEvents" ("EventType", "TenantId", "PayloadJson");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207120452_Round2fOutboxUniqueness') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261207120452_Round2fOutboxUniqueness', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207120956_Round2fOutboxDeliveryLease') THEN
    DROP INDEX "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207120956_Round2fOutboxDeliveryLease') THEN
    ALTER TABLE "OutboxEvents" ADD "DeliveryClaimed" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207120956_Round2fOutboxDeliveryLease') THEN
    CREATE INDEX "IX_OutboxEvents_Delivered_DeadLetter_NextAttemptAt_DeliveryCla~" ON "OutboxEvents" ("Delivered", "DeadLetter", "NextAttemptAt", "DeliveryClaimed");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207120956_Round2fOutboxDeliveryLease') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261207120956_Round2fOutboxDeliveryLease', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208075255_Round3dProcessingStepOutputs') THEN
    ALTER TABLE "MediaProcessingSteps" ADD "OutputsJson" jsonb;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208075255_Round3dProcessingStepOutputs') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261208075255_Round3dProcessingStepOutputs', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208084426_Round3eMultipartUploadId') THEN
    ALTER TABLE "UploadSessions" ADD "MultipartUploadId" character varying(512);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261208084426_Round3eMultipartUploadId') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261208084426_Round3eMultipartUploadId', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    CREATE TABLE "StorageIdentities" (
        "InstanceId" character varying(160) NOT NULL,
        "ServiceName" character varying(128) NOT NULL,
        "Provider" character varying(32) NOT NULL,
        "Bucket" character varying(255) NOT NULL,
        "EndpointHostHash" character varying(64) NOT NULL,
        "StartedAt" timestamp with time zone NOT NULL,
        "LastSeenAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_StorageIdentities" PRIMARY KEY ("InstanceId")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    CREATE INDEX "IX_StorageIdentities_LastSeenAt" ON "StorageIdentities" ("LastSeenAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    ALTER TABLE "MediaAssets" ADD "ModeratedAt" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    ALTER TABLE "MediaAssets" ADD "ModeratedBy" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    ALTER TABLE "MediaAssets" ADD "ModerationReason" character varying(64);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    ALTER TABLE "MediaAssets" ADD "ModerationState" integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    CREATE TABLE "BlockedHashes" (
        "Sha256" character varying(64) NOT NULL,
        "ReasonCode" character varying(64) NOT NULL,
        "AddedBy" character varying(128) NOT NULL,
        "AddedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_BlockedHashes" PRIMARY KEY ("Sha256")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    CREATE TABLE "MediaModerationEvents" (
        "Id" uuid NOT NULL,
        "MediaAssetId" uuid NOT NULL,
        "TenantId" character varying(128) NOT NULL,
        "FromState" integer,
        "ToState" integer NOT NULL,
        "ReasonCode" character varying(64),
        "Actor" character varying(128) NOT NULL,
        "Source" character varying(32) NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaModerationEvents" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaModerationEvents_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_ModerationState_CreatedAt" ON "MediaAssets" ("TenantId", "ModerationState", "CreatedAt" DESC);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    CREATE INDEX "IX_MediaModerationEvents_MediaAssetId_CreatedAt" ON "MediaModerationEvents" ("MediaAssetId", "CreatedAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210034819_Round4aStorageAndModeration') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261210034819_Round4aStorageAndModeration', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210042601_Round4a1ModerationScores') THEN
    ALTER TABLE "MediaAssets" ADD "ModerationScanVerdict" character varying(32);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210042601_Round4a1ModerationScores') THEN
    ALTER TABLE "MediaAssets" ADD "ModerationScannedAt" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210042601_Round4a1ModerationScores') THEN
    CREATE TABLE "MediaModerationScores" (
        "Id" uuid NOT NULL,
        "MediaAssetId" uuid NOT NULL,
        "Source" character varying(64) NOT NULL,
        "Category" character varying(64) NOT NULL,
        "Score" double precision NOT NULL,
        "Risky" boolean NOT NULL,
        "ScannedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaModerationScores" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaModerationScores_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210042601_Round4a1ModerationScores') THEN
    CREATE UNIQUE INDEX "IX_MediaModerationScores_MediaAssetId_Source_Category" ON "MediaModerationScores" ("MediaAssetId", "Source", "Category");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210042601_Round4a1ModerationScores') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261210042601_Round4a1ModerationScores', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210130747_AccountDataJobs') THEN
    CREATE TABLE "EraseJobs" (
        "Id" uuid NOT NULL,
        "TenantId" character varying(128) NOT NULL,
        "Target" character varying(16) NOT NULL,
        "UploadedBy" character varying(128),
        "Reason" character varying(512) NOT NULL,
        "Status" integer NOT NULL,
        "GraceUntil" timestamp with time zone NOT NULL,
        "StartedAt" timestamp with time zone,
        "CompletedAt" timestamp with time zone,
        "CreatedAt" timestamp with time zone NOT NULL,
        "LastError" text,
        "AssetCount" integer NOT NULL,
        "DeletedAssetCount" integer NOT NULL,
        "DeletedBytes" bigint NOT NULL,
        "FileCount" integer NOT NULL,
        CONSTRAINT "PK_EraseJobs" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210130747_AccountDataJobs') THEN
    CREATE TABLE "ExportJobs" (
        "Id" uuid NOT NULL,
        "TenantId" character varying(128) NOT NULL,
        "UploadedBy" character varying(128),
        "CreatedFrom" timestamp with time zone,
        "CreatedTo" timestamp with time zone,
        "MediaType" integer,
        "EntityType" character varying(128),
        "EntityId" character varying(256),
        "Status" integer NOT NULL,
        "StorageKey" character varying(1024),
        "LastError" text,
        "FileCount" integer NOT NULL,
        "ExcludedCount" integer NOT NULL,
        "TotalBytes" bigint NOT NULL,
        "ExportBytes" bigint NOT NULL,
        "StartedAt" timestamp with time zone,
        "CompletedAt" timestamp with time zone,
        "CreatedAt" timestamp with time zone NOT NULL,
        "ExpiresAt" timestamp with time zone,
        "FiltersJson" jsonb,
        CONSTRAINT "PK_ExportJobs" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210130747_AccountDataJobs') THEN
    CREATE INDEX "IX_EraseJobs_Status_GraceUntil" ON "EraseJobs" ("Status", "GraceUntil");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210130747_AccountDataJobs') THEN
    CREATE INDEX "IX_EraseJobs_TenantId_Target_UploadedBy_Status" ON "EraseJobs" ("TenantId", "Target", "UploadedBy", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210130747_AccountDataJobs') THEN
    CREATE INDEX "IX_ExportJobs_Status_ExpiresAt" ON "ExportJobs" ("Status", "ExpiresAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210130747_AccountDataJobs') THEN
    CREATE INDEX "IX_ExportJobs_TenantId_Status" ON "ExportJobs" ("TenantId", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210130747_AccountDataJobs') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261210130747_AccountDataJobs', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "UploadSessions" ADD "MediaExpiresAt" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "MediaAssets" ADD "ExpiresAt" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "ExportJobs" ADD "LeaseId" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "ExportJobs" ADD "LeaseUntil" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "EraseJobs" ADD "FailedKeyCount" integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "EraseJobs" ADD "FailedKeysJson" jsonb;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "EraseJobs" ADD "LeaseId" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    ALTER TABLE "EraseJobs" ADD "LeaseUntil" timestamp with time zone;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    CREATE INDEX "IX_MediaAssets_ExpiresAt" ON "MediaAssets" ("ExpiresAt") WHERE "ExpiresAt" IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    CREATE INDEX "IX_ExportJobs_LeaseUntil_Status" ON "ExportJobs" ("LeaseUntil", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    CREATE INDEX "IX_EraseJobs_LeaseUntil_Status" ON "EraseJobs" ("LeaseUntil", "Status");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261210202028_Round4bFeatures') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261210202028_Round4bFeatures', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211020925_Round4cFeatures') THEN
    CREATE TABLE "MediaPlaybackStats" (
        "MediaAssetId" uuid NOT NULL,
        "Hour" timestamp with time zone NOT NULL,
        "Plays" integer NOT NULL,
        "WatchSeconds" bigint NOT NULL,
        "Completes" integer NOT NULL,
        "BufferingCount" integer NOT NULL,
        "Errors" integer NOT NULL,
        "CompletionSum" double precision NOT NULL,
        "CompletionSamples" integer NOT NULL,
        CONSTRAINT "PK_MediaPlaybackStats" PRIMARY KEY ("MediaAssetId", "Hour"),
        CONSTRAINT "FK_MediaPlaybackStats_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211020925_Round4cFeatures') THEN
    CREATE INDEX "IX_MediaPlaybackStats_Hour" ON "MediaPlaybackStats" ("Hour");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211020925_Round4cFeatures') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261211020925_Round4cFeatures', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211034205_Round4dFeatures') THEN
    ALTER TABLE "MediaAssets" ADD "EraseJobId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211034205_Round4dFeatures') THEN
    CREATE TABLE "QuotaWarningStates" (
        "TenantId" character varying(128) NOT NULL,
        "LastWarningPercent" integer NOT NULL,
        CONSTRAINT "PK_QuotaWarningStates" PRIMARY KEY ("TenantId")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211034205_Round4dFeatures') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261211034205_Round4dFeatures', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211040514_Round4eFeatures') THEN
    ALTER TABLE "MediaAssets" ADD "ChosenCoverTimeSeconds" double precision;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211040514_Round4eFeatures') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261211040514_Round4eFeatures', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211095515_Round6Editing') THEN
    ALTER TABLE "MediaAssets" ADD "DerivedFromMediaId" uuid;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211095515_Round6Editing') THEN
    CREATE TABLE "EditJobs" (
        "Id" uuid NOT NULL,
        "SourceMediaId" uuid NOT NULL,
        "ResultMediaId" uuid,
        "TenantId" character varying(128) NOT NULL,
        "OwnerId" text,
        "Preview" boolean NOT NULL,
        "Status" integer NOT NULL,
        "ProgressPercent" integer NOT NULL,
        "EditJson" jsonb NOT NULL,
        "ErrorCode" character varying(64),
        "CreatedAt" timestamp with time zone NOT NULL,
        "StartedAt" timestamp with time zone,
        "CompletedAt" timestamp with time zone,
        "LockedUntil" timestamp with time zone,
        "ReservedBytes" bigint NOT NULL,
        "QuotaReserved" boolean NOT NULL,
        CONSTRAINT "PK_EditJobs" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_EditJobs_MediaAssets_ResultMediaId" FOREIGN KEY ("ResultMediaId") REFERENCES "MediaAssets" ("Id") ON DELETE SET NULL,
        CONSTRAINT "FK_EditJobs_MediaAssets_SourceMediaId" FOREIGN KEY ("SourceMediaId") REFERENCES "MediaAssets" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211095515_Round6Editing') THEN
    CREATE INDEX "IX_EditJobs_ResultMediaId" ON "EditJobs" ("ResultMediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211095515_Round6Editing') THEN
    CREATE INDEX "IX_EditJobs_SourceMediaId" ON "EditJobs" ("SourceMediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211095515_Round6Editing') THEN
    CREATE INDEX "IX_EditJobs_Status_LockedUntil" ON "EditJobs" ("Status", "LockedUntil");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211095515_Round6Editing') THEN
    CREATE INDEX "IX_EditJobs_TenantId_Status_CreatedAt" ON "EditJobs" ("TenantId", "Status", "CreatedAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211095515_Round6Editing') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261211095515_Round6Editing', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    ALTER TABLE "MediaAssets" ADD "ApplyWatermark" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    ALTER TABLE "MediaAssets" ADD "BlockedCountriesJson" jsonb NOT NULL DEFAULT '{}';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    ALTER TABLE "MediaAssets" ADD "FocalX" double precision;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    ALTER TABLE "MediaAssets" ADD "FocalY" double precision;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    ALTER TABLE "MediaAssets" ADD "IsAiGenerated" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    ALTER TABLE "MediaAssets" ADD "Label" character varying(64);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    ALTER TABLE "MediaAssets" ADD "MinViewerAge" integer;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    CREATE TABLE "MediaCollections" (
        "Id" uuid NOT NULL,
        "TenantId" character varying(128) NOT NULL,
        "Name" character varying(255) NOT NULL,
        "Description" character varying(2000),
        "ParentId" uuid,
        "SortOrder" integer NOT NULL,
        "CoverMediaId" uuid,
        "CreatedBy" text,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaCollections" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaCollections_MediaCollections_ParentId" FOREIGN KEY ("ParentId") REFERENCES "MediaCollections" ("Id") ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    CREATE TABLE "MediaCollectionItems" (
        "CollectionId" uuid NOT NULL,
        "MediaId" uuid NOT NULL,
        "SortOrder" integer NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaCollectionItems" PRIMARY KEY ("CollectionId", "MediaId"),
        CONSTRAINT "FK_MediaCollectionItems_MediaAssets_MediaId" FOREIGN KEY ("MediaId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE,
        CONSTRAINT "FK_MediaCollectionItems_MediaCollections_CollectionId" FOREIGN KEY ("CollectionId") REFERENCES "MediaCollections" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_MinViewerAge" ON "MediaAssets" ("TenantId", "MinViewerAge");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    CREATE INDEX "IX_MediaCollectionItems_CollectionId_SortOrder" ON "MediaCollectionItems" ("CollectionId", "SortOrder");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    CREATE INDEX "IX_MediaCollectionItems_MediaId" ON "MediaCollectionItems" ("MediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    CREATE INDEX "IX_MediaCollections_ParentId" ON "MediaCollections" ("ParentId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    CREATE INDEX "IX_MediaCollections_TenantId_ParentId_SortOrder" ON "MediaCollections" ("TenantId", "ParentId", "SortOrder");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211102418_Round7CollectionsRestrictions') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261211102418_Round7CollectionsRestrictions', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    ALTER TABLE "UploadSessions" ADD "ApplyWatermark" boolean;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    ALTER TABLE "UploadSessions" ADD "FocalX" double precision;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    ALTER TABLE "UploadSessions" ADD "FocalY" double precision;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    ALTER TABLE "MediaAssets" ADD "PerceptualHash" character varying(16);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    CREATE TABLE "MediaCounterNotices" (
        "Id" uuid NOT NULL,
        "MediaAssetId" uuid NOT NULL,
        "TenantId" character varying(128) NOT NULL,
        "ClaimantReference" character varying(256) NOT NULL,
        "Notes" character varying(4000),
        "SubmittedBy" character varying(128) NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaCounterNotices" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaCounterNotices_MediaAssets_MediaAssetId" FOREIGN KEY ("MediaAssetId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    CREATE INDEX "IX_MediaAssets_TenantId_PerceptualHash" ON "MediaAssets" ("TenantId", "PerceptualHash");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    CREATE INDEX "IX_MediaCounterNotices_MediaAssetId_CreatedAt" ON "MediaCounterNotices" ("MediaAssetId", "CreatedAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261211141512_Round7NearDuplicateCounterNotice') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261211141512_Round7NearDuplicateCounterNotice', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213091456_Round14Integration') THEN
    ALTER TABLE "UploadSessions" ADD "AltText" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213091456_Round14Integration') THEN
    ALTER TABLE "UploadSessions" ADD "IsPublic" boolean;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213091456_Round14Integration') THEN
    ALTER TABLE "UploadSessions" ADD "TagsJson" text NOT NULL DEFAULT '';
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213091456_Round14Integration') THEN
    ALTER TABLE "UploadSessions" ADD "Title" text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213091456_Round14Integration') THEN
    ALTER TABLE "MediaAssets" ADD "IsPending" boolean NOT NULL DEFAULT FALSE;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213091456_Round14Integration') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261213091456_Round14Integration', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213110532_BusinessShowcases') THEN
    CREATE TABLE "MediaShowcases" (
        "Id" uuid NOT NULL,
        "BusinessId" uuid NOT NULL,
        "TenantId" character varying(128) NOT NULL,
        "Title" character varying(255) NOT NULL,
        "Description" character varying(2000),
        "IsPublished" boolean NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        "UpdatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_MediaShowcases" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213110532_BusinessShowcases') THEN
    CREATE TABLE "MediaShowcaseItems" (
        "Id" uuid NOT NULL,
        "ShowcaseId" uuid NOT NULL,
        "MediaId" uuid NOT NULL,
        "Caption" character varying(1000),
        "SortOrder" integer NOT NULL,
        CONSTRAINT "PK_MediaShowcaseItems" PRIMARY KEY ("Id"),
        CONSTRAINT "FK_MediaShowcaseItems_MediaAssets_MediaId" FOREIGN KEY ("MediaId") REFERENCES "MediaAssets" ("Id") ON DELETE CASCADE,
        CONSTRAINT "FK_MediaShowcaseItems_MediaShowcases_ShowcaseId" FOREIGN KEY ("ShowcaseId") REFERENCES "MediaShowcases" ("Id") ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213110532_BusinessShowcases') THEN
    CREATE INDEX "IX_MediaShowcaseItems_MediaId" ON "MediaShowcaseItems" ("MediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213110532_BusinessShowcases') THEN
    CREATE UNIQUE INDEX "IX_MediaShowcaseItems_ShowcaseId_MediaId" ON "MediaShowcaseItems" ("ShowcaseId", "MediaId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213110532_BusinessShowcases') THEN
    CREATE INDEX "IX_MediaShowcaseItems_ShowcaseId_SortOrder" ON "MediaShowcaseItems" ("ShowcaseId", "SortOrder");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213110532_BusinessShowcases') THEN
    CREATE INDEX "IX_MediaShowcases_BusinessId_TenantId" ON "MediaShowcases" ("BusinessId", "TenantId");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213110532_BusinessShowcases') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261213110532_BusinessShowcases', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213121400_Round15PersistentIdempotency') THEN
    CREATE TABLE "IdempotencyRecords" (
        "Id" uuid NOT NULL,
        "TenantId" character varying(128) NOT NULL,
        "Method" character varying(16) NOT NULL,
        "Path" character varying(512) NOT NULL,
        "Query" character varying(2048) NOT NULL,
        "Key" character varying(128) NOT NULL,
        "RequestHash" character varying(64) NOT NULL,
        "State" character varying(16) NOT NULL,
        "StatusCode" integer,
        "ContentType" character varying(256),
        "ResponseBody" bytea,
        "LockedUntil" timestamp with time zone NOT NULL,
        "ExpiresAt" timestamp with time zone NOT NULL,
        "CreatedAt" timestamp with time zone NOT NULL,
        CONSTRAINT "PK_IdempotencyRecords" PRIMARY KEY ("Id")
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213121400_Round15PersistentIdempotency') THEN
    CREATE INDEX "IX_IdempotencyRecords_ExpiresAt" ON "IdempotencyRecords" ("ExpiresAt");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213121400_Round15PersistentIdempotency') THEN
    CREATE UNIQUE INDEX "IX_IdempotencyRecords_TenantId_Method_Path_Query_Key" ON "IdempotencyRecords" ("TenantId", "Method", "Path", "Query", "Key");
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261213121400_Round15PersistentIdempotency') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261213121400_Round15PersistentIdempotency', '10.0.15');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220120000_AccountJobAttempts') THEN
    ALTER TABLE "EraseJobs" ADD "Attempts" integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220120000_AccountJobAttempts') THEN
    ALTER TABLE "ExportJobs" ADD "Attempts" integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220120000_AccountJobAttempts') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261220120000_AccountJobAttempts', '10.0.15');
    END IF;
END $EF$;
COMMIT;

