namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class XiaomiServiceRejectedException(string service, ulong status)
    : IOException($"Xiaomi phone rejected {service} ({status})")
{
    internal string Service { get; } = service;
    internal ulong Status { get; } = status;
}
