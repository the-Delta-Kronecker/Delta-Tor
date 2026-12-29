namespace DeltaTor.Core;

/// <summary>
/// The raw-IP TUN adapter the OpenVPN chain data plane drives. The OpenVPN
/// core carries IP packets; the platform side only creates the adapter, points
/// the default route at it, and shuttles packets between it and the core.
/// </summary>
public interface IChainTun : IDisposable
{
    /// <summary>Configure the adapter before <see cref="Establish"/>.</summary>
    void Configure(string address, int prefixLength, int mtu, IReadOnlyList<string> dns, bool routeAll);

    /// <summary>Create/open the adapter, apply address/DNS/MTU and routes.</summary>
    bool Establish();

    /// <summary>Read one IP packet from the adapter; 0/exception when closed.</summary>
    int Read(byte[] buffer, int offset, int count);

    /// <summary>Write one IP packet to the adapter.</summary>
    void Write(byte[] buffer, int offset, int count);

    void Close();
}

/// <summary>
/// Static facade the core engine uses to ask for the platform adapter. The
/// app sets the factory at startup (DeltaTor.Native.WintunTun); null means the
/// chain data plane is unavailable.
/// </summary>
public static class ChainTun
{
    public static Func<IChainTun?>? Factory { get; set; }
}
