using System;
using SSMP.Networking.Packet.Update;
using SSMP.Networking.Transport.Common;

namespace SSMP.Networking.Update;

// Transport of the update manager: the transport and its capabilities, and writing raw packets to it.
internal abstract partial class UpdateManager<TOutgoing, TPacketId>
    where TOutgoing : UpdatePacket<TPacketId>, new()
    where TPacketId : Enum {
    #region Constants

    /// <summary>
    /// The MTU (maximum transfer unit) to use to send packets with. If the length of a packet exceeds this, we break
    /// it up into smaller packets before sending. This ensures that we control the breaking of packets in most
    /// cases and do not rely on smaller network devices for the breaking up as this could impact performance.
    /// This size is lower than the limit for DTLS packets, since there is a slight DTLS overhead for packets.
    /// </summary>
    private const int PacketMtu = 1200;

    #endregion

    #region Transport

    /// <summary>
    /// The transport sender instance to use to send packets.
    /// Can be either IEncryptedTransport (client-side) or IEncryptedTransportClient (server-side).
    /// </summary>
    private volatile object? _transportSender;

    /// <summary>
    /// Lock object for serializing all transport writes to prevent concurrent/parallel socket writes.
    /// </summary>
    private readonly object _transportSendLock = new();

    /// <summary>
    /// Cached capability: whether the transport requires application-level sequencing.
    /// </summary>
    private bool _requiresSequencing = true;

    /// <summary>
    /// Whether the transport requires application-level reliability. Protected for subclass access.
    /// </summary>
    private bool RequiresReliability { get; set; } = true;

    /// <summary>
    /// Gets or sets the transport for client-side communication.
    /// Captures transport capabilities when set.
    /// </summary>
    public IEncryptedTransport? Transport {
        set => SetTransportSender(value, value?.RequiresSequencing, value?.RequiresReliability);
    }

    /// <summary>
    /// Sets the transport client for server-side communication.
    /// Captures transport capabilities when set.
    /// </summary>
    public IEncryptedTransportClient? TransportClient {
        set => SetTransportSender(value, value?.RequiresSequencing, value?.RequiresReliability);
    }

    /// <summary>
    /// Use the given transport or transport client to send packets, and take over its capabilities.
    /// </summary>
    /// <param name="transportSender">The transport (client side) or transport client (server side), or null.</param>
    /// <param name="requiresSequencing">Whether the transport requires sequencing, null if there is none.</param>
    /// <param name="requiresReliability">Whether the transport requires reliability, null if there is none.</param>
    private void SetTransportSender(object? transportSender, bool? requiresSequencing, bool? requiresReliability) {
        _transportSender = transportSender;
        if (transportSender == null) return;

        _requiresSequencing = requiresSequencing!.Value;
        RequiresReliability = requiresReliability!.Value;
        InitializeManagersIfNeeded();
    }

    #endregion

    #region Writing

    /// <summary>
    /// Sends a packet, fragmenting it into smaller chunks if it exceeds the MTU size.
    /// Fragments are sent sequentially to ensure they can be reassembled by the receiver.
    /// Uses CopyTo to avoid an extra full-buffer ToArray() allocation when fragmenting.
    /// </summary>
    /// <param name="packet">The packet to send, which may be fragmented if too large.</param>
    /// <param name="isReliable">Whether the packet data needs to be delivered reliably.</param>
    private void SendWithFragmentation(Packet.Packet packet, bool isReliable) {
        if (packet.Length <= PacketMtu) {
            SendPacket(packet, isReliable);
            return;
        }

        // Copy directly into fragment buffers, avoiding an intermediate ToArray() of the full packet
        var remaining = packet.Length;
        var offset = 0;

        while (remaining > 0) {
            var chunkSize = System.Math.Min(remaining, PacketMtu);
            var fragment = new byte[chunkSize];

            packet.CopyTo(fragment, 0, offset, chunkSize);

            SendPacket(new Packet.Packet(fragment), isReliable);

            offset += chunkSize;
            remaining -= chunkSize;
        }
    }

    /// <summary>
    /// Sends the given packet over the corresponding medium.
    /// </summary>
    /// <param name="packet">The raw packet instance.</param>
    /// <param name="isReliable">Whether the packet contains reliable data.</param>
    private void SendPacket(Packet.Packet packet, bool isReliable) {
        var buffer = packet.ToArray();
        var length = buffer.Length;

        lock (_transportSendLock) {
            switch (_transportSender) {
                case IReliableTransport reliableTransport when isReliable:
                    reliableTransport.SendReliable(buffer, 0, length);
                    break;

                case IEncryptedTransport transport:
                    transport.Send(buffer, 0, length);
                    break;

                case IReliableTransportClient reliableTransportClient when isReliable:
                    reliableTransportClient.SendReliable(buffer, 0, length);
                    break;

                case IEncryptedTransportClient transportClient:
                    transportClient.Send(buffer, 0, length);
                    break;
            }
        }
    }

    #endregion
}
