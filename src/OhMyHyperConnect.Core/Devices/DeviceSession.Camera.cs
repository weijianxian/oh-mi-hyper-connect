using System.Threading.Channels;
using OhMyHyperConnect.Core.Transfers;

namespace OhMyHyperConnect.Core.Devices;

public sealed partial class DeviceSession
{
    private Task<string?> _cameraTask = Task.FromResult<string?>(null);
    private CancellationTokenSource? _cameraStop;
    private Func<CameraSelection, bool>? _switchCamera;
    private CameraResolution _cameraResolution;

    public bool CanSelectCameraResolution => transport is IDeviceCameraResolutionTransport;

    public Task<string?> StartCameraAsync(IProgress<CameraProgress> progress, Action<CameraLens, CameraFrame> display)
    {
        ArgumentNullException.ThrowIfNull(display);
        return StartCameraWithResolutionAsync(progress, (selection, frame) => display(selection.Lens, frame));
    }

    public Task<string?> StartCameraWithResolutionAsync(IProgress<CameraProgress> progress,
        Action<CameraSelection, CameraFrame> display, Func<CameraSelection, bool>? needsKeyFrame = null)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(display);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (transport is not IDeviceCameraTransport camera)
                return Task.FromResult<string?>("当前连接不支持手机相机。");
            if (!_screenTask.IsCompleted)
                return Task.FromResult<string?>("请先结束这台手机的投屏。");
            if (!_cameraTask.IsCompleted)
                return Task.FromResult<string?>("这台手机的相机仍在使用中。");

            WithdrawScreenInvitation();
            _cameraStop?.Dispose();
            var stop = _cameraStop = new CancellationTokenSource();
            var token = stop.Token;
            _cameraResolution = CameraResolution.P720;
            void Display(CameraSelection selection, CameraFrame frame)
            {
                if (!token.IsCancellationRequested) display(selection, frame);
            }

            if (camera is IDeviceCameraResolutionTransport adjustable)
            {
                var switches = Channel.CreateBounded<CameraSelection>(1);
                _switchCamera = switches.Writer.TryWrite;
                return _cameraTask = PreviewCameraAsync(() => adjustable.PreviewCameraWithResolutionAsync(
                    device, switches.Reader, progress, Display, token, needsKeyFrame), switches.Writer, stop);
            }

            var lenses = Channel.CreateBounded<CameraLens>(1);
            _switchCamera = selection => selection.Resolution == CameraResolution.P720 &&
                lenses.Writer.TryWrite(selection.Lens);
            return _cameraTask = PreviewCameraAsync(() => camera.PreviewCameraAsync(device, lenses.Reader,
                progress, (lens, frame) => Display(new CameraSelection(lens), frame), token), lenses.Writer, stop);
        }
    }

    public bool TrySwitchCamera(CameraLens lens) => TrySwitchCamera(lens, null);

    public bool TrySwitchCamera(CameraLens lens, CameraResolution? resolution)
    {
        lock (_gate)
        {
            var selection = new CameraSelection(lens, resolution ?? _cameraResolution);
            if (lens is not (CameraLens.Rear or CameraLens.Front) ||
                selection.Resolution is not (CameraResolution.P720 or CameraResolution.P1080) ||
                _cameraTask.IsCompleted || _switchCamera?.Invoke(selection) != true)
                return false;
            _cameraResolution = selection.Resolution;
            return true;
        }
    }

    public void StopCamera()
    {
        lock (_gate)
        {
            if (_cameraStop == null) return;
            _switchCamera = null;
            _cameraTask = CancelAsync(_cameraStop, _cameraTask);
            _cameraStop = null;
        }
    }

    private async Task<string?> PreviewCameraAsync<T>(Func<Task> preview, ChannelWriter<T> switches,
        CancellationTokenSource stop)
    {
        var token = stop.Token;
        try
        {
            await Task.Run(preview, token).ConfigureAwait(false);
            return token.IsCancellationRequested ? null : "手机已结束相机预览。";
        }
        catch (Exception) when (token.IsCancellationRequested) { return null; }
        catch (CameraUnavailableException error) { return error.Message; }
        catch (TransferDeviceUnavailableException error) { return error.Message; }
        catch (TimeoutException) { return "连接手机相机超时，请检查手机后重试。"; }
        catch (OperationCanceledException) { return "手机相机连接已断开。"; }
        catch (Exception) { return "无法打开手机相机，请检查手机的互联互通设置和网络连接。"; }
        finally
        {
            switches.TryComplete();
            lock (_gate)
            {
                if (_cameraStop == stop) _switchCamera = null;
            }
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }
}
