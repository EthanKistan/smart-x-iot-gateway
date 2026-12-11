namespace SmartX.Core.Models;

/// <summary>A configuration file, deployment photo or hardware log bound to a sensor profile.</summary>
public sealed class DeviceAttachment
{
    public required string Id { get; init; }
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset UploadedAt { get; init; }
    public required string Sha256 { get; init; }

    /// <summary>Server-relative path the client uses to fetch the stored file back.</summary>
    public string DownloadUrl => $"/api/sensors/attachments/{Id}";
}

/// <summary>Registration record for one physical or simulated Smart-X node.</summary>
public sealed class SensorProfile
{
    private readonly List<DeviceAttachment> _attachments = [];

    public required string MacAddress { get; init; }
    public required string DisplayName { get; set; }

    /// <summary>Deployment location expressed as a tier path, e.g. "Facility A / Zone 1 / Sub-Zone B".</summary>
    public required string Location { get; set; }

    public required SensorCategory Category { get; set; }
    public string Metric { get; set; } = "value";
    public string Unit { get; set; } = "";

    /// <summary>Inclusive operating envelope. Readings outside it are scored as anomalous.</summary>
    public double ExpectedMin { get; set; } = double.MinValue;
    public double ExpectedMax { get; set; } = double.MaxValue;

    public DateTimeOffset RegisteredAt { get; init; } = DateTimeOffset.UtcNow;
    public string? Notes { get; set; }

    public IReadOnlyList<DeviceAttachment> Attachments => _attachments;

    public void Attach(DeviceAttachment attachment) => _attachments.Add(attachment);

    public bool DetachAttachment(string attachmentId) => _attachments.RemoveAll(a => a.Id == attachmentId) > 0;
}
