using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OhMyHyperConnect.Core.Devices;

namespace OhMyHyperConnect.Transfer.Protocol;

/// <summary>一个只读会话独占一个 SMB 进程。只通过继承的匿名管道交换请求和响应。</summary>
internal sealed class SmbReadProcess : IDisposable
{
    private readonly Process _process;
    private readonly BinaryReader _output;
    private readonly BinaryWriter _input;
    private bool _complete = true;

    internal bool IsReady => _complete && !_process.HasExited;

    internal SmbReadProcess()
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SmbReader.exe"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        try
        {
            _process = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            throw new RemoteFileException("无法启动手机文件读取工具，请检查应用文件是否完整。");
        }
        _input = new BinaryWriter(_process.StandardInput.BaseStream);
        _output = new BinaryReader(new BufferedStream(_process.StandardOutput.BaseStream, 65536));
    }

    internal void Connect(IPAddress address, XiaomiRemoteFileGrant grant, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        Send(new
        {
            command = "connect", address = address.ToString(), port = grant.Port,
            user = grant.UserName, password = grant.Password
        }, timeout.Token);
        if (Receive(timeout.Token).Length != 0) throw new InvalidDataException();
    }

    internal void Send(object command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsReady) throw new RemoteFileException("手机文件共享已结束，请重新连接。");
        _complete = false;
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(command);
        using var stop = token.UnsafeRegister(static state => ((SmbReadProcess)state!).Stop(), this);
        try
        {
            if (data.Length > 65536) throw new InvalidDataException();
            _input.Write(data.Length);
            _input.Write(data);
            _input.Flush();
        }
        catch (IOException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    // 长度为零表示命令完整结束。负数是终态错误。中途取消或本地落盘失败后，须清理未读的旧流。
    internal byte[] Receive(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_complete) throw new InvalidOperationException();
        using var stop = token.UnsafeRegister(static state => ((SmbReadProcess)state!).Stop(), this);
        try
        {
            int length = _output.ReadInt32();
            if (length > 65536) throw new InvalidDataException();
            if (length > 0)
            {
                byte[] data = new byte[length];
                _output.BaseStream.ReadExactly(data);
                token.ThrowIfCancellationRequested();
                return data;
            }
            _complete = length is 0 or -2 or -3 or -4;
            return length switch
            {
                0 => [],
                -2 => throw new RemoteFileException("手机限制了此目录或文件的访问。"),
                -3 => throw new RemoteFileException("手机文件已变化，请刷新列表后重试。"),
                -4 => throw new RemoteFileException("目录项目过多，请按分类浏览。"),
                -5 => throw new RemoteFileException("手机未接受本次文件共享凭据，请重新连接。"),
                -6 => throw new RemoteFileException("无法连接手机文件共享，请检查局域网连接。"),
                _ => throw new RemoteFileException("无法读取手机文件，请刷新列表或重新连接。")
            };
        }
        catch (IOException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }

    private void Stop()
    {
        try
        {
            if (!_process.HasExited) _process.Kill();
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
    }

    public void Dispose()
    {
        try
        {
            _input.Dispose();
            if (!_complete || !_process.WaitForExit(300)) Stop();
        }
        catch (IOException) { Stop(); }
        finally
        {
            _output.Dispose();
            _process.Dispose();
        }
    }
}
