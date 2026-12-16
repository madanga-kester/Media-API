using System.Text.Json;

namespace Media.Domain;

public enum EditJobStatus { Pending, Running, Completed, Failed, Cancelled }

public sealed class EditJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SourceMediaId { get; set; }
    public MediaAsset? SourceMedia { get; set; }
    public Guid? ResultMediaId { get; set; }
    public MediaAsset? ResultMedia { get; set; }
    public string TenantId { get; set; } = "";
    public string? OwnerId { get; set; }
    public bool Preview { get; set; }
    public EditJobStatus Status { get; set; } = EditJobStatus.Pending;
    public int ProgressPercent { get; set; }
    public string EditJson { get; set; } = "{}";
    public string? ErrorCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public long ReservedBytes { get; set; }
    public bool QuotaReserved { get; set; }
}
