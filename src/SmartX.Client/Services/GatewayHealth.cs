namespace SmartX.Client.Services;

public sealed record GatewayHealth(
    string Status,
    string Service,
    int Devices,
    long Packets,
    DateTimeOffset Utc);
