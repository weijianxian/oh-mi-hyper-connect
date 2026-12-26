using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using OhMyHyperConnect.Core.Cloud;
using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Core.Transfers;
using OhMyHyperConnect.ViewModels;

namespace OhMyHyperConnect.Diagnostics;

internal sealed class DiagnosticsReport
{
    private readonly ReadOnlyMemory<byte> _json;

    private DiagnosticsReport(ReadOnlyMemory<byte> json) => _json = json;

    // 在点击时同步读取 UI 快照。只写明列的数值、布尔值和枚举名，不序列化业务对象。
    internal static DiagnosticsReport Capture(MainViewModel model, CloudViewModel cloud)
    {
        var buffer = new ArrayBufferWriter<byte>(2048);
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteNumber("schemaVersion", 1);
            WriteEnvironment(json);
            WriteTransfers(json, model);
            WriteDeviceFeatures(json, model.DeviceCards);
            WriteCloud(json, cloud);
            json.WriteEndObject();
        }
        return new DiagnosticsReport(buffer.WrittenMemory);
    }

    private static void WriteEnvironment(Utf8JsonWriter json)
    {
        var assembly = typeof(App).Assembly;
        var fileVersion = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if (!Version.TryParse(fileVersion, out var version))
            version = assembly.GetName().Version ?? new Version(0, 0);

        json.WriteStartObject("environment");
        WriteVersion(json, "appVersion", version);
        WriteVersion(json, "windowsVersion", Environment.OSVersion.Version);
        json.WriteString("osArchitecture", Enum.GetName(RuntimeInformation.OSArchitecture) ?? "Unknown");
        json.WriteString("processArchitecture", Enum.GetName(RuntimeInformation.ProcessArchitecture) ?? "Unknown");
        json.WriteEndObject();
    }

    private static void WriteVersion(Utf8JsonWriter json, string name, Version version)
    {
        json.WriteStartObject(name);
        json.WriteNumber("major", version.Major);
        json.WriteNumber("minor", version.Minor);
        if (version.Build >= 0) json.WriteNumber("build", version.Build);
        if (version.Revision >= 0) json.WriteNumber("revision", version.Revision);
        json.WriteEndObject();
    }

    private static void WriteTransfers(Utf8JsonWriter json, MainViewModel model)
    {
        // 退出时传输记录会等旧会话释放后才清空。
        IReadOnlyList<TransferItemViewModel> tasks = model.IsSignedIn ? model.Transfers : [];
        int sending = 0, receiving = 0;
        var phases = new Dictionary<TransferPhase, int>();
        foreach (var task in tasks)
        {
            phases[task.Phase] = phases.GetValueOrDefault(task.Phase) + 1;
            if (!task.IsActive) continue;
            if (task.Direction == TransferDirection.Send) sending++;
            if (task.Direction == TransferDirection.Receive) receiving++;
        }

        json.WriteStartObject("transfers");
        json.WriteBoolean("sessionRunning", model.IsSignedIn);
        json.WriteBoolean("changingAccount", model.IsChangingAccount);
        json.WriteBoolean("discovering", model.IsSignedIn && model.IsDiscovering);
        json.WriteBoolean("discoveryFailed", model.IsSignedIn && model.DiscoveryError != null);
        json.WriteNumber("connectedDevices", model.DeviceCards.Count);
        json.WriteNumber("totalTasks", tasks.Count);
        json.WriteNumber("activeSends", sending);
        json.WriteNumber("activeReceives", receiving);
        json.WriteNumber("preparing", phases.GetValueOrDefault(TransferPhase.Preparing));
        json.WriteNumber("awaitingConfirmation", phases.GetValueOrDefault(TransferPhase.WaitingForConfirmation));
        json.WriteNumber("transferring", phases.GetValueOrDefault(TransferPhase.Transferring));
        json.WriteNumber("verifying", phases.GetValueOrDefault(TransferPhase.Verifying));
        json.WriteNumber("completed", phases.GetValueOrDefault(TransferPhase.Completed));
        json.WriteNumber("failed", phases.GetValueOrDefault(TransferPhase.Failed));
        json.WriteNumber("declined", phases.GetValueOrDefault(TransferPhase.Declined));
        json.WriteNumber("cancelled", phases.GetValueOrDefault(TransferPhase.Cancelled));
        json.WriteEndObject();
    }

    private static void WriteDeviceFeatures(Utf8JsonWriter json, IReadOnlyList<DeviceViewModel> devices)
    {
        json.WriteStartObject("screen");
        json.WriteNumber("connecting", devices.Count(d => d.Screen == ScreenPhase.Connecting));
        json.WriteNumber("playing", devices.Count(d => d.Screen == ScreenPhase.Playing));
        json.WriteNumber("stopping", devices.Count(d => d.Screen == ScreenPhase.Stopping));
        json.WriteNumber("devicesWithError", devices.Count(d => d.HasScreenError));
        json.WriteEndObject();

        json.WriteStartObject("clipboard");
        json.WriteNumber("enabledDevices", devices.Count(d => d.ClipboardEnabled));
        json.WriteNumber("runningTasks", devices.Count(d => d.ClipboardTaskRunning));
        json.WriteNumber("readyDevices", devices.Count(d => d.ClipboardReady && d.ClipboardTaskRunning));
        json.WriteNumber("imagesEnabledDevices", devices.Count(d => d.ClipboardEnabled && d.ClipboardFormats.Images));
        json.WriteNumber("htmlEnabledDevices", devices.Count(d => d.ClipboardEnabled && d.ClipboardFormats.Html));
        json.WriteEndObject();

        var enabled = devices.Where(d => d.NotificationsEnabled).ToArray();
        var states = enabled.Where(d => d.NotificationTaskRunning)
            .Select(d => d.NotificationState).OfType<NotificationSubscription>().ToArray();
        json.WriteStartObject("notifications");
        json.WriteNumber("enabledDevices", enabled.Length);
        json.WriteNumber("runningTasks", enabled.Count(d => d.NotificationTaskRunning));
        json.WriteNumber("awaitingPermission", states.Count(s => s.Phase == NotificationPhase.AwaitingPermission));
        json.WriteNumber("awaitingForward", states.Count(s => s.Phase == NotificationPhase.AwaitingForward));
        json.WriteNumber("confirmed", states.Count(s => s.Phase == NotificationPhase.Confirmed));
        json.WriteNumber("receiving", states.Count(s => s.Phase == NotificationPhase.Receiving));
        json.WriteNumber("selectedApps", enabled.Sum(d => d.NotificationPackages.Count));
        json.WriteNumber("confirmedApps", states.Sum(s => s.Packages.Count));
        json.WriteNumber("notInstalledApps", states.Sum(s => s.NotInstalled.Count));
        json.WriteNumber("appsWithDeliveries", states.Sum(s => s.Deliveries.Count));
        json.WriteNumber("appsWithDisplayFailures", states.Sum(s => s.Deliveries.Values.Count(error => error != null)));
        json.WriteEndObject();
    }

    private static void WriteCloud(Utf8JsonWriter json, CloudViewModel cloud)
    {
        var status = cloud.Status;
        json.WriteStartObject("cloud");
        json.WriteBoolean("signedIn", status.IsSignedIn);
        json.WriteBoolean("driveConnected", status.IsConnected);
        json.WriteBoolean("rootProtected", status.IsRootProtected);
        json.WriteString("operation", cloud.Operation is { } operation ? Enum.GetName(operation) ?? "Unknown" : "Idle");
        json.WriteBoolean("readingQuota", cloud.ReadingQuota);
        json.WriteBoolean("readingFiles", cloud.ReadingFiles);
        json.WriteBoolean("hasError", cloud.HasError);
        json.WriteNumber("availableItems", status.ItemCount);
        json.WriteNumber("protectedItems", status.ProtectedCount);
        json.WriteEndObject();
    }

    internal async Task SaveAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Path.GetPathRoot(path) is not { Length: 3 } root || root[1] != ':' ||
            Path.GetDirectoryName(path) is not { Length: > 0 } directory ||
            !CloudEntry.IsValidName(Path.GetFileName(path)) ||
            !string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException();

        // 选择器已提示覆盖。原本不存在的文件在写入过程中出现时，保留它并报告冲突。
        var replace = File.Exists(path);
        var temporary = Path.Join(directory, $".omhc-{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous);
        try
        {
            await using (output)
            {
                await output.WriteAsync(_json, token);
                await output.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: replace);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
