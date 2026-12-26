using System.Runtime.InteropServices;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Devices;

/// <summary>由宿主在设备间共用，只有发起本次播放的句柄才能停止提示音。</summary>
internal sealed class LocalRingAudio : ILocalRingAudio
{
    private const uint SoundAsync = 0x0001, NoDefault = 0x0002, Loop = 0x0008, NoStop = 0x0010;
    private const uint Alias = 0x00010000, SystemSound = 0x00200000;
    private readonly Lock _gate = new();
    private Playback? _active;

    public IDisposable? TryStart()
    {
        lock (_gate)
        {
            if (_active != null) return null;
            // 使用用户当前声音方案中的系统提示音，允许随时停止正在播放的声音。
            if (!PlaySoundW("SystemExclamation", 0, Alias | SystemSound | SoundAsync | NoDefault | NoStop | Loop))
                return null;
            return _active = new Playback(this);
        }
    }

    private sealed class Playback(LocalRingAudio owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (owner._active != this) return;
                owner._active = null;
                if (!PlaySoundW(null, 0, 0)) throw new IOException("无法停止系统提示音。");
            }
        }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool PlaySoundW(string? sound, nint module, uint flags);
}
