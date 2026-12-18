using System.Collections.Generic;
using SSMP.Logging;
using SSMP.Networking.Chunk;
using SSMP.Networking.Packet;
using SSMP.Networking.Packet.Data;

namespace SSMP.Networking;

/// <summary>
/// Abstract base class that manages handling the initial connection to a server.
/// </summary>
internal abstract class ConnectionManager(
    PacketManager packetManager,
    ChunkSender chunkSender
) {
    /// <summary>
    /// The number of ack numbers from previous packets to store in the packet. 
    /// </summary>
    public const int AckSize = 64;

    /// <summary>
    /// The maximum size that a slice can be in bytes.
    /// </summary>
    public const int MaxSliceSize = 1024;

    /// <summary>
    /// The maximum number of slices in a chunk.
    /// </summary>
    public const int MaxSlicesPerChunk = 32768;

    /// <summary>
    /// The maximum size of a chunk in bytes.
    /// </summary>
    public const int MaxChunkSize = MaxSliceSize * MaxSlicesPerChunk;

    /// <summary>
    /// The maximum chunk size accepted before a connection is fully established.
    /// Keeps handshake traffic well below the full post-auth chunk budget.
    /// </summary>
    public const int MaxPreAuthChunkSize = 256 * 1024;

    /// <summary>
    /// The number of milliseconds a connection attempt can maximally take before being timed out.
    /// </summary>
    protected const int TimeoutMillis = 60000;

    /// <summary>
    /// The packet manager instance to register handlers for slice and slice ack data.
    /// </summary>
    protected readonly PacketManager PacketManager = packetManager;

    /// <summary>
    /// The chunk sender used to send connection-phase chunks.
    /// </summary>
    protected readonly ChunkSender ChunkSender = chunkSender;

    /// <summary>
    /// Whether chunked addon payloads are allowed to be dispatched yet.
    /// </summary>
    public bool AllowAddonChunks { get; set; }

    /// <summary>
    /// Deserialize the payload of a chunked addon packet with the packet info of its addon.
    /// </summary>
    /// <param name="addonPacketInfoDict">The registered addon packet info for the receiving side.</param>
    /// <param name="chunkAddonData">The chunk addon data from the connection packet.</param>
    /// <returns>The deserialized addon packet data, or null if the addon is unknown, the packet ID is out of range or
    /// the addon created no packet data.</returns>
    protected static IPacketData? ReadAddonChunk(
        Dictionary<byte, AddonPacketInfo> addonPacketInfoDict,
        ChunkAddonData chunkAddonData
    ) {
        if (!addonPacketInfoDict.TryGetValue(chunkAddonData.AddonId, out var addonPacketInfo)) {
            Logger.Warn($"Received chunked addon payload for unknown addon ID {chunkAddonData.AddonId}");
            return null;
        }

        // The packet ID comes from the network, so check it before handing it to addon code
        if (chunkAddonData.PacketId >= addonPacketInfo.PacketIdSize) {
            Logger.Warn(
                $"Received chunked addon payload with invalid packet ID {chunkAddonData.PacketId} " +
                $"for addon ID {chunkAddonData.AddonId}"
            );
            return null;
        }

        var packetData = addonPacketInfo.PacketDataInstantiator.Invoke(chunkAddonData.PacketId);
        if (packetData == null) {
            Logger.Warn($"Packet data instantiator of addon ID {chunkAddonData.AddonId} returned null");
            return null;
        }

        packetData.ReadData(new Packet.Packet(chunkAddonData.Payload));
        return packetData;
    }

    /// <summary>
    /// Check whether the first ID is smaller than the second ID. Accounts for ID wrap-around, by inverse comparison
    /// if differences are larger than half of the ID number space.
    /// </summary>
    /// <param name="id1">The first ID as a byte.</param>
    /// <param name="id2">The second ID as a byte.</param>
    /// <returns>True if the first ID is smaller than the second ID, false otherwise.</returns>
    public static bool IsWrappingIdSmaller(byte id1, byte id2) {
        return id1 < id2 && id2 - id1 <= 128 || id1 > id2 && id1 - id2 > 128;
    }
}
