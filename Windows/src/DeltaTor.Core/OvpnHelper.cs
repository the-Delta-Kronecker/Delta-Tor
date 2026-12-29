using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// Host side of the <c>ovpn-helper.exe</c> pipe protocol. One helper process
/// owns one OpenVPN session: the handshake config goes in over stdin, inbound
/// IP packets and events come back over stdout, and outbound TUN packets are
/// written as framed messages on stdin.
/// </summary>
public sealed class OvpnHelper : IDisposable
{
    private const string Tag = "OvpnHelper";
    private const int MaxFrame = 16 * 1024 * 1024;
    private const int HandshakeTimeoutMs = 150_000;

    private readonly Process _process;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly object _writeLock = new();
    private readonly Action<string> _log;
    private readonly Action<byte[]> _onPacket;
    private readonly Action<string> _onEnded;
    private readonly ManualResetEventSlim _handshakeDone = new(false);
    private readonly Thread _reader;
    private readonly Thread _stderr;
    private string? _info;
    private string? _error;
    private volatile bool _closing;
    private int _ended;

    public string Info => _info ?? "";

    private OvpnHelper(Process process, Action<string> log, Action<byte[]> onPacket, Action<string> onEnded)
    {
        _process = process;
        _input = process.StandardInput.BaseStream;
        _output = process.StandardOutput.BaseStream;
        _log = log;
        _onPacket = onPacket;
        _onEnded = onEnded;

        _stderr = new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = process.StandardError.ReadLine()) != null)
                {
                    if (line.Length > 0) AppLog.D(Tag, line);
                }
            }
            catch { /* process gone */ }
        })
        { IsBackground = true, Name = "ovpn-stderr" };
        _stderr.Start();

        _reader = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "ovpn-reader"
        };
    }

    private static string HelperPath =>
        Path.Combine(AppContext.BaseDirectory, "ovpn-helper.exe");

    /// <summary>
    /// Start a session and wait for the handshake to complete. Blocks the
    /// calling thread (run it from a worker), and honours <paramref name="token"/>
    /// by killing the helper while it is still connecting.
    /// </summary>
    public static OvpnHelper Start(
        string configText,
        int socksPort,
        int dnsPort,
        Action<string> log,
        Action<byte[]> onPacket,
        Action<string> onEnded,
        CancellationToken token)
    {
        var exe = HelperPath;
        if (!File.Exists(exe))
            throw new FileNotFoundException("OpenVPN helper is missing", exe);

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--socks-port");
        psi.ArgumentList.Add(socksPort.ToString());
        psi.ArgumentList.Add("--dns-port");
        psi.ArgumentList.Add(dnsPort.ToString());

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException("could not start OpenVPN helper");
        var helper = new OvpnHelper(process, log, onPacket, onEnded);
        try
        {
            helper.WriteConfigFrame(configText);
            helper._reader.Start();

            var deadline = Environment.TickCount64 + HandshakeTimeoutMs;
            while (!helper._handshakeDone.Wait(50))
            {
                if (token.IsCancellationRequested)
                {
                    helper.Kill();
                    throw new OperationCanceledException(token);
                }
                if (process.HasExited || Environment.TickCount64 > deadline) break;
            }

            if (helper._info is null)
            {
                var reason = helper._error ?? "OpenVPN handshake failed";
                helper.Kill();
                throw new InvalidOperationException(reason);
            }
            return helper;
        }
        catch (OperationCanceledException)
        {
            helper.Kill();
            throw;
        }
        catch
        {
            helper.Kill();
            throw;
        }
    }

    private void WriteConfigFrame(string configText)
    {
        var bytes = Encoding.UTF8.GetBytes(configText);
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, bytes.Length);
        lock (_writeLock)
        {
            _input.Write(len, 0, 4);
            _input.Write(bytes, 0, bytes.Length);
            _input.Flush();
        }
    }

    public bool WritePacket(byte[] data, int count)
    {
        if (_closing || count <= 0) return false;
        var head = new byte[5];
        head[0] = (byte)'P';
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(1), count);
        lock (_writeLock)
        {
            try
            {
                _input.Write(head, 0, head.Length);
                _input.Write(data, 0, count);
                _input.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private void ReadLoop()
    {
        try
        {
            while (true)
            {
                var type = _output.ReadByte();
                if (type < 0) break;
                var lenBuf = new byte[4];
                if (!ReadExact(_output, lenBuf, 4)) break;
                var len = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
                if (len < 0 || len > MaxFrame) break;
                var payload = new byte[len];
                if (len > 0 && !ReadExact(_output, payload, len)) break;

                switch ((char)type)
                {
                    case 'L':
                        var line = Encoding.UTF8.GetString(payload);
                        if (line.Length > 0) _log(line);
                        break;
                    case 'I':
                        _info = Encoding.UTF8.GetString(payload);
                        SignalHandshake();
                        break;
                    case 'E':
                        _error = Encoding.UTF8.GetString(payload);
                        SignalHandshake();
                        if (_info is not null) End(_error);
                        break;
                    case 'P':
                        if (payload.Length > 0) _onPacket(payload);
                        break;
                    case 'S':
                        End(Encoding.UTF8.GetString(payload));
                        break;
                }
            }
        }
        catch
        {
            // pipe closed
        }
        finally
        {
            SignalHandshake();
            if (!_closing) End(_error ?? "OpenVPN helper exited");
        }
    }

    private void SignalHandshake()
    {
        try { _handshakeDone.Set(); } catch (ObjectDisposedException) { /* stopped */ }
    }

    private void End(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        try { _onEnded(reason); } catch { /* callback failure must not kill the reader */ }
    }

    public void Stop()
    {
        if (_closing) return;
        _closing = true;

        try
        {
            var head = new byte[5];
            head[0] = (byte)'Q';
            lock (_writeLock)
            {
                _input.Write(head, 0, head.Length);
                _input.Flush();
            }
        }
        catch { /* helper already gone */ }

        try { _input.Close(); } catch { /* already closed */ }
        try
        {
            if (!_process.WaitForExit(1000))
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch { /* already gone */ }

        try { _reader.Join(500); } catch { /* ignore */ }
    }

    private void Kill()
    {
        _closing = true;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch { /* already gone */ }
        try { _input.Close(); } catch { /* ignore */ }
    }

    public void Dispose()
    {
        Stop();
        try { _process.Dispose(); } catch { /* ignore */ }
        _handshakeDone.Dispose();
    }

    /// <summary>
    /// Full handshake probe of one config through the Tor SOCKS port. Returns
    /// the measured handshake time in ms, or -1 on failure.
    /// </summary>
    public static int Probe(string configText, int socksPort, int timeoutMs, Action<string>? log = null)
    {
        var exe = HelperPath;
        if (!File.Exists(exe)) return -1;

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--probe");
        psi.ArgumentList.Add("--socks-port");
        psi.ArgumentList.Add(socksPort.ToString());
        psi.ArgumentList.Add("--timeout-ms");
        psi.ArgumentList.Add(timeoutMs.ToString());

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null) return -1;

            var input = process.StandardInput.BaseStream;
            var output = process.StandardOutput.BaseStream;
            var bytes = Encoding.UTF8.GetBytes(configText);
            var len = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, bytes.Length);
            input.Write(len, 0, 4);
            input.Write(bytes, 0, bytes.Length);
            input.Flush();

            // Drain stderr so the helper can never block on a full pipe.
            _ = Task.Run(() =>
            {
                try
                {
                    string? line;
                    while ((line = process.StandardError.ReadLine()) != null)
                    {
                        if (line.Length > 0) AppLog.D(Tag, line);
                    }
                }
                catch { /* gone */ }
            });

            var readTask = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        var type = output.ReadByte();
                        if (type < 0) return -1;
                        var lenBuf = new byte[4];
                        if (!ReadExact(output, lenBuf, 4)) return -1;
                        var n = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
                        if (n < 0 || n > MaxFrame) return -1;
                        var payload = new byte[n];
                        if (n > 0 && !ReadExact(output, payload, n)) return -1;
                        switch ((char)type)
                        {
                            case 'L':
                                log?.Invoke(Encoding.UTF8.GetString(payload));
                                break;
                            case 'R':
                                return int.TryParse(Encoding.UTF8.GetString(payload), out var ms)
                                    ? Math.Max(1, ms)
                                    : -1;
                            case 'E':
                                log?.Invoke(Encoding.UTF8.GetString(payload));
                                return -1;
                        }
                    }
                }
                catch
                {
                    return -1;
                }
            });

            var waitMs = Math.Max(1000, timeoutMs) + 15_000;
            if (!readTask.Wait(waitMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* gone */ }
                return -1;
            }
            return readTask.Result;
        }
        catch
        {
            return -1;
        }
        finally
        {
            try
            {
                if (process is not null)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                    process.Dispose();
                }
            }
            catch { /* ignore */ }
        }
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int count)
    {
        var off = 0;
        while (off < count)
        {
            var n = stream.Read(buffer, off, count - off);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }
}
