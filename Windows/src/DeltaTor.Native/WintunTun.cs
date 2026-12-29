using System.Net;
using System.Runtime.InteropServices;
using DeltaTor.Core;
using DeltaTor.Core.Util;

namespace DeltaTor.Native;

/// <summary>
/// The chain's data plane: a dedicated Wintun adapter driven straight over
/// Wintun's C API, the Windows counterpart of the VpnService TUN the Android
/// OpenVPN core writes to. The OpenVPN core hands raw IP packets to this
/// adapter through the helper process; route bookkeeping is shared with
/// <see cref="ChainNetwork"/>.
/// </summary>
public sealed class WintunTun : IChainTun
{
    private const string Tag = "WintunTun";

    /// <summary>Session ring size: 4 MiB, inside Wintun's 128 KiB - 64 MiB range.</summary>
    private const uint RingCapacity = 0x0040_0000;

    /// <summary>Fixed adapter GUID so the machine sees the same NLA entry every run.</summary>
    private static Guid FixedGuid = new("D3A7B0C1-5E4F-4A2B-9C8D-1E2F3A4B5C6D");

    private const int ErrorNoMoreItems = 259;
    private const int ErrorBufferOverflow = 111;
    private const uint WaitTimeout = 258;

    private readonly object _gate = new();
    private readonly List<string> _dns = new();

    private IntPtr _adapter;
    private IntPtr _session;
    private IntPtr _readEvent;
    private string? _address;
    private bool _routeAll;
    private int _mtu = 1500;
    private volatile bool _closed;

    public void Configure(string address, int prefixLength, int mtu, IReadOnlyList<string> dns, bool routeAll)
    {
        lock (_gate)
        {
            _address = address;
            _mtu = mtu > 0 ? mtu : 1500;
            _routeAll = routeAll;
            _dns.Clear();
            foreach (var d in dns)
            {
                if (!string.IsNullOrWhiteSpace(d) && !_dns.Contains(d)) _dns.Add(d);
            }
        }
    }

    public bool Establish()
    {
        lock (_gate)
        {
            if (_closed || _session != IntPtr.Zero) return false;
            if (_address is null)
            {
                AppLog.W(Tag, "establish without an address");
                return false;
            }

            var name = ChainNetwork.AdapterName;
            var guid = FixedGuid;
            var adapter = WintunCreateAdapter(name, "DeltaTor", ref guid);
            if (adapter == IntPtr.Zero)
            {
                AppLog.W(Tag,
                    $"create adapter failed ({Marshal.GetLastWin32Error()}); opening the existing one");
                adapter = WintunOpenAdapter(name);
            }

            if (adapter == IntPtr.Zero)
            {
                AppLog.W(Tag, $"adapter {name} is not available ({Marshal.GetLastWin32Error()})");
                return false;
            }

            _adapter = adapter;
            var session = WintunStartSession(adapter, RingCapacity);
            if (session == IntPtr.Zero)
            {
                AppLog.W(Tag, $"start session failed ({Marshal.GetLastWin32Error()})");
                WintunCloseAdapter(adapter);
                _adapter = IntPtr.Zero;
                return false;
            }

            _session = session;
            _readEvent = WintunGetReadWaitEvent(session);

            // Order matters: the address must exist before routes can point at
            // the adapter, and DNS is only meaningful once it is configured.
            ChainNetwork.SetAdapterAddress(_address);
            ChainNetwork.SetAdapterMtu(_mtu);
            ChainNetwork.SetAdapterDns(_dns);
            if (_routeAll)
            {
                ChainNetwork.AddDefaultRoute();
                ChainNetwork.AddIpv6Blackholes();
            }

            AppLog.I(Tag,
                $"chain adapter up: {name} {_address}/32 mtu={_mtu} dns={string.Join(',', _dns)}");
            return true;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        while (!_closed)
        {
            var session = _session;
            if (session == IntPtr.Zero) return 0;

            var packet = WintunReceivePacket(session, out var size);
            if (packet != IntPtr.Zero)
            {
                try
                {
                    var length = (int)Math.Min(size, (uint)count);
                    Marshal.Copy(packet, buffer, offset, length);
                    return length;
                }
                finally
                {
                    WintunReleaseReceivePacket(session, packet);
                }
            }

            // ERROR_NO_MORE_ITEMS is the normal "ring empty" answer; wait for
            // the session's event instead of spinning.
            var eventHandle = _readEvent;
            if (eventHandle != IntPtr.Zero)
            {
                var waited = WaitForSingleObject(eventHandle, 200);
                if (waited == WaitTimeout) continue;
            }
            else
            {
                Thread.Sleep(20);
            }
        }

        return 0;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return;
        var deadline = Environment.TickCount64 + 5_000;

        while (!_closed)
        {
            var session = _session;
            if (session == IntPtr.Zero) return;

            var packet = WintunAllocateSendPacket(session, (uint)count);
            if (packet != IntPtr.Zero)
            {
                try
                {
                    Marshal.Copy(buffer, offset, packet, count);
                }
                finally
                {
                    WintunSendPacket(session, packet);
                }

                return;
            }

            var error = Marshal.GetLastWin32Error();
            if (error != ErrorBufferOverflow && error != ErrorNoMoreItems)
            {
                AppLog.W(Tag, $"send dropped: WintunAllocateSendPacket error {error}");
                return;
            }

            if (Environment.TickCount64 > deadline)
            {
                AppLog.W(Tag, "send dropped: session ring stayed full for 5s");
                return;
            }

            Thread.Sleep(10);
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;

            // Routes go first while the adapter still exists; afterwards the
            // names they referenced are gone.
            if (_routeAll)
            {
                ChainNetwork.RemoveDefaultRoute();
                ChainNetwork.RemoveIpv6Blackholes();
            }

            var session = _session;
            _session = IntPtr.Zero;
            _readEvent = IntPtr.Zero;
            if (session != IntPtr.Zero)
            {
                try { WintunEndSession(session); } catch { /* already gone */ }
            }

            var adapter = _adapter;
            _adapter = IntPtr.Zero;
            if (adapter != IntPtr.Zero)
            {
                try { WintunCloseAdapter(adapter); } catch { /* already gone */ }
            }

            ChainNetwork.FlushDns();
            AppLog.I(Tag, "chain adapter closed");
        }
    }

    public void Dispose() => Close();

    // --- Wintun P/Invoke ------------------------------------------------------

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi,
        SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr WintunCreateAdapter(
        string name, string tunnelType, ref Guid requestedGuid);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi,
        SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr WintunOpenAdapter(string name);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern void WintunCloseAdapter(IntPtr adapter);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi,
        SetLastError = true)]
    private static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern void WintunEndSession(IntPtr session);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern IntPtr WintunGetReadWaitEvent(IntPtr session);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi,
        SetLastError = true)]
    private static extern IntPtr WintunReceivePacket(IntPtr session, out uint packetSize);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi,
        SetLastError = true)]
    private static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint packetSize);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern void WintunSendPacket(IntPtr session, IntPtr packet);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}
